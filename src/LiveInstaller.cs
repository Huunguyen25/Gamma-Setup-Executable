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
    public string ExpectedMd5;
    public bool Deferred;
    public bool BlockedRequest;
}

sealed class LiveInstallOutcome
{
    public bool Succeeded;
    public bool MissingFullSevenZip;
    public bool BrowserVerification;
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
    // One network operation at a time against ModDB. Never rotate IPs or bypass challenges.
    static string FetchFailure(Exception ex)
    {
        if (ex is OperationCanceledException) return "Request timed out.";
        return ex.GetType().Name + ": " + ex.Message;
    }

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
        if (!String.IsNullOrEmpty(installRoot)) candidates.Add(Path.Combine(installRoot,Catalog.BaseName));
        if (!String.IsNullOrEmpty(cacheDir))
        {
            candidates.Add(Path.Combine(cacheDir, "downloads", Catalog.BaseName));
            candidates.Add(Path.Combine(cacheDir, Catalog.BaseName));
            candidates.Add(Path.Combine(cacheDir, Catalog.BaseHash));
        }
        if(!String.IsNullOrEmpty(installRoot) && String.Equals(Path.GetFileName(installRoot),LiveSupport.ParentFolder,StringComparison.OrdinalIgnoreCase))
        {
            string parent=Path.GetDirectoryName(installRoot);
            if(!String.IsNullOrEmpty(parent)) candidates.Add(Path.Combine(parent,Catalog.BaseName));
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
        Action<LiveProgressEvent> progress, string expectedMd5 = null, bool singleAttempt = false, string expectedSha256 = null)
    {
        Uri uri;
        Guard.Require(Uri.TryCreate(url, UriKind.Absolute, out uri) && uri.Scheme == "https" && allowedHosts.Contains(uri.Host),
            "Blocked unauthorized download host: " + url);

        Directory.CreateDirectory(Path.GetDirectoryName(destPath));
        string part = destPath + ".part";
        string validator = part + ".etag";
        if(File.Exists(part)) Guard.Plain(part);
        if(File.Exists(validator)) Guard.Plain(validator);
        string[] saved = File.Exists(validator) ? File.ReadAllLines(validator) : new string[0];
        string checksumIdentity=!String.IsNullOrEmpty(expectedSha256)?"sha256:"+expectedSha256:
            !String.IsNullOrEmpty(expectedMd5)?"md5:"+expectedMd5:null;
        bool checksumResume=checksumIdentity!=null;
        Func<bool> matchesChecksum=()=>!String.IsNullOrEmpty(expectedSha256)?
            Guard.Digest(part,token).Equals(expectedSha256,StringComparison.OrdinalIgnoreCase):
            String.IsNullOrEmpty(expectedMd5) || Guard.Md5Digest(part,token).Equals(expectedMd5,StringComparison.OrdinalIgnoreCase);
        bool canResume = saved.Length == 2 && (checksumResume ? saved[0]==checksumIdentity : saved[0] == url && saved[1].StartsWith("\""));
        long existing = canResume && File.Exists(part) ? new FileInfo(part).Length : 0;
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            timeout.CancelAfter(TimeSpan.FromSeconds(60));
            {
                var previous = existing > 0 ? new PartialMeta { ETag = checksumResume ? null : saved[1] } : null;
                using (var resp = await transfer.SendWithRedirectsAndRetries(url, existing, previous, timeout.Token, singleAttempt).ConfigureAwait(false))
                {
                    // Classify protection and rate limits before attempting to read an archive.
                    if(SourceHttpException.IsChallenge(resp))
                        throw SourceHttpException.FromResponse(resp,"Archive transfer: "+label);
                    if (resp.StatusCode != HttpStatusCode.OK && resp.StatusCode != HttpStatusCode.PartialContent &&
                        !(existing > 0 && resp.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable))
                        throw await ResponseFailure(resp,"Archive transfer: "+label,timeout.Token).ConfigureAwait(false);
                    if(resp.Content!=null && resp.Content.Headers.ContentType!=null &&
                       resp.Content.Headers.ContentType.MediaType.Equals("text/html",StringComparison.OrdinalIgnoreCase))
                        throw await ResponseFailure(resp,"Archive transfer: "+label,timeout.Token).ConfigureAwait(false);
                    var range = resp.Content == null ? null : resp.Content.Headers.ContentRange;
                    var etag = resp.Headers.ETag;
                    bool resumed = resp.StatusCode == HttpStatusCode.PartialContent && existing > 0;
                    if(existing>0 && checksumResume && resp.StatusCode==HttpStatusCode.RequestedRangeNotSatisfiable &&
                        range!=null && range.Length==existing && LiveSupport.HasPayload(part) && matchesChecksum() &&
                        (expectedSize<=0 || existing==expectedSize))
                    {
                        File.Delete(validator);
                        LiveSupport.PublishDownload(part,destPath);
                        return;
                    }
                    if (existing > 0 && (resp.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable ||
                        (resumed && (range == null || range.Unit != "bytes" || range.From != existing || !range.Length.HasValue ||
                         range.To != range.Length.Value-1 || (!checksumResume && (etag == null || etag.ToString() != saved[1]))))))
                    {
                        File.Delete(validator);
                        resp.Dispose();
                        await DownloadToFileAsync(url, destPath, label, stepIndex, expectedSize, token, progress, expectedMd5, singleAttempt, expectedSha256).ConfigureAwait(false);
                        return;
                    }
                    if (!resumed && resp.StatusCode != HttpStatusCode.OK) throw new SourceHttpException((int)resp.StatusCode,label);
                    Guard.Require(resp.Content!=null,"Server returned no archive body for "+label);
                    long total = resumed ? range.Length.Value : (resp.Content.Headers.ContentLength ?? -1);
                    if (expectedSize > 0 && total >= 0) Guard.Require(expectedSize == total,"Unexpected file size for "+label);
                    if (!resumed)
                    {
                        if (File.Exists(validator)) File.Delete(validator);
                        if (File.Exists(part)) File.Delete(part);
                        if(checksumResume) File.WriteAllLines(validator,new[]{checksumIdentity,"checksum"});
                        else if (etag != null && !etag.IsWeak) File.WriteAllLines(validator,new[]{url,etag.ToString()});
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
                    if(total>=0 && received!=total) throw new SourceHttpException(200,"Incomplete transfer: "+label,DownloadFailureKind.Transient);
                    if(expectedSize>0 && received!=expectedSize) throw new SourceHttpException(200,"Size mismatch: "+label,DownloadFailureKind.InvalidArchive);
                }
            }
        }
        if(!LiveSupport.HasPayload(part) || checksumResume && !matchesChecksum())
        {
            File.Delete(part); File.Delete(validator);
            throw new SourceHttpException(200,label,DownloadFailureKind.InvalidArchive);
        }
        if (File.Exists(validator)) File.Delete(validator);
        LiveSupport.PublishDownload(part,destPath);
    }

