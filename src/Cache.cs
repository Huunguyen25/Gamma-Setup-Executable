using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

enum CacheMode
{
    Standard,
    Minimal
}

sealed class CacheEntryMeta
{
    public string Sha256 { get; set; }
    public string Md5 { get; set; }
    public long Size { get; set; }
    public long LastWriteTicksUtc { get; set; }
    public string SourceUrl { get; set; }
    public bool UserSupplied { get; set; }
    public bool Protected { get; set; }
    public string AddedUtc { get; set; }
}

sealed class CachePruneItem
{
    public string Sha256;
    public long Size;
    public string Reason;
}

sealed class CachePrunePlan
{
    public List<CachePruneItem> Candidates = new List<CachePruneItem>();
    public List<string> SkippedProtected = new List<string>();
    public long ReclaimableBytes
    {
        get { return Candidates.Sum(c => c.Size); }
    }
}

sealed class PartialMeta
{
    public string Url { get; set; }
    public string ETag { get; set; }
    public string LastModified { get; set; }
    public long TotalLength { get; set; }
    public string ExpectedSha256 { get; set; }
}

sealed class DownloadProgress
{
    public string Label;
    public string Url;
    public long BytesReceived;
    public long TotalBytes; // -1 if unknown
    public double BytesPerSecond;
    public TimeSpan? Eta; // null if unknown or speed <= 0
    public bool Resumed;
}

sealed class DownloadOptions
{
    public HashSet<string> AllowedHosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "raw.githubusercontent.com",
        "github.com",
        "codeload.github.com",
        "objects.githubusercontent.com",
        "www.moddb.com",
        "moddb.com",
        "stalker-gamma.com"
    };
    public int MaxRedirects = 5;
    public int MaxRetries = 2; // total attempts = MaxRetries + 1
    public int GlobalConcurrency = 4;
    public int PerHostConcurrency = 2;
    public long BytesPerSecondLimit = 0;
    public TimeSpan StallTimeout = TimeSpan.FromSeconds(45);
    public bool EnableRangeResume = true;
    public bool PreservePartialOnCancel = true;
    public bool EnforceCatalogAllowlist = false;
    public TimeSpan MaxRetryAfterWait = TimeSpan.FromSeconds(30);
    public int BackoffBaseMs = 500;
}

sealed class DownloadResult
{
    public string Path;
    public string Sha256;
    public long Size;
    public bool CacheHit;
    public bool Resumed;
}

sealed class Cache
{
    readonly string root;
    readonly HttpClient client;
    readonly string indexPath;
    readonly object indexLock = new object();
    readonly DownloadOptions options;
    readonly SemaphoreSlim globalGate;
    readonly ConcurrentDictionary<string, SemaphoreSlim> hostGates = new ConcurrentDictionary<string, SemaphoreSlim>(StringComparer.OrdinalIgnoreCase);
    readonly ConcurrentDictionary<string, SemaphoreSlim> shaGates = new ConcurrentDictionary<string, SemaphoreSlim>(StringComparer.OrdinalIgnoreCase);
    public bool SkipRehashWhenMetadataMatches = false;

    public string Root { get { return root; } }

    public Cache(string directory, HttpClient http) : this(directory, http, new DownloadOptions { EnforceCatalogAllowlist = true }) { }

    public Cache(string directory, HttpClient http, DownloadOptions downloadOptions)
    {
        root = Path.GetFullPath(directory);
        client = http;
        options = downloadOptions ?? new DownloadOptions();
        indexPath = Path.Combine(root, "cache-index.json");
        globalGate = new SemaphoreSlim(Math.Max(1, options.GlobalConcurrency));
        Directory.CreateDirectory(root);
        Guard.Plain(root);
    }

    SemaphoreSlim HostGate(string host)
    {
        return hostGates.GetOrAdd(host, _ => new SemaphoreSlim(Math.Max(1, options.PerHostConcurrency)));
    }

    SemaphoreSlim ShaGate(string sha)
    {
        return shaGates.GetOrAdd(sha, _ => new SemaphoreSlim(1, 1));
    }

