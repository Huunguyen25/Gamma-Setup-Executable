using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

sealed class LiveProgressEvent
{
    public int StepIndex;
    public int TotalSteps = 5;
    public string Title;
    public string Detail;
    public int Percent = -1; // -1 = indeterminate (never fake percent!)
    public double BytesPerSecond;
    public TimeSpan? Eta;
}

sealed class ManualDownloadItem
{
    public string Name;
    public string FileName;
    public string Url;
    public string Reason;
}

sealed class LiveInstallOutcome
{
    public bool Succeeded;
    public bool MissingFullSevenZip;
    public string InstallRoot;
    public string Summary;
    public int InstalledMods;
    public int SkippedMods;
    public int ManualCount { get { return ManualDownloads.Count; } }
    public List<ManualDownloadItem> ManualDownloads = new List<ManualDownloadItem>();
    public List<string> Warnings = new List<string>();
}

sealed class LiveInstaller
{
    readonly string sevenZrPath;
    readonly HttpClient http;
    Cache transfer;
    public readonly Dictionary<string,string> SelectedFiles = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
    readonly HashSet<string> allowedHosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "stalker-gamma.com",
        "raw.githubusercontent.com",
        "github.com",
        "codeload.github.com",
        "objects.githubusercontent.com",
        "www.moddb.com",
        "moddb.com"
    };

    public LiveInstaller(string sevenZrPath, HttpClient httpClient = null)
    {
        this.sevenZrPath = Path.GetFullPath(sevenZrPath);
        if (httpClient != null)
        {
            this.http = httpClient;
        }
        else
        {
            var handler = new HttpClientHandler { AllowAutoRedirect = false, AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate };
            this.http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
            this.http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "GammaSetup-Independent/1.0");
        }
    }

    public static string TryFindLocalAnomaly(string installRoot, string cacheDir, string explicitPath)
    {
        var candidates = new List<string>();
        if (!String.IsNullOrEmpty(explicitPath)) candidates.Add(explicitPath);
        if (!String.IsNullOrEmpty(installRoot)) candidates.Add(Path.Combine(installRoot, Catalog.BaseName));
        if (!String.IsNullOrEmpty(cacheDir))
        {
            candidates.Add(Path.Combine(cacheDir, "downloads", Catalog.BaseName));
            candidates.Add(Path.Combine(cacheDir, Catalog.BaseName));
            candidates.Add(Path.Combine(cacheDir, Catalog.BaseHash));
        }
        string downloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        if (Directory.Exists(downloads))
        {
            candidates.Add(Path.Combine(downloads, Catalog.BaseName));
            candidates.Add(Path.Combine(downloads, "Anomaly-1.5.3-Full.7z"));
        }
        foreach (var path in candidates)
        {
            if (File.Exists(path)) return path;
        }
        return null;
    }

    static string ArchiveName(Mod mod)
    {
        if(!String.IsNullOrEmpty(mod.Archive)) return Guard.Relative(Path.GetFileName(mod.Archive));
        return "mod-"+mod.Number+(mod.Source.EndsWith(".7z",StringComparison.OrdinalIgnoreCase)?".7z":".zip");
    }

    async Task DownloadToFileAsync(
        string url,
        string destPath,
        string label,
        int stepIndex,
        long expectedSize,
        CancellationToken token,
        Action<LiveProgressEvent> progress)
    {
        Uri uri;
        Guard.Require(Uri.TryCreate(url, UriKind.Absolute, out uri) && uri.Scheme == "https" && allowedHosts.Contains(uri.Host),
            "Blocked unauthorized download host: " + url);

        Directory.CreateDirectory(Path.GetDirectoryName(destPath));
        string part = destPath + ".part";
        string validator = part + ".etag";
        string[] saved = File.Exists(validator) ? File.ReadAllLines(validator) : new string[0];
        bool canResume = saved.Length == 2 && saved[0] == url && saved[1].StartsWith("\"");
        long existing = canResume && File.Exists(part) ? new FileInfo(part).Length : 0;
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            timeout.CancelAfter(TimeSpan.FromSeconds(60));
            {
                var previous = existing > 0 ? new PartialMeta { ETag = saved[1] } : null;
                using (var resp = await transfer.SendWithRedirectsAndRetries(url, existing, previous, timeout.Token).ConfigureAwait(false))
                {
                    var range = resp.Content.Headers.ContentRange;
                    var etag = resp.Headers.ETag;
                    bool resumed = resp.StatusCode == HttpStatusCode.PartialContent && existing > 0;
                    if (existing > 0 && (resp.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable ||
                        (resumed && (range == null || range.Unit != "bytes" || range.From != existing || !range.Length.HasValue ||
                         range.To != range.Length.Value-1 || etag == null || etag.ToString() != saved[1]))))
                    {
                        File.Delete(validator);
                        resp.Dispose();
                        await DownloadToFileAsync(url, destPath, label, stepIndex, expectedSize, token, progress).ConfigureAwait(false);
                        return;
                    }
                    Guard.Require(resumed || resp.StatusCode == HttpStatusCode.OK, "Server returned " + (int)resp.StatusCode + " for " + label);
                    long total = resumed ? range.Length.Value : (resp.Content.Headers.ContentLength ?? -1);
                    if (expectedSize > 0 && total >= 0) Guard.Require(expectedSize == total,"Unexpected file size for "+label);
                    if (!resumed)
                    {
                        if (File.Exists(validator)) File.Delete(validator);
                        if (File.Exists(part)) File.Delete(part);
                        if (etag != null && !etag.IsWeak) File.WriteAllLines(validator,new[]{url,etag.ToString()});
                    }
                    long received = resumed ? existing : 0;
                    long sessionBytes = 0;
                    var sw = Stopwatch.StartNew();
                    var mode = resumed ? FileMode.Append : FileMode.Create;

                    using (var input = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false))
                    using (var output = new FileStream(part, mode, FileAccess.Write, FileShare.None))
                    {
                        var buffer = new byte[131072];
                        int n;
                        long lastTick = 0;
                        while ((n = await input.ReadAsync(buffer, 0, buffer.Length, timeout.Token).ConfigureAwait(false)) > 0)
                        {
                            timeout.CancelAfter(TimeSpan.FromSeconds(60));
                            await output.WriteAsync(buffer, 0, n, token).ConfigureAwait(false);
                            received += n;
                            sessionBytes += n;
                            if (progress != null && sw.ElapsedMilliseconds - lastTick >= 200)
                            {
                                lastTick = sw.ElapsedMilliseconds;
                                double speed = sessionBytes / Math.Max(0.1, sw.Elapsed.TotalSeconds);
                                int pct = total > 0 ? (int)Math.Min(100, (received * 100L) / total) : -1;
                                TimeSpan? eta = (total > 0 && speed > 0 && received <= total)
                                    ? (TimeSpan?)TimeSpan.FromSeconds((total - received) / speed)
                                    : null;
                                progress(new LiveProgressEvent
                                {
                                    StepIndex = stepIndex,
                                    Title = label,
                                    Detail = StoragePreflight.FormatBytes(received) + (total > 0 ? " / " + StoragePreflight.FormatBytes(total) : ""),
                                    Percent = pct,
                                    BytesPerSecond = speed,
                                    Eta = eta
                                });
                            }
                        }
                    }
                    Guard.Require(total < 0 || received == total,"Incomplete download: "+label);
                    if (expectedSize > 0)
                        Guard.Require(received == expectedSize, "Downloaded size mismatch for " + label + " (" + received + " vs " + expectedSize + ").");
                }
            }
        }
        Guard.Require(LiveSupport.HasPayload(part),"Expected an archive for "+label+". The host may require a browser download.");
        if (File.Exists(validator)) File.Delete(validator);
        LiveSupport.PublishDownload(part,destPath);
    }

    async Task<string> FetchStringAsync(string url, CancellationToken token)
    {
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            timeout.CancelAfter(TimeSpan.FromSeconds(45));
            using (var resp = await transfer.SendWithRedirectsAndRetries(url,0,null,timeout.Token).ConfigureAwait(false))
            {
                Guard.Require(resp.IsSuccessStatusCode, "Server returned " + (int)resp.StatusCode + " for " + url);
                using (timeout.Token.Register(resp.Dispose))
                {
                    await resp.Content.LoadIntoBufferAsync(4000000).ConfigureAwait(false);
                    return await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                }
            }
        }
    }

    void CopyDirectory(string source, string dest, bool overwrite, CancellationToken token)
    {
        Guard.Require(Directory.Exists(source),"Missing expected folder: "+source);
        foreach (var file in SevenZip.Files(source))
        {
            token.ThrowIfCancellationRequested();
            string rel = file.Substring(source.Length + 1);
            if (rel.Replace('\\','/').Equals("appdata/user.ltx",StringComparison.OrdinalIgnoreCase)) continue;
            string target = Guard.Child(dest, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(target));
            if (File.Exists(target))
            {
                Guard.Plain(target);
                if (rel.Replace('\\','/').StartsWith("appdata/", StringComparison.OrdinalIgnoreCase)) continue;
            }
            File.Copy(file, target, overwrite);
        }
    }

    void ExtractModSelections(string extractedDir, string modsRoot, Mod mod, CancellationToken token)
    {
        string folder = Guard.Child(modsRoot, mod.Folder);
        Directory.CreateDirectory(folder);
        foreach (var selection in mod.Selections)
        {
            string source = selection == "0" ? extractedDir : Path.Combine(extractedDir, selection.Replace('/', Path.DirectorySeparatorChar));
            if (!Directory.Exists(source) || (selection=="0" && !Directory.Exists(Path.Combine(source,"gamedata"))))
            {
                // Handle GitHub commit zip top-level wrapper folder (e.g. repo-main/Selection).
                var tops = Directory.EnumerateDirectories(extractedDir).ToArray();
                if (tops.Length == 1 && (selection!="0" || Directory.Exists(Path.Combine(tops[0],"gamedata"))))
                    source = selection == "0" ? tops[0] : Path.Combine(tops[0], selection.Replace('/', Path.DirectorySeparatorChar));
            }
            Guard.Require(Directory.Exists(source),"Missing selection "+selection+" in "+mod.Folder);

            bool hasGameData = Directory.Exists(Path.Combine(source, "gamedata"));
            if (!hasGameData && selection != "0")
            {
                CopyDirectory(source, Path.Combine(folder, "gamedata"), true, token);
            }
            else if (hasGameData)
            {
                foreach (string part in new[] { "gamedata", "db", "appdata", "fomod" })
                {
                    string child = Path.Combine(source, part);
                    if (Directory.Exists(child))
                        CopyDirectory(child, Path.Combine(folder, part), true, token);
                }
            }
            else
            {
                CopyDirectory(source, folder, true, token);
            }
        }
        Guard.Require(SevenZip.Files(folder).Any(),"No usable files for "+mod.Folder);
            File.WriteAllLines(Path.Combine(folder, "meta.ini"), new[] { "[General]", "url=" + mod.Source, "repository=Other" });
    }

    public async Task<LiveInstallOutcome> RunAsync(
        string installRoot,
        string cacheDir,
        string localAnomalyPath,
        CacheMode cacheMode,
        CancellationToken token,
        Action<LiveProgressEvent> progress)
    {
        installRoot = Path.GetFullPath(installRoot);
        cacheDir = Path.GetFullPath(cacheDir);
        string anomalyDir = Path.Combine(installRoot, "Anomaly");
        string gammaDir = Path.Combine(installRoot, "GAMMA");
        string modsDir = Path.Combine(gammaDir, "mods");
        string dlDir = Path.Combine(cacheDir, "downloads");
        string workDir = Path.Combine(cacheDir, "work");
        Guard.Require(!File.Exists(Path.Combine(installRoot,"install.json")) && !LiveSupport.Complete(installRoot),
            "An installation is already registered here. Open MO2 or choose another location.");
        Guard.Require(!Guard.IsInside(installRoot,cacheDir),"The game folder cannot be inside the cache.");
        Guard.Require(!Guard.PathsOverlap(cacheDir,anomalyDir) && !Guard.PathsOverlap(cacheDir,gammaDir),"Choose a cache separate from both game folders.");
        foreach(var dir in new[]{cacheDir,dlDir,workDir,anomalyDir,gammaDir,modsDir})
            if(Directory.Exists(dir)) Guard.Plain(dir);
        Directory.CreateDirectory(installRoot);
        using(var installLock = new FileStream(Path.Combine(installRoot,".gamma-install.lock"),FileMode.CreateNew,FileAccess.Write,FileShare.None,1,FileOptions.DeleteOnClose))
        {
        var options = new DownloadOptions();
        options.AllowedHosts.UnionWith(new[]{"release-assets.githubusercontent.com","dl.dbolical.com","downloads.moddb.com","media.moddb.com"});
        transfer = new Cache(cacheDir,http,options);
        Directory.CreateDirectory(dlDir);
        Directory.CreateDirectory(workDir);
        Directory.CreateDirectory(modsDir);
        using(var cacheLock = new FileStream(Path.Combine(workDir,"live.lock"),FileMode.CreateNew,FileAccess.Write,FileShare.None,1,FileOptions.DeleteOnClose))
        {

        var extractor = new SevenZip(sevenZrPath);
        var outcome = new LiveInstallOutcome { InstallRoot = installRoot };

        // Step 1: Anomaly 1.5.3
        progress(new LiveProgressEvent { StepIndex = 1, Title = "Checking Anomaly 1.5.3", Detail = "Looking for a local copy or downloading from ModDB…", Percent = -1 });
        string anomalyArchive = TryFindLocalAnomaly(installRoot, cacheDir, localAnomalyPath);
        bool anomalyReady = File.Exists(Path.Combine(anomalyDir, "bin", "AnomalyDX11.exe"));
        if (!anomalyReady)
        {
            bool haveValidAnomaly = false;
            if (anomalyArchive != null && File.Exists(anomalyArchive))
            {
                progress(new LiveProgressEvent { StepIndex = 1, Title = "Verifying Anomaly 1.5.3", Detail = Path.GetFileName(anomalyArchive), Percent = -1 });
                haveValidAnomaly = Guard.Digest(anomalyArchive, token).Equals(Catalog.BaseHash, StringComparison.OrdinalIgnoreCase);
            }
            if (!haveValidAnomaly)
            {
                string pageHtml = "";
                try { pageHtml = await FetchStringAsync(Catalog.BaseModDbUrl, token).ConfigureAwait(false); } catch { }
                var res = ModDbResolver.ParseDownloadPage(Catalog.BaseModDbUrl, pageHtml, Catalog.BaseName);
                if (res.Status == SourceResolutionStatus.Resolved)
                {
                    try
                    {
                        anomalyArchive = Path.Combine(dlDir, Catalog.BaseName);
                        await DownloadToFileAsync(res.DirectDownloadUrl, anomalyArchive, "Downloading Anomaly 1.5.3", 1, -1, token, progress).ConfigureAwait(false);
                        haveValidAnomaly = Guard.Digest(anomalyArchive, token).Equals(Catalog.BaseHash, StringComparison.OrdinalIgnoreCase);
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                    catch { haveValidAnomaly = false; }
                }
                if (!haveValidAnomaly)
                {
                    outcome.ManualDownloads.Add(new ManualDownloadItem
                    {
                        Name = "S.T.A.L.K.E.R. Anomaly 1.5.3",
                        FileName = Catalog.BaseName,
                        Url = Catalog.BaseModDbUrl,
                        Reason = "ModDB requires a quick browser click to start the download."
                    });
                    outcome.Summary = "Download Anomaly 1.5.3 in your browser, save it to your Downloads folder, then click Install again.";
                    return outcome;
                }
            }
            progress(new LiveProgressEvent { StepIndex = 1, Title = "Extracting Anomaly 1.5.3", Detail = "This takes a few minutes…", Percent = -1 });
            if (Directory.Exists(anomalyDir))
            {
                Guard.Require(!Directory.EnumerateFileSystemEntries(anomalyDir).Any(),"Existing Anomaly folder looks incomplete. Your files were kept. Choose another destination.");
                Directory.Delete(anomalyDir,false);
            }
            string baseStage=Path.Combine(installRoot,".a"+Guid.NewGuid().ToString("N").Substring(0,8));
            try
            {
            extractor.Extract(anomalyArchive, Catalog.BaseHash, baseStage, 40L * 1024 * 1024 * 1024, token);
                Guard.Require(File.Exists(Path.Combine(baseStage,"bin","AnomalyDX11.exe")),"Anomaly archive is incomplete.");
                Directory.Move(baseStage,anomalyDir);
            }
            finally { if(Directory.Exists(baseStage)) Directory.Delete(baseStage,true); }
        }

        // Step 2: Mod Organizer 2 v2.5.2
        progress(new LiveProgressEvent { StepIndex = 2, Title = "Setting up Mod Organizer 2", Detail = "Checking local MO2 or downloading from GitHub…", Percent = -1 });
        if (!File.Exists(Path.Combine(gammaDir, "ModOrganizer.exe")))
        {
            string mo2Archive = Path.Combine(dlDir, Catalog.Mo2AssetName);
            if (!File.Exists(mo2Archive) || new FileInfo(mo2Archive).Length != Catalog.Mo2AssetSizeBytes)
            {
                string mo2Url = "https://github.com/ModOrganizer2/modorganizer/releases/download/v2.5.2/" + Catalog.Mo2AssetName;
                await DownloadToFileAsync(mo2Url, mo2Archive, "Downloading Mod Organizer 2", 2, Catalog.Mo2AssetSizeBytes, token, progress).ConfigureAwait(false);
            }
            string mo2Sha = Guard.Digest(mo2Archive, token);
            string mo2Temp = Path.Combine(workDir, "mo2-"+Guid.NewGuid().ToString("N").Substring(0,8));
            if (Directory.Exists(mo2Temp)) Directory.Delete(mo2Temp, true);
            progress(new LiveProgressEvent { StepIndex = 2, Title = "Extracting Mod Organizer 2", Detail = "Setting up portable instance…", Percent = -1 });
            extractor.Extract(mo2Archive, mo2Sha, mo2Temp, 2L * 1024 * 1024 * 1024, token);
            Guard.Require(File.Exists(Path.Combine(mo2Temp,"ModOrganizer.exe")),"MO2 archive is missing ModOrganizer.exe.");
            CopyDirectory(mo2Temp, gammaDir, true, token);
            try { Directory.Delete(mo2Temp, true); } catch { }
        }

        // Step 3: Live GAMMA mod list & core GitHub repos (no RC3 archive!)
        progress(new LiveProgressEvent { StepIndex = 3, Title = "Downloading GAMMA definitions", Detail = "Fetching live mod list and patches…", Percent = -1 });
        string apiTsv = null;
        try { apiTsv = await FetchStringAsync(ApiCatalog.Endpoint, token).ConfigureAwait(false); }
        catch (Exception) when (!token.IsCancellationRequested) { outcome.Warnings.Add("Using pinned GitHub definitions."); }
        var metadata = new Dictionary<string,string>();
        foreach(var item in Catalog.Hashes)
        {
            var file=await transfer.Get(item.Value,null,Catalog.Raw+item.Key,2000000,token).ConfigureAwait(false);
            metadata.Add(item.Key,File.ReadAllText(file));
        }
        string modlistTxt=metadata[Catalog.Order], defaultUserLtx=metadata[Catalog.Defaults];
        var mods=LiveSupport.Resolve(metadata[Catalog.Maker],apiTsv);
        int repoIndex=0;
        foreach (var repo in new[] { SpecialRepos.StalkerGamma, SpecialRepos.GammaSetup, SpecialRepos.GammaLargeFilesV2, SpecialRepos.TeivazGunslinger })
        {
            token.ThrowIfCancellationRequested();
            string repoZip = Path.Combine(dlDir, repo.Repo + "-" + repo.CommitSha.Substring(0, 8) + ".zip");
            if (!LiveSupport.HasPayload(repoZip))
                await DownloadToFileAsync(repo.ArchiveUrl, repoZip, "Downloading " + repo.Repo, 3, -1, token, progress).ConfigureAwait(false);
            string repoSha = Guard.Digest(repoZip, token);
            string repoOut = Path.Combine(workDir, "r"+(++repoIndex)+"-"+Guid.NewGuid().ToString("N").Substring(0,6));
            progress(new LiveProgressEvent { StepIndex = 3, Title = "Extracting " + repo.Repo, Detail = "Applying core GAMMA files…", Percent = -1 });
            try
            {
                extractor.Extract(repoZip,repoSha,repoOut,new ArchiveOptions {
                    ExpandedBudget=30L*1024*1024*1024, StripSingleTopLevel=true,
                    ExpectedTopLevel=repo.ArchivePrefix+"-"+repo.CommitSha,
                    ProjectPath=name=>LiveSupport.Project(repo,name)
                },token);
                if(repo==SpecialRepos.StalkerGamma || repo==SpecialRepos.GammaSetup)
                {
                    CopyDirectory(Path.Combine(repoOut,"m"),modsDir,true,token);
                    CopyDirectory(Path.Combine(repoOut,"p"),anomalyDir,true,token);
                }
                else if(repo==SpecialRepos.TeivazGunslinger)
                {
                    var guns=mods.Single(m=>m.Number==312 && m.Name=="Gunslinger Guns for Anomaly");
                    LiveSupport.ApplyGuns(repoOut,Guard.Child(modsDir,guns.Folder),token);
                }
                else SpecialRepos.OverlayDirectory(repoOut,modsDir,true,true,token);
            }
            finally { if(Directory.Exists(repoOut)) Directory.Delete(repoOut,true); }
        }

        // Step 4: Individual mods (concurrent download + verify + extract)
        int rarNeeded = mods.Count(m => !String.IsNullOrEmpty(m.Archive) && m.Archive.EndsWith(".rar", StringComparison.OrdinalIgnoreCase));
        if (rarNeeded > 0 && !extractor.HasFullExtractor)
        {
            outcome.MissingFullSevenZip = true;
            outcome.Warnings.Add(rarNeeded + " mod(s) are .rar archives and need 7-Zip installed (7-zip.org) for automatic extraction.");
        }

        var manualQueue = new ConcurrentBag<ManualDownloadItem>();
        var downloadCache = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);
        int done = 0;
        int installedCount = 0;
        int skippedCount = 0;
        var locks = new ConcurrentDictionary<string,SemaphoreSlim>(StringComparer.OrdinalIgnoreCase);

        // #2 is the actual theme. Other entries sharing its URL are placeholders.
        var realMods = mods.Where(m => m.Number==2 || m.Source!=Catalog.GammaLargeFilesPlaceholderUrl).ToList();
        int totalMods=realMods.Count;
        using (var gate = new SemaphoreSlim(4, 4))
        {
            var tasks = realMods.Select(async mod =>
            {
                await gate.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    token.ThrowIfCancellationRequested();
                    string modFolder = Path.Combine(modsDir, mod.Folder);
                    if (File.Exists(Path.Combine(modFolder,"meta.ini")) && SevenZip.Files(modFolder).Any(f=>!f.EndsWith("meta.ini",StringComparison.OrdinalIgnoreCase)))
                    {
                        Interlocked.Increment(ref skippedCount);
                        return;
                    }

                    string fileName = ArchiveName(mod);
                    string localArchive = Path.Combine(dlDir, fileName);

                    var sourceLock=locks.GetOrAdd(mod.Source,key=>new SemaphoreSlim(1,1));
                    await sourceLock.WaitAsync(token).ConfigureAwait(false);
                    try
                    {
                    if (!downloadCache.TryGetValue(mod.Source, out _))
                    {
                        string selected;
                        if(SelectedFiles.TryGetValue(fileName,out selected))
                        {
                            Guard.Require(LiveSupport.HasPayload(selected),"Selected file is not a readable archive.");
                            localArchive=selected;
                        }
                        if (!LiveSupport.HasPayload(localArchive) && !String.IsNullOrEmpty(mod.Md5))
                        {
                            string manual=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),"Downloads",fileName);
                            if(LiveSupport.HasPayload(manual) && Guard.Md5Digest(manual,token).Equals(mod.Md5,StringComparison.OrdinalIgnoreCase))
                                localArchive=manual;
                        }
                        if (!LiveSupport.HasPayload(localArchive))
                        {
                            string downloadUrl = mod.Source;
                            if (mod.Provider == ModProvider.ModDb)
                            {
                                string html = "";
                                try { html = await FetchStringAsync(mod.Source, token).ConfigureAwait(false); } catch { }
                                var res = ModDbResolver.ParseDownloadPage(mod.Source, html, fileName);
                                if (res.Status != SourceResolutionStatus.Resolved)
                                {
                                    manualQueue.Add(new ManualDownloadItem
                                    {
                                        Name = mod.Name,
                                        FileName = fileName,
                                        Url = mod.Page ?? mod.Source,
                                        Reason = res.Reason
                                    });
                                    return;
                                }
                                downloadUrl = res.DirectDownloadUrl;
                            }
                            try
                            {
                                await DownloadToFileAsync(downloadUrl, localArchive, mod.Name, 4, -1, token, null).ConfigureAwait(false);
                            }
                            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                            catch (Exception ex)
                            {
                                manualQueue.Add(new ManualDownloadItem
                                {
                                    Name = mod.Name,
                                    FileName = fileName,
                                    Url = mod.Page ?? mod.Source,
                                    Reason = ex.Message
                                });
                                return;
                            }
                        }
                        downloadCache[mod.Source] = localArchive;
                    }

                    }
                    finally { sourceLock.Release(); }
                    string archiveToUse = downloadCache[mod.Source];
                    if(!String.IsNullOrEmpty(mod.Md5))
                        Guard.Require(Guard.Md5Digest(archiveToUse,token).Equals(mod.Md5,StringComparison.OrdinalIgnoreCase),"Checksum mismatch: "+fileName);
                    var kind = SevenZip.DetectKind(archiveToUse);
                    if (kind == ArchiveKind.Rar && !extractor.HasFullExtractor)
                    {
                        manualQueue.Add(new ManualDownloadItem { Name = mod.Name, FileName = fileName, Url = mod.Page ?? mod.Source, Reason = "Needs 7-Zip (7-zip.org) for .rar extraction." });
                        return;
                    }

                    string sha = Guard.Digest(archiveToUse, token);
                    string staged=Path.Combine(gammaDir,".mod-"+Guid.NewGuid().ToString("N").Substring(0,10));
                    string tempMod = Path.Combine(workDir, "m-" + mod.Number + "-" + Guid.NewGuid().ToString("N").Substring(0, 6));
                    try
                    {
                        extractor.Extract(archiveToUse, sha, tempMod, 15L * 1024 * 1024 * 1024, token);
                        ExtractModSelections(tempMod, staged, mod, token);
                        var prepared=Guard.Child(staged,mod.Folder);
                        if (Directory.Exists(modFolder))
                        {
                            // Keep core overlays and user edits. Only fill missing files.
                            foreach(var file in SevenZip.Files(prepared).OrderBy(f=>Path.GetFileName(f)=="meta.ini"?1:0))
                            {
                                token.ThrowIfCancellationRequested();
                                var target=Guard.Child(modFolder,file.Substring(prepared.Length+1));
                                if(File.Exists(target)) continue;
                                Directory.CreateDirectory(Path.GetDirectoryName(target));
                                File.Copy(file,target);
                            }
                        }
                        else Directory.Move(prepared,modFolder);
                        Interlocked.Increment(ref installedCount);
                    }
                    finally
                    {
                        if (Directory.Exists(staged)) { try { Directory.Delete(staged,true); } catch(IOException) {} }
                        if (Directory.Exists(tempMod)) { try { Directory.Delete(tempMod, true); } catch { } }
                    }
                }
                catch (Exception ex) when (!token.IsCancellationRequested && (ex is InvalidDataException || ex is IOException || ex is OperationCanceledException))
                {
                    manualQueue.Add(new ManualDownloadItem { Name=mod.Name, FileName=ArchiveName(mod), Url=mod.Page??mod.Source, Reason=ex.Message });
                }
                finally
                {
                    int cur = Interlocked.Increment(ref done);
                    progress(new LiveProgressEvent
                    {
                        StepIndex = 4,
                        Title = "Installing mods (" + cur + " / " + totalMods + ")",
                        Detail = mod.Name,
                        Percent = Math.Min(100, (cur * 100) / Math.Max(1, totalMods))
                    });
                    gate.Release();
                }
            }).ToArray();

            await Task.WhenAll(tasks).ConfigureAwait(false);
        }

        token.ThrowIfCancellationRequested();
        outcome.InstalledMods=installedCount;
        outcome.SkippedMods=skippedCount;
        outcome.ManualDownloads.AddRange(manualQueue.OrderBy(m=>m.Name));
        if (manualQueue.Count>0)
        {
            var pending=Path.Combine(cacheDir,"pending-downloads.txt");
            Guard.AtomicWriteAllText(pending,String.Join(Environment.NewLine,outcome.ManualDownloads.Select(m=>
                m.Name+" | "+m.FileName+" | "+m.Reason+" | "+m.Url)));
            outcome.Summary=manualQueue.Count+" items need attention. Save each archive under its listed filename in the downloads folder, then retry.";
            return outcome;
        }
        var missing=LiveSupport.MissingEnabled(modlistTxt,modsDir);
        if(missing.Length!=0)
        {
            Guard.AtomicWriteAllText(Path.Combine(cacheDir,"missing-mods.txt"),String.Join(Environment.NewLine,missing));
            outcome.Summary=missing.Length+" enabled mods missing. See missing-mods.txt in the cache. First missing mod: "+missing[0];
            return outcome;
        }

        // Step 5: Configure user.ltx + portable Mod Organizer 2 profile
        progress(new LiveProgressEvent { StepIndex = 5, Title = "Configuring Mod Organizer 2", Detail = "Writing portable profile and settings…", Percent = 95 });
        string userLtxPath = Path.Combine(anomalyDir, "appdata", "user.ltx");
        Directory.CreateDirectory(Path.GetDirectoryName(userLtxPath));
        if (!File.Exists(userLtxPath)) Guard.AtomicWriteAllText(userLtxPath,defaultUserLtx);

        string profileDir = Path.Combine(gammaDir, "profiles", "G.A.M.M.A");
        Directory.CreateDirectory(profileDir);
        foreach (string name in Catalog.Profile(modlistTxt))
        {
            if (name.EndsWith("_separator", StringComparison.OrdinalIgnoreCase))
                Directory.CreateDirectory(Guard.Child(modsDir, name));
        }
        string profileFile=Path.Combine(profileDir,"modlist.txt");
        if (File.Exists(profileFile) && File.ReadAllText(profileFile)!=modlistTxt)
            throw new IOException("A customized MO2 profile already exists. It has been preserved. Use a fresh folder for a new installation.");
        if(!File.Exists(profileFile)) Guard.AtomicWriteAllText(profileFile,modlistTxt);
        if (!File.Exists(Path.Combine(profileDir,"settings.txt"))) File.WriteAllText(Path.Combine(profileDir, "settings.txt"), "[General]\r\nLocalSaves=false\r\nLocalSettings=true\r\nAutomaticArchiveInvalidation=false\r\n");
        File.WriteAllText(Path.Combine(gammaDir, "portable.txt"), "");
        string bin = anomalyDir.Replace('\\', '/') + "/bin";
        string ini=Path.Combine(gammaDir,"ModOrganizer.ini");
        if(File.Exists(ini))
        {
            var backup=Directory.CreateDirectory(Path.Combine(cacheDir,"backups")).FullName;
            File.Copy(ini,Path.Combine(backup,"ModOrganizer-"+Guid.NewGuid().ToString("N")+".ini"));
        }
        File.WriteAllLines(ini, new[]
        {
            "[General]", "gameName=STALKER Anomaly", "gamePath=" + Profile.GamePath(anomalyDir),
            "selected_profile=@ByteArray(G.A.M.M.A)", "first_start=false", "version=" + Catalog.Mo2Version,
            "[customExecutables]", "size=1", @"1\title=Anomaly (DX11)",
            "1\\binary=\"" + bin + "/AnomalyDX11.exe\"", "1\\workingDirectory=\"" + bin + "\"",
            @"1\arguments=", @"1\hide=false", "[Settings]", "MainWindow_executablesListBox_index=0"
        });

        Guard.Require(File.Exists(Path.Combine(gammaDir,"ModOrganizer.exe")) && File.Exists(Path.Combine(anomalyDir,"bin","AnomalyDX11.exe")),"Missing MO2 or DX11 executable.");
        Guard.AtomicWriteAllText(Path.Combine(installRoot, "install-live.json"),
            new JavaScriptSerializer().Serialize(new
            {
                Schema = 1,
                Revision = Catalog.Revision,
                InstalledUtc = DateTime.UtcNow.ToString("o"),
                InstalledMods = installedCount,
                SkippedMods = skippedCount,
                ManualRemaining = manualQueue.Count
            }));

        outcome.Succeeded = true;
        outcome.Summary = "Files installed. Open Mod Organizer 2 and run Anomaly (DX11) to test the game.";
        progress(new LiveProgressEvent { StepIndex = 5, Title = "Done", Detail = outcome.Summary, Percent = 100 });
        return outcome;
        }
        }
    }
}