    static async Task<SourceHttpException> ResponseFailure(HttpResponseMessage response,string label,CancellationToken token)
    {
        string body=null;
        if(!SourceHttpException.IsChallenge(response) && response.Content!=null)
        {
            // Bounded inspection only; never record or expose raw verification pages.
            try
            {
                using(token.Register(response.Dispose))
                {
                    await response.Content.LoadIntoBufferAsync(65536).ConfigureAwait(false);
                    body=await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                }
            }
            catch(Exception) when(!token.IsCancellationRequested) {}
        }
        token.ThrowIfCancellationRequested();
        return SourceHttpException.FromResponse(response,label,body);
    }

    async Task<string> FetchStringAsync(string url, CancellationToken token, bool singleAttempt=false)
    {
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            timeout.CancelAfter(TimeSpan.FromSeconds(45));
            using (var resp = await transfer.SendWithRedirectsAndRetries(url,0,null,timeout.Token,singleAttempt).ConfigureAwait(false))
            {
                if (!resp.IsSuccessStatusCode || SourceHttpException.IsChallenge(resp)) throw await ResponseFailure(resp,"Metadata page: "+new Uri(url).GetLeftPart(UriPartial.Path),timeout.Token).ConfigureAwait(false);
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
        StandardSetup.RequireIndependentRoot(installRoot);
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
        StandardSetup.MarkIndependentRoot(installRoot);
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
        var provider = new ModDbCircuit(Path.Combine(cacheDir,"moddb-cooldown.txt"));
        Func<int,Task<bool>> waitForModDb=step=>provider.WaitForRetryAsync(seconds=>progress(new LiveProgressEvent {
            StepIndex=step,Title="ModDB cooldown",Percent=-1,
            Detail=seconds>0 ? "Continuing automatically in "+seconds+" seconds. Stop keeps your downloads." : "Resuming pending downloads…"
        }),token);
        var mirrorPreferences = new MirrorPreferences((url,ct)=>FetchStringAsync(url,ct,true));

        string importFolder=null;
        string importPreference=Path.Combine(cacheDir,"import-folder.txt");
        if(File.Exists(importPreference))
        {
            try { Guard.Plain(importPreference); importFolder=File.ReadAllText(importPreference).Trim(); }
            catch(Exception ex) when(ex is IOException || ex is UnauthorizedAccessException || ex is InvalidDataException) { }
        }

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
            if(!haveValidAnomaly && !String.IsNullOrWhiteSpace(importFolder))
            {
                foreach(var folder in ArchiveImportIndex.Folders(installRoot,cacheDir,importFolder))
                {
                    token.ThrowIfCancellationRequested();
                    if(!Directory.Exists(folder)) continue;
                    Guard.Plain(folder);
                    var candidate=new[]{Catalog.BaseName,"Anomaly-1.5.3-Full.7z"}
                        .Select(name=>Path.Combine(folder,name))
                        .FirstOrDefault(file=>File.Exists(file) && file!=anomalyArchive &&
                            Guard.Digest(file,token).Equals(Catalog.BaseHash,StringComparison.OrdinalIgnoreCase));
                    if(candidate==null) continue;
                    anomalyArchive=candidate;
                    haveValidAnomaly=true;
                    break;
                }
            }
            if (!haveValidAnomaly)
            {
                string failure=null;
                bool waited=false;
                while(!haveValidAnomaly)
                {
                    if(provider.Paused)
                    {
                        if(waited || !await waitForModDb(1).ConfigureAwait(false)) { failure=provider.Reason; break; }
                        waited=true;
                    }

                    try
                    {
                        anomalyArchive=Path.Combine(dlDir,Catalog.BaseName);
                        var service=new ModDbDownloadService((url,ct)=>FetchStringAsync(url,ct,true),
                            (url,ct)=>DownloadToFileAsync(url,anomalyArchive,"Downloading Anomaly 1.5.3",1,-1,ct,progress,null,true,Catalog.BaseHash),
                            provider.PaceAsync,preferences:mirrorPreferences);
                        await service.RunAsync(Catalog.BaseModDbUrl,Catalog.BaseName,token).ConfigureAwait(false);
                        haveValidAnomaly=true;
                    }
                    catch(Exception ex) when(!token.IsCancellationRequested)
                    {
                        failure=FetchFailure(ex);
                        var status=ex as SourceHttpException;
                        if(status!=null && (status.Kind==DownloadFailureKind.RateLimited || status.Kind==DownloadFailureKind.Challenge || status.RetryAfter.HasValue))
                            provider.Block(status);
                        if(!provider.Paused) break;
                    }
                }
                if (!haveValidAnomaly)
                {
                    outcome.BrowserVerification=provider.Challenge;
                    outcome.ManualDownloads.Add(new ManualDownloadItem
                    {
                        Name = "S.T.A.L.K.E.R. Anomaly 1.5.3",
                        FileName = Catalog.BaseName,
                        Url = Catalog.BaseModDbUrl,
                        Reason = failure ?? "Anomaly archive checksum did not match.",
                        Deferred = provider.Paused
                    });
                    outcome.Summary = "Download Anomaly 1.5.3 in your browser, save it to "+dlDir+", then resume setup.";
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
        int bundled=OfficialDownloads.FillMissing(mods,Catalog.Hashes[Catalog.Maker]);
        string browserDownloads=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),"Downloads");
        progress(new LiveProgressEvent {StepIndex=3,Title="Archive identity check",
            Detail=mods.Count(m=>!String.IsNullOrEmpty(m.Md5))+" entries have checksums. "+bundled+" from bundled v920 data.",Percent=-1});
        var coreRepos = new[] { SpecialRepos.StalkerGamma, SpecialRepos.GammaSetup, SpecialRepos.GammaLargeFilesV2, SpecialRepos.TeivazGunslinger };
        string coreStamp = String.Join("|",coreRepos.Select(r=>r.CommitSha)) + "|" + Catalog.Hashes[Catalog.Maker];
        var profileNames=Catalog.Profile(modlistTxt);
        var coreArchives=new Dictionary<SpecialRepoSpec,string>();
        foreach(var repo in coreRepos)
        {
            token.ThrowIfCancellationRequested();
            var zip=Path.Combine(dlDir,repo.Repo+"-"+repo.CommitSha.Substring(0,8)+".zip");
            if(!LiveSupport.HasPayload(zip))
                await DownloadToFileAsync(repo.ArchiveUrl,zip,"Downloading "+repo.Repo,3,-1,token,progress).ConfigureAwait(false);
            coreArchives.Add(repo,zip);
        }

        // Step 4: Individual mods (concurrent download + verify + extract)
        int rarNeeded = mods.Count(m => !String.IsNullOrEmpty(m.Archive) && m.Archive.EndsWith(".rar", StringComparison.OrdinalIgnoreCase));
        if (rarNeeded > 0 && !extractor.HasFullExtractor)
        {
            outcome.MissingFullSevenZip = true;
            outcome.Warnings.Add(rarNeeded + " mod(s) are .rar archives and need 7-Zip installed (7-zip.org) for automatic extraction.");
        }

        var manualQueue = new ConcurrentDictionary<int,ManualDownloadItem>();
        var retryMods = new ConcurrentDictionary<int,Mod>();
        var journal = new LiveResumeJournal(Path.Combine(cacheDir,"live-resume.json"),installRoot,coreStamp);
        var downloadCache = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);
        int done = 0;
        int installedCount = 0;
        int skippedCount = 0;
        var locks = new ConcurrentDictionary<string,SemaphoreSlim>(StringComparer.OrdinalIgnoreCase);

        // #2 is the actual theme. Other entries sharing its URL are placeholders.
        var realMods = mods.Where(m => m.Number==2 || m.Source!=Catalog.GammaLargeFilesPlaceholderUrl).ToList();
        int totalMods=realMods.Count;
        // A filename alone cannot identify an archive across unrelated source URLs.
        var archiveNames = LiveSupport.SafeArchiveNames(realMods,ArchiveName);
        // Snapshot only known archive folders. Browser Downloads retains its cheap name-based lookup.
        var localImports = new Lazy<ArchiveImportIndex>(()=>new ArchiveImportIndex(
            ArchiveImportIndex.Folders(installRoot,cacheDir,importFolder),token));
        var nestedDownloads=ArchiveImportIndex.LegacyDownloads(installRoot);
        if(nestedDownloads!=null)
            progress(new LiveProgressEvent {StepIndex=4,Title="Found existing GAMMA downloads",
                Detail="Checking published checksums against "+nestedDownloads,Percent=-1});
        var conflicts = realMods.Where(m=>archiveNames[m.Number]!=ArchiveName(m)).ToList();
        if (conflicts.Count>0)
            progress(new LiveProgressEvent { StepIndex=4,Title="Archive mapping audit",Detail=conflicts.Count+" entries have conflicting archive identities; using isolated cache names.",Percent=-1 });
        using (var modDbGate = new SemaphoreSlim(1,1))
        using (var gate = new SemaphoreSlim(4, 4))
        {
            Func<Mod,bool,Task> process = async (mod,secondPass) =>
            {
                await gate.WaitAsync(token).ConfigureAwait(false);
                string result = "Interrupted";
                string fileName = archiveNames[mod.Number];
                string identity = mod.Source + "|" + (mod.Md5 ?? "") + "|" + fileName;
                string journalKey=mod.Folder+"|"+identity;
                Action<string,bool,bool> fail = (reason,deferred,retryable) =>
                {
                    reason = DiagnosticsLog.Redact(reason).Replace('\r',' ').Replace('\n',' ');
                    result = (deferred ? "Deferred: " : "Pending: ") + reason;
                    manualQueue[mod.Number]=new ManualDownloadItem { Name=mod.Name, FileName=fileName, Url=mod.Page??mod.Source, Reason=reason, ExpectedMd5=mod.Md5, Deferred=deferred };
                    journal.Set(journalKey,deferred?"Deferred":"ManualRequired");
                    if(retryable && !secondPass) retryMods[mod.Number]=mod;
                };
                try
                {
                    token.ThrowIfCancellationRequested();
                    string modFolder=Guard.Child(modsDir,mod.Folder);
                    string receipt=Path.Combine(cacheDir,"base-"+mod.Number+".json");
                    string recipe=new JavaScriptSerializer().Serialize(new {
                        Version=1,Root=installRoot,Revision=coreStamp,Key=journalKey,Selections=mod.Selections
                    });
                    string localArchive = Path.Combine(dlDir, fileName);

                    // A manually selected file may no longer be available after
                    // restart. An explicit replacement must still be checked.
                    if(!File.Exists(localArchive) && !SelectedFiles.ContainsKey(fileName) &&
                        !downloadCache.ContainsKey(identity) && BaseReceipt.Matches(receipt,modFolder,recipe,null,token))
                    {
                        Interlocked.Increment(ref skippedCount);
                        result="Verified base";
                        journal.Set(journalKey,"Installed");
                        return;
                    }
                    var sourceLock=locks.GetOrAdd(identity,key=>new SemaphoreSlim(1,1));
                    await sourceLock.WaitAsync(token).ConfigureAwait(false);
                    try
                    {
                    if (!downloadCache.TryGetValue(identity, out _))
                    {
                        string selected;
                        if(SelectedFiles.TryGetValue(fileName,out selected))
                        {
                            Guard.Require(LiveSupport.MatchesArchive(selected,mod.Md5,token),"Selected archive is invalid or checksum does not match.");
                            localArchive=selected;
                        }
                        bool cached=LiveSupport.MatchesArchive(localArchive,mod.Md5,token);
                        // Previously cached ambiguous names are only reusable with a matching published digest.
                        if(!cached && fileName!=ArchiveName(mod) && !String.IsNullOrEmpty(mod.Md5))
                        {
                            string old=Path.Combine(dlDir,ArchiveName(mod));
                            if(LiveSupport.MatchesArchive(old,mod.Md5,token)) { localArchive=old; cached=true; }
                        }
                        if (!cached && !String.IsNullOrEmpty(mod.Md5))
                        {
                            // An older run may have used a synthetic filename before metadata
                            // was enriched. Reuse it only when its published digest matches.
                            foreach(var extension in new[]{".zip",".7z",".rar"})
                            {
                                string old=Path.Combine(dlDir,"mod-"+mod.Number+extension);
                                if(LiveSupport.MatchesArchive(old,mod.Md5,token)) { localArchive=old; cached=true; break; }
                            }
                        }
                        if (!cached && !String.IsNullOrEmpty(mod.Md5))
                        {
                            string manual=LiveSupport.FindImportedArchive(importFolder,ArchiveName(mod),mod.Source,mod.Md5,token)
                                ?? LiveSupport.FindImportedArchive(browserDownloads,ArchiveName(mod),mod.Source,mod.Md5,token)
                                ?? localImports.Value.Find(ArchiveName(mod),mod.Md5,token);
                            if(manual!=null)
                            {
                                localArchive=manual;
                                cached=true;
                                progress(new LiveProgressEvent {StepIndex=4,Title="Matched local archive",
                                    Detail=mod.Name+" — "+Path.GetFileName(manual),Percent=-1});
                            }
                        }
                        if (!cached)
                        {
                            bool isModDb=mod.Provider==ModProvider.ModDb;
                            if (isModDb) await modDbGate.WaitAsync(token).ConfigureAwait(false);
                            try
                            {
                                if (isModDb && provider.Paused)
                                {
                                    fail("No request sent for this mod. ModDB paused: " + provider.Reason +
                                        (String.IsNullOrEmpty(mod.Md5) ? ". No published checksum for automatic import." : ". No matching local archive found."),true,false);
                                    return;
                                }
                                journal.Set(journalKey,"Downloading");
                                if(isModDb)
                                {
                                    var service=new ModDbDownloadService(
                                        (url,ct)=>FetchStringAsync(url,ct,true),
                                        (url,ct)=>DownloadToFileAsync(url,localArchive,mod.Name,4,-1,ct,null,mod.Md5,true),
                                        provider.PaceAsync,preferences:mirrorPreferences);
                                    await service.RunAsync(mod.Source,ArchiveName(mod),token).ConfigureAwait(false);
                                    provider.Success();
                                }
                                else await DownloadToFileAsync(mod.Source,localArchive,mod.Name,4,-1,token,null,mod.Md5).ConfigureAwait(false);
                            }
                            catch (Exception ex) when (!token.IsCancellationRequested)
                            {
                                string reason=FetchFailure(ex);
                                var status=ex as SourceHttpException;
                                if(isModDb && status!=null && (status.Kind==DownloadFailureKind.RateLimited || status.Kind==DownloadFailureKind.Challenge || status.RetryAfter.HasValue))
                                    provider.Block(status);
                                else if(isModDb && status!=null && status.Kind==DownloadFailureKind.Forbidden)
                                    provider.Failure(reason,false);
                                bool restricted=isModDb && status!=null &&
                                    (status.Kind==DownloadFailureKind.RateLimited || status.Kind==DownloadFailureKind.Challenge || status.RetryAfter.HasValue);
                                fail(reason,restricted,(!isModDb || !provider.Paused) && ModDbDownloadService.IsTransient(ex));
                                if(isModDb && provider.Paused) manualQueue[mod.Number].BlockedRequest=true;
                                return;
                            }
                            finally { if(isModDb) modDbGate.Release(); }
                        }
                        downloadCache[identity] = localArchive;
                    }

                    }
                    finally { sourceLock.Release(); }
                    string archiveToUse = downloadCache[identity];
                    if(!String.IsNullOrEmpty(mod.Md5))
                        Guard.Require(Guard.Md5Digest(archiveToUse,token).Equals(mod.Md5,StringComparison.OrdinalIgnoreCase),"Checksum mismatch: "+fileName);
                    journal.Set(journalKey,String.IsNullOrEmpty(mod.Md5)?"Downloaded":"DownloadedVerified");
                    string sha = Guard.Digest(archiveToUse, token);
                    if(BaseReceipt.Matches(receipt,modFolder,recipe,sha,token))
                    {
                        Interlocked.Increment(ref skippedCount);
                        result="Verified base";
                        journal.Set(journalKey,"Installed");
                        return;
                    }
                    var kind = SevenZip.DetectKind(archiveToUse);
                    if (kind == ArchiveKind.Rar && !extractor.HasFullExtractor)
                    {
                        fail("Needs 7-Zip (7-zip.org) for .rar extraction.",false,false);
                        return;
                    }

                    string staged=Path.Combine(gammaDir,".mod-"+Guid.NewGuid().ToString("N").Substring(0,10));
                    string tempMod = Path.Combine(workDir, "m-" + mod.Number + "-" + Guid.NewGuid().ToString("N").Substring(0, 6));
                    try
                    {
                        journal.Set(journalKey,"Extracting");
                        extractor.Extract(archiveToUse, sha, tempMod, 15L * 1024 * 1024 * 1024, token);
                        ExtractModSelections(tempMod, staged, mod, token);
                        var prepared=Guard.Child(staged,mod.Folder);
                        BaseReceipt.Publish(receipt,prepared,modFolder,recipe,sha,token);
                        Interlocked.Increment(ref installedCount);
                        result = "Installed";
                        journal.Set(journalKey,"Installed");
                    }
                    finally
                    {
                        if (Directory.Exists(staged)) { try { Directory.Delete(staged,true); } catch(IOException) {} }
                        if (Directory.Exists(tempMod)) { try { Directory.Delete(tempMod, true); } catch { } }
                    }
                }
                catch (Exception ex) when (!token.IsCancellationRequested && (ex is InvalidDataException || ex is IOException || ex is OperationCanceledException))
                {
                    fail(FetchFailure(ex),false,false);
                }
                finally
                {
                    int cur = secondPass ? totalMods : Interlocked.Increment(ref done);
                    progress(new LiveProgressEvent
                    {
                        StepIndex = 4,
                        Title = secondPass ? "Retrying failed downloads" : "Checked " + cur + " / " + totalMods + " mods",
                        Detail = result + " — " + mod.Name + " | Installed " + Volatile.Read(ref installedCount) +
                            ", already present " + Volatile.Read(ref skippedCount) + ", pending " + manualQueue.Count,
                        Percent = Math.Min(100, ((Volatile.Read(ref installedCount)+Volatile.Read(ref skippedCount)) * 100) / Math.Max(1, totalMods))
                    });
                    gate.Release();
                }
            };

            try
            {
                await Task.WhenAll(realMods.Select(m=>process(m,false))).ConfigureAwait(false);
                // Finish local and GitHub work before waiting. Revisit only the
                // blocked requests, once, after the provider's deadline.
                var deferred=realMods.Where(m=>m.Provider==ModProvider.ModDb &&
                    manualQueue.TryGetValue(m.Number,out var item) && item.Deferred).ToList();
                if(deferred.Count>0 && await waitForModDb(4).ConfigureAwait(false))
                    foreach(var mod in deferred) retryMods[mod.Number]=mod;
                foreach(var mod in retryMods.Values.OrderBy(m=>m.Number))
                {
                    token.ThrowIfCancellationRequested();
                    if(mod.Provider==ModProvider.ModDb && provider.Paused) continue;
                    ManualDownloadItem ignored;
                    manualQueue.TryRemove(mod.Number,out ignored);
                    await process(mod,true).ConfigureAwait(false);
                }
            }
            finally { journal.Flush(); }
        }

        token.ThrowIfCancellationRequested();
        outcome.InstalledMods=installedCount;
        outcome.SkippedMods=skippedCount;
        outcome.ManualDownloads.AddRange(manualQueue.Values.OrderByDescending(m=>m.BlockedRequest).ThenBy(m=>m.Deferred).ThenBy(m=>m.Name));
        if(journal.Warning!=null) outcome.Warnings.Add(journal.Warning);
        if (manualQueue.Count>0)
        {
            outcome.BrowserVerification=provider.Challenge && manualQueue.Values.Any(m=>m.Deferred);
            var pending=Path.Combine(cacheDir,"pending-downloads.txt");
            Guard.AtomicWriteAllText(pending,String.Join(Environment.NewLine,outcome.ManualDownloads.Select(m=>
                m.Name+" | "+m.FileName+" | "+(String.IsNullOrEmpty(m.ExpectedMd5)?"No published MD5":"MD5 "+m.ExpectedMd5)+" | "+m.Reason+" | "+m.Url)));
            outcome.Summary=installedCount+" installed, "+skippedCount+" already present, "+manualQueue.Values.Count(m=>!m.Deferred)+" failed, "+manualQueue.Values.Count(m=>m.Deferred)+" deferred."+
                (provider.Paused ? " ModDB paused: "+provider.Reason : "")+
                " Resume to use local archives or retry after the cooldown.";
            if(outcome.BrowserVerification)
                outcome.Summary=manualQueue.Count+" pending. ModDB requires browser verification. Import existing GAMMA downloads or use Standard mode in a separate folder.";
            progress(new LiveProgressEvent { StepIndex=4,Title="Setup paused",Detail=outcome.Summary,Percent=-1 });
            return outcome;
        }
        string oldPending=Path.Combine(cacheDir,"pending-downloads.txt");
        if(File.Exists(oldPending)) { Guard.Plain(oldPending); File.Delete(oldPending); }
        // Replay after every completed base pass. A legacy presence checkpoint
        // cannot tell whether a rebuilt base has displaced a previous overlay.
        var stage=Path.Combine(workDir,"c-"+Guid.NewGuid().ToString("N").Substring(0,8));
        var patches=new List<string>();
        try
        {
            // Special content first. Preserve the previous relative order of the
            // two definition repositories until verified against a clean install.
            foreach(var repo in new[]{SpecialRepos.GammaLargeFilesV2,SpecialRepos.TeivazGunslinger,
                                      SpecialRepos.StalkerGamma,SpecialRepos.GammaSetup})
            {
                token.ThrowIfCancellationRequested();
                var zip=coreArchives[repo];
                var output=Path.Combine(stage,"r");
                progress(new LiveProgressEvent { StepIndex=5,Title="Applying "+repo.Repo,Detail="Merging GAMMA files…",Percent=-1 });
                extractor.Extract(zip,Guard.Digest(zip,token),output,new ArchiveOptions {
                    ExpandedBudget=30L*1024*1024*1024, StripSingleTopLevel=true,
                    ExpectedTopLevel=repo.ArchivePrefix+"-"+repo.CommitSha,
                    ProjectPath=name=>LiveSupport.Project(repo,name)
                },token);
                if(repo==SpecialRepos.GammaLargeFilesV2)
                    SpecialRepos.OverlayDirectory(output,modsDir,true,true,token);
                else if(repo==SpecialRepos.TeivazGunslinger)
                {
                    var guns=mods.Single(m=>m.Number==312 && m.Name=="Gunslinger Guns for Anomaly");
                    LiveSupport.ApplyGuns(output,Guard.Child(modsDir,guns.Folder),token);
                }
                else
                {
                    CopyDirectory(Path.Combine(output,"m"),modsDir,true,token);
                    var patch=Path.Combine(stage,"p"+patches.Count);
                    Directory.Move(Path.Combine(output,"p"),patch);
                    patches.Add(patch);
                }
                Directory.Delete(output,true);
            }

            var missing=LiveSupport.MissingEnabled(modlistTxt,modsDir);
            var missingPath=Path.Combine(cacheDir,"missing-mods.txt");
            if(missing.Length!=0)
            {
                Guard.AtomicWriteAllText(missingPath,String.Join(Environment.NewLine,missing));
                outcome.Summary=missing.Length+" enabled mods missing. See missing-mods.txt in the cache. First missing mod: "+missing[0];
                return outcome;
            }

            if(File.Exists(missingPath)) { Guard.Plain(missingPath); File.Delete(missingPath); }

            // Step 5: Configure user.ltx + portable Mod Organizer 2 profile
            progress(new LiveProgressEvent { StepIndex = 5, Title = "Configuring Mod Organizer 2", Detail = "Writing portable profile and settings…", Percent = 95 });
            token.ThrowIfCancellationRequested();
            string userLtxPath = Path.Combine(anomalyDir, "appdata", "user.ltx");
            Directory.CreateDirectory(Path.GetDirectoryName(userLtxPath));
            if (!File.Exists(userLtxPath)) Guard.AtomicWriteAllText(userLtxPath,defaultUserLtx);

            string profileDir = Path.Combine(gammaDir, "profiles", "G.A.M.M.A");
            Directory.CreateDirectory(profileDir);
            foreach (string name in profileNames)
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

            foreach(var patch in patches) CopyDirectory(patch,anomalyDir,true,token);
        }
        finally
        {
            if(Directory.Exists(stage)) Directory.Delete(stage,true);
        }
        Guard.Require(File.Exists(Path.Combine(gammaDir,"ModOrganizer.exe")) && File.Exists(Path.Combine(anomalyDir,"bin","AnomalyDX11.exe")),"Missing MO2 or DX11 executable.");
        token.ThrowIfCancellationRequested();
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