    Dictionary<string, CacheEntryMeta> LoadIndex()
    {
        lock (indexLock)
        {
            if (!File.Exists(indexPath)) return new Dictionary<string, CacheEntryMeta>(StringComparer.OrdinalIgnoreCase);
            try
            {
                Guard.Plain(indexPath);
                var data = new JavaScriptSerializer { MaxJsonLength = 16000000 }
                    .Deserialize<Dictionary<string, CacheEntryMeta>>(File.ReadAllText(indexPath));
                return data != null
                    ? new Dictionary<string, CacheEntryMeta>(data, StringComparer.OrdinalIgnoreCase)
                    : new Dictionary<string, CacheEntryMeta>(StringComparer.OrdinalIgnoreCase);
            }
            catch { return new Dictionary<string, CacheEntryMeta>(StringComparer.OrdinalIgnoreCase); }
        }
    }

    void SaveIndexEntry(CacheEntryMeta meta)
    {
        if (meta == null || String.IsNullOrEmpty(meta.Sha256)) return;
        lock (indexLock)
        {
            var idx = LoadIndex();
            idx[meta.Sha256] = meta;
            Guard.AtomicWriteAllText(indexPath, new JavaScriptSerializer { MaxJsonLength = 16000000 }.Serialize(idx));
        }
    }

    void RemoveIndexEntry(string sha)
    {
        lock (indexLock)
        {
            var idx = LoadIndex();
            if (idx.Remove(sha))
                Guard.AtomicWriteAllText(indexPath, new JavaScriptSerializer { MaxJsonLength = 16000000 }.Serialize(idx));
        }
    }

    public CacheEntryMeta GetMetadata(string sha)
    {
        CacheEntryMeta meta;
        return LoadIndex().TryGetValue(sha, out meta) ? meta : null;
    }

    // Collects every hash referenced by pinned catalog metadata, active install receipt, active journal,
    // and offline bundle manifests so cache pruning never removes required or rollback-critical files.
    public static HashSet<string> CollectProtectedHashes(string installRoot, string cacheDir)
    {
        var protectedHashes = new HashSet<string>(Catalog.Hashes.Values, StringComparer.OrdinalIgnoreCase);
        protectedHashes.Add(Catalog.BaseHash);

        if (!String.IsNullOrEmpty(installRoot))
        {
            string receiptPath = Path.Combine(installRoot, "install.json");
            if (File.Exists(receiptPath))
            {
                try
                {
                    var receipt = InstallJob.LoadReceipt(installRoot);
                    if (receipt.Plan != null)
                    {
                        if (receipt.Plan.Anomaly != null && !String.IsNullOrEmpty(receipt.Plan.Anomaly.Hash)) protectedHashes.Add(receipt.Plan.Anomaly.Hash);
                        if (receipt.Plan.Organizer != null && !String.IsNullOrEmpty(receipt.Plan.Organizer.Hash)) protectedHashes.Add(receipt.Plan.Organizer.Hash);
                        if (receipt.Plan.Gamma != null && !String.IsNullOrEmpty(receipt.Plan.Gamma.Hash)) protectedHashes.Add(receipt.Plan.Gamma.Hash);
                        if (receipt.Plan.AdditionalRepos != null)
                            foreach (var r in receipt.Plan.AdditionalRepos)
                                if (r.Archive != null && !String.IsNullOrEmpty(r.Archive.Hash)) protectedHashes.Add(r.Archive.Hash);
                        if (receipt.Plan.Mods != null)
                            foreach (var m in receipt.Plan.Mods.Values)
                                if (m != null && !String.IsNullOrEmpty(m.Hash)) protectedHashes.Add(m.Hash);
                    }
                }
                catch { }
            }

            string journalPath = InstallJournal.DefaultPath(installRoot);
            if (File.Exists(journalPath))
            {
                try
                {
                    var j = InstallJournal.Load(journalPath);
                    foreach (var item in j.Items)
                        if (!String.IsNullOrEmpty(item.ExpectedSha256)) protectedHashes.Add(item.ExpectedSha256);
                }
                catch { }
            }
        }

        if (!String.IsNullOrEmpty(cacheDir) && Directory.Exists(cacheDir))
        {
            string cacheJournal = Path.Combine(cacheDir, "install-journal.json");
            if (File.Exists(cacheJournal))
            {
                try
                {
                    var j = InstallJournal.Load(cacheJournal);
                    foreach (var item in j.Items)
                        if (!String.IsNullOrEmpty(item.ExpectedSha256)) protectedHashes.Add(item.ExpectedSha256);
                }
                catch { }
            }
            string bundleManifest = Path.Combine(cacheDir, "bundle.json");
            if (File.Exists(bundleManifest))
            {
                try
                {
                    var m = new JavaScriptSerializer { MaxJsonLength = 16000000 }
                        .Deserialize<OfflineBundleManifest>(File.ReadAllText(bundleManifest));
                    if (m != null && m.ArchiveHashes != null)
                        foreach (var sha in m.ArchiveHashes.Values)
                            if (!String.IsNullOrEmpty(sha)) protectedHashes.Add(sha);
                }
                catch { }
            }
        }
        return protectedHashes;
    }

    public CachePrunePlan PreviewPrune(ISet<string> pinnedHashes, ISet<string> activeHashes = null)
    {
        var plan = new CachePrunePlan();
        var pinned = new HashSet<string>(pinnedHashes ?? Enumerable.Empty<string>(), StringComparer.OrdinalIgnoreCase);
        var active = new HashSet<string>(activeHashes ?? Enumerable.Empty<string>(), StringComparer.OrdinalIgnoreCase);
        var idx = LoadIndex();

        foreach (var file in Directory.EnumerateFiles(root))
        {
            string name = Path.GetFileName(file);
            if (name.Equals("cache-index.json", StringComparison.OrdinalIgnoreCase) ||
                name.EndsWith(".lock", StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith("review-", StringComparison.OrdinalIgnoreCase) ||
                name.EndsWith(".part", StringComparison.OrdinalIgnoreCase) ||
                name.EndsWith(".part.meta", StringComparison.OrdinalIgnoreCase) ||
                name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
            {
                plan.SkippedProtected.Add(name + " (metadata/active/partial)");
                continue;
            }
            if (!Regex.IsMatch(name, @"\A[a-f0-9]{64}\z"))
            {
                plan.SkippedProtected.Add(name + " (unrecognized/user file)");
                continue;
            }
            if (pinned.Contains(name))
            {
                plan.SkippedProtected.Add(name + " (pinned/referenced)");
                continue;
            }
            if (active.Contains(name))
            {
                plan.SkippedProtected.Add(name + " (active transfer/rollback)");
                continue;
            }
            CacheEntryMeta meta;
            if (idx.TryGetValue(name, out meta) && (meta.UserSupplied || meta.Protected))
            {
                plan.SkippedProtected.Add(name + " (user-supplied/protected)");
                continue;
            }
            long len = new FileInfo(file).Length;
            plan.Candidates.Add(new CachePruneItem { Sha256 = name, Size = len, Reason = "Unreferenced installer cache entry" });
        }
        return plan;
    }

    public int ApplyPrune(CachePrunePlan plan, bool userConfirmed)
    {
        Guard.Require(userConfirmed, "Cache prune requires explicit confirmation.");
        Guard.Require(plan != null, "Missing prune plan.");
        int removed = 0;
        foreach (var item in plan.Candidates)
        {
            Guard.Require(Regex.IsMatch(item.Sha256, @"\A[a-f0-9]{64}\z"), "Unsafe prune entry.");
            var path = Path.Combine(root, item.Sha256);
            if (!File.Exists(path)) continue;
            Guard.Plain(path);
            File.Delete(path);
            RemoveIndexEntry(item.Sha256);
            removed++;
        }
        return removed;
    }

    public void RemoveIfMinimal(string sha, CacheMode mode, ISet<string> pinnedHashes)
    {
        if (mode != CacheMode.Minimal) return;
        if (pinnedHashes != null && pinnedHashes.Contains(sha)) return;
        var meta = GetMetadata(sha);
        if (meta != null && (meta.UserSupplied || meta.Protected)) return;
        var path = Path.Combine(root, sha);
        if (File.Exists(path))
        {
            Guard.Plain(path);
            File.Delete(path);
            RemoveIndexEntry(sha);
        }
    }

    static bool IsStrongETag(EntityTagHeaderValue etag)
    {
        return etag != null && !etag.IsWeak && !String.IsNullOrEmpty(etag.Tag);
    }

    void ValidateUrl(string url)
    {
        Uri uri;
        Guard.Require(Uri.TryCreate(url, UriKind.Absolute, out uri) && uri.Scheme == "https" && uri.IsDefaultPort && String.IsNullOrEmpty(uri.UserInfo),
            "Unsafe download URL: " + url);
        Guard.Require(options.AllowedHosts.Contains(uri.Host), "Unauthorized download host: " + uri.Host);
    }

    internal async Task<HttpResponseMessage> SendWithRedirectsAndRetries(string url, long resumeFrom, PartialMeta prevMeta, CancellationToken token, bool singleAttempt = false)
    {
        string currentUrl = url;
        int redirects = 0;

        for (int attempt = 0; ; attempt++)
        {
            ValidateUrl(currentUrl);
            var req = new HttpRequestMessage(HttpMethod.Get, currentUrl);
            if (resumeFrom > 0 && prevMeta != null && options.EnableRangeResume)
            {
                req.Headers.Range = new RangeHeaderValue(resumeFrom, null);
                if (!String.IsNullOrEmpty(prevMeta.ETag))
                    req.Headers.TryAddWithoutValidation("If-Range", prevMeta.ETag);
                else if (!String.IsNullOrEmpty(prevMeta.LastModified))
                    req.Headers.TryAddWithoutValidation("If-Range", prevMeta.LastModified);
            }

            TimeSpan delay = TimeSpan.FromMilliseconds(options.BackoffBaseMs * (1 << Math.Min(attempt, 4)) + new Random().Next(250));
            try
            {
                var response = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
                int code = (int)response.StatusCode;

                // Follow redirects only to authorized HTTPS hosts.
                if (code == 301 || code == 302 || code == 303 || code == 307 || code == 308)
                {
                    if (options.EnforceCatalogAllowlist)
                        return response; // Legacy strict pinned-metadata mode forbids redirects.
                    using (response)
                    {
                        redirects++;
                        Guard.Require(redirects <= options.MaxRedirects, "Too many redirects for " + url);
                        var loc = response.Headers.Location;
                        Guard.Require(loc != null, "Redirect missing Location header for " + url);
                        var nextUri = loc.IsAbsoluteUri ? loc : new Uri(new Uri(currentUrl), loc);
                        Guard.Require(nextUri.Scheme == "https", "Refused insecure redirect downgrade to " + nextUri.Scheme);
                        Guard.Require(options.AllowedHosts.Contains(nextUri.Host), "Refused redirect to unauthorized host: " + nextUri.Host);
                        currentUrl = nextUri.AbsoluteUri;
                        attempt--; // Redirects don't consume retry budget.
                        continue;
                    }
                }

                if (singleAttempt || attempt >= options.MaxRetries || !(code == 408 || code == 429 || code == 500 || code == 502 || code == 503 || code == 504))
                    return response;

                using (response)
                {
                    var after = response.Headers.RetryAfter;
                    if (after != null)
                    {
                        delay = after.Delta ?? (after.Date.HasValue ? after.Date.Value - DateTimeOffset.UtcNow : delay);
                        if (delay < TimeSpan.Zero) delay = TimeSpan.Zero;
                        if (delay > options.MaxRetryAfterWait)
                            throw new IOException("Server requested a longer wait. Retry later: " + currentUrl);
                    }
                }
            }
            catch (HttpRequestException) when (!singleAttempt && attempt < options.MaxRetries) { }
            await Task.Delay(delay, token).ConfigureAwait(false);
        }
    }

    static bool TryParseContentRange(string header, out long start, out long end, out long total)
    {
        start = end = total = -1;
        if (String.IsNullOrEmpty(header)) return false;
        var m = Regex.Match(header.Trim(), @"^bytes\s+(\d+)-(\d+)/(\d+)$", RegexOptions.IgnoreCase);
        if (!m.Success) return false;
        return long.TryParse(m.Groups[1].Value, out start) &&
               long.TryParse(m.Groups[2].Value, out end) &&
               long.TryParse(m.Groups[3].Value, out total) &&
               start <= end && end < total;
    }

    public async Task<string> Get(string sha, string local, string url, long limit, CancellationToken token)
    {
        var result = await FetchVerified(sha, local, url, limit, null, token, null).ConfigureAwait(false);
        return result.Path;
    }

    public async Task<DownloadResult> FetchVerified(
        string sha,
        string local,
        string url,
        long limit,
        string label,
        CancellationToken token,
        Action<DownloadProgress> progress)
    {
        return await FetchVerified(sha, local, url, limit, label, token, progress, !SkipRehashWhenMetadataMatches).ConfigureAwait(false);
    }

    public async Task<DownloadResult> FetchVerified(
        string sha,
        string local,
        string url,
        long limit,
        string label,
        CancellationToken token,
        Action<DownloadProgress> progress,
        bool forceRehash)
    {
        Guard.Require(Regex.IsMatch(sha ?? "", @"\A[a-f0-9]{64}\z"), "Missing trusted SHA-256.");
        var path = Path.Combine(root, sha);
        token.ThrowIfCancellationRequested();

        // Serialize concurrent requests for the exact same SHA-256 so .part files never collide.
        var shaGate = ShaGate(sha);
        await shaGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (File.Exists(path))
            {
                var info = new FileInfo(path);
                Guard.Require(info.Length <= limit, "Corrupt cache entry: " + sha);
                if (!forceRehash)
                {
                    var meta = GetMetadata(sha);
                    if (meta != null && meta.Size == info.Length && meta.LastWriteTicksUtc == info.LastWriteTimeUtc.Ticks)
                    {
                        Guard.Plain(path);
                        return new DownloadResult { Path = path, Sha256 = sha, Size = info.Length, CacheHit = true, Resumed = false };
                    }
                }
                Guard.Require(Guard.Digest(path, token) == sha, "Corrupt cache entry: " + sha);
                return new DownloadResult { Path = path, Sha256 = sha, Size = info.Length, CacheHit = true, Resumed = false };
            }

            if (local != null) Guard.Plain(local);
            if (local == null && (client == null || url == null))
                throw new FileNotFoundException("Offline cache missing " + (url ?? sha) + ". Place the matching file in the selected folder.");

            if (local == null && options.EnforceCatalogAllowlist)
                Guard.Require(Catalog.Hashes.Any(x => Catalog.Raw + x.Key == url && x.Value == sha), "Unapproved source " + url);

            string stablePart = Path.Combine(root, sha + ".part");
            string stablePartMeta = stablePart + ".meta";
            bool useStablePart = local == null && options.EnableRangeResume && !options.EnforceCatalogAllowlist;
            string temp = useStablePart ? stablePart : (path + "." + Guid.NewGuid().ToString("N") + ".part");

            bool keepPartialOnExit = false;
            SemaphoreSlim hostGate = null;
            bool globalHeld = false;
            bool hostHeld = false;

            try
            {
                if (local == null)
                {
                    ValidateUrl(url);
                    await globalGate.WaitAsync(token).ConfigureAwait(false);
                    globalHeld = true;
                    hostGate = HostGate(new Uri(url).Host);
                    await hostGate.WaitAsync(token).ConfigureAwait(false);
                    hostHeld = true;
                }

                long resumeFrom = 0;
                PartialMeta prevMeta = null;
                if (useStablePart && File.Exists(temp) && File.Exists(stablePartMeta))
                {
                    try
                    {
                        prevMeta = new JavaScriptSerializer().Deserialize<PartialMeta>(File.ReadAllText(stablePartMeta));
                        if (prevMeta != null && String.Equals(prevMeta.Url, url, StringComparison.Ordinal) &&
                            String.Equals(prevMeta.ExpectedSha256, sha, StringComparison.OrdinalIgnoreCase) &&
                            (!String.IsNullOrEmpty(prevMeta.ETag) || !String.IsNullOrEmpty(prevMeta.LastModified)))
                        {
                            resumeFrom = new FileInfo(temp).Length;
                            if (resumeFrom <= 0 || resumeFrom > limit) resumeFrom = 0;
                        }
                        else
                        {
                            prevMeta = null;
                        }
                    }
                    catch { prevMeta = null; resumeFrom = 0; }
                }

                bool resumed = false;
                long totalExpected = -1;
                long bytesReceived = 0;

                using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(token))
                {
                    timeout.CancelAfter(options.StallTimeout);
                    HttpResponseMessage response = null;
                    try
                    {
                        if (local == null)
                        {
                            response = await SendWithRedirectsAndRetries(url, resumeFrom, prevMeta, timeout.Token).ConfigureAwait(false);
                            // Handle 416 Range Not Satisfiable by restarting from byte 0.
                            if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable && resumeFrom > 0)
                            {
                                response.Dispose();
                                resumeFrom = 0;
                                prevMeta = null;
                                if (File.Exists(temp)) File.Delete(temp);
                                if (File.Exists(stablePartMeta)) File.Delete(stablePartMeta);
                                response = await SendWithRedirectsAndRetries(url, 0, null, timeout.Token).ConfigureAwait(false);
                            }

                            if (response.StatusCode == HttpStatusCode.PartialContent && resumeFrom > 0 && prevMeta != null)
                            {
                                long start, end, total;
                                var cr = response.Content.Headers.ContentRange != null ? response.Content.Headers.ContentRange.ToString() : null;
                                string curEtag = IsStrongETag(response.Headers.ETag) ? response.Headers.ETag.Tag : null;
                                string curMod = response.Content.Headers.LastModified.HasValue ? response.Content.Headers.LastModified.Value.ToString("R") : null;
                                bool validatorMatches =
                                    (!String.IsNullOrEmpty(prevMeta.ETag) && String.Equals(prevMeta.ETag, curEtag, StringComparison.Ordinal)) ||
                                    (String.IsNullOrEmpty(prevMeta.ETag) && !String.IsNullOrEmpty(prevMeta.LastModified) && String.Equals(prevMeta.LastModified, curMod, StringComparison.Ordinal));
                                bool rangeValid = TryParseContentRange(cr, out start, out end, out total) &&
                                    start == resumeFrom &&
                                    total <= limit &&
                                    (prevMeta.TotalLength <= 0 || prevMeta.TotalLength == total);

                                if (rangeValid && validatorMatches)
                                {
                                    resumed = true;
                                    totalExpected = total;
                                }
                                else
                                {
                                    response.Dispose();
                                    resumeFrom = 0;
                                    prevMeta = null;
                                    if (File.Exists(temp)) File.Delete(temp);
                                    if (File.Exists(stablePartMeta)) File.Delete(stablePartMeta);
                                    response = await SendWithRedirectsAndRetries(url, 0, null, timeout.Token).ConfigureAwait(false);
                                }
                            }

                            if (!resumed)
                            {
                                Guard.Require(response.StatusCode == HttpStatusCode.OK, "Source returned " + response.StatusCode + " for " + url);
                                resumeFrom = 0;
                                if (response.Content.Headers.ContentLength.HasValue)
                                {
                                    totalExpected = response.Content.Headers.ContentLength.Value;
                                    Guard.Require(totalExpected <= limit, "Source exceeds size limit.");
                                }
                                if (useStablePart)
                                {
                                    string etag = IsStrongETag(response.Headers.ETag) ? response.Headers.ETag.Tag : null;
                                    string lastMod = response.Content.Headers.LastModified.HasValue ? response.Content.Headers.LastModified.Value.ToString("R") : null;
                                    if (!String.IsNullOrEmpty(etag) || !String.IsNullOrEmpty(lastMod))
                                    {
                                        Guard.AtomicWriteAllText(stablePartMeta, new JavaScriptSerializer().Serialize(new PartialMeta
                                        {
                                            Url = url,
                                            ETag = etag,
                                            LastModified = lastMod,
                                            TotalLength = totalExpected,
                                            ExpectedSha256 = sha
                                        }));
                                    }
                                }
                            }
                        }
                        else
                        {
                            totalExpected = new FileInfo(local).Length;
                            Guard.Require(totalExpected <= limit, "Source exceeds size limit.");
                        }

                        long remaining = limit - resumeFrom;
                        bytesReceived = resumeFrom;
                        var sw = Stopwatch.StartNew();
                        long bytesThisSession = 0;
                        var throttleStart = Stopwatch.StartNew();

                        var mode = resumed ? FileMode.Append : FileMode.Create;
                        using (var input = local != null ? File.OpenRead(local) : await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                        using (var output = File.Open(temp, mode, FileAccess.Write, FileShare.None))
                        {
                            byte[] buffer = new byte[131072];
                            int n;
                            while ((n = await input.ReadAsync(buffer, 0, buffer.Length, timeout.Token).ConfigureAwait(false)) != 0)
                            {
                                timeout.CancelAfter(options.StallTimeout);
                                Guard.Require(n <= remaining, "Source exceeds size limit.");
                                remaining -= n;
                                bytesReceived += n;
                                bytesThisSession += n;
                                await output.WriteAsync(buffer, 0, n, token).ConfigureAwait(false);

                                if (options.BytesPerSecondLimit > 0)
                                {
                                    double expectedMs = (bytesThisSession * 1000.0) / options.BytesPerSecondLimit;
                                    double waitMs = expectedMs - throttleStart.Elapsed.TotalMilliseconds;
                                    if (waitMs > 5)
                                        await Task.Delay(TimeSpan.FromMilliseconds(Math.Min(waitMs, 500)), token).ConfigureAwait(false);
                                }

                                if (progress != null)
                                {
                                    double elapsedSec = Math.Max(0.05, sw.Elapsed.TotalSeconds);
                                    double speed = bytesThisSession / elapsedSec;
                                    TimeSpan? eta = null;
                                    if (totalExpected > 0 && speed > 0 && bytesReceived <= totalExpected)
                                        eta = TimeSpan.FromSeconds((totalExpected - bytesReceived) / speed);
                                    progress(new DownloadProgress
                                    {
                                        Label = label ?? Path.GetFileName(url ?? local),
                                        Url = url,
                                        BytesReceived = bytesReceived,
                                        TotalBytes = totalExpected,
                                        BytesPerSecond = speed,
                                        Eta = eta,
                                        Resumed = resumed
                                    });
                                }
                            }
                        }

                        if (totalExpected > 0)
                            Guard.Require(bytesReceived == totalExpected, "Incomplete download for " + (local ?? url));
                    }
                    catch (OperationCanceledException) when (useStablePart && options.PreservePartialOnCancel)
                    {
                        keepPartialOnExit = true;
                        throw;
                    }
                    finally
                    {
                        if (response != null) response.Dispose();
                    }
                }

                Guard.Require(Guard.Digest(temp, token) == sha, "SHA-256 mismatch for " + (local ?? url));
                token.ThrowIfCancellationRequested();
                if (File.Exists(path)) File.Delete(path);
                File.Move(temp, path);
                if (useStablePart && File.Exists(stablePartMeta))
                {
                    try { File.Delete(stablePartMeta); } catch { }
                }

                var finalInfo = new FileInfo(path);
                SaveIndexEntry(new CacheEntryMeta
                {
                    Sha256 = sha,
                    Size = finalInfo.Length,
                    LastWriteTicksUtc = finalInfo.LastWriteTimeUtc.Ticks,
                    SourceUrl = url,
                    UserSupplied = local != null,
                    Protected = false,
                    AddedUtc = DateTime.UtcNow.ToString("o")
                });

                return new DownloadResult { Path = path, Sha256 = sha, Size = finalInfo.Length, CacheHit = false, Resumed = resumed };
            }
            finally
            {
                if (hostHeld && hostGate != null) hostGate.Release();
                if (globalHeld) globalGate.Release();
                if (!keepPartialOnExit)
                {
                    if (File.Exists(temp)) { try { File.Delete(temp); } catch { } }
                    if (useStablePart && File.Exists(stablePartMeta)) { try { File.Delete(stablePartMeta); } catch { } }
                }
            }
        }
        finally
        {
            shaGate.Release();
        }
    }
}
