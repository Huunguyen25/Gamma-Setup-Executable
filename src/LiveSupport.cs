using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Collections.Generic;
using System.Web.Script.Serialization;

static class LiveSupport
{
    public const string ParentFolder = "STALKER";
    public static string CacheDir(string root) => Path.Combine(root,".gamma-cache");
    public static string DownloadsDir(string root) => Path.Combine(CacheDir(root),"downloads");
    public static string LegacyStandardCache(string root) => Path.Combine(root,".gamma-standard-cache");

    // Existing installs predate the STALKER convention. Keep their exact root when selected,
    // rather than orphaning the cache or nesting another install inside the original one.
    public static bool ExistingRoot(string dir)
    {
        return File.Exists(Path.Combine(dir,"install-live.json")) ||
            File.Exists(Path.Combine(dir,"install.json")) ||
            File.Exists(Path.Combine(dir,"standard-setup.state")) ||
            File.Exists(Path.Combine(dir,"advanced-setup.state")) ||
            File.Exists(Path.Combine(dir,"Anomaly","bin","AnomalyDX11.exe")) ||
            File.Exists(Path.Combine(dir,"Anomaly","AnomalyLauncher.exe")) ||
            File.Exists(Path.Combine(dir,"GAMMA","ModOrganizer.exe")) ||
            File.Exists(Path.Combine(dir,"GAMMA",".Grok's Modpack Installer","G.A.M.M.A. Launcher.exe")) ||
            Directory.Exists(DownloadsDir(dir)) ||
            Directory.Exists(LegacyStandardCache(dir));
    }

    // Normal selection is always a parent, even if it contains old installation markers.
    // Legacy resume is opt-in, so a stale cache cannot silently change a fresh destination.
    public static string ChooseRoot(string selected, bool legacy = false)
    {
        string full=Path.GetFullPath(selected);
        string volume=Path.GetPathRoot(full);
        string dir=full.TrimEnd(Path.DirectorySeparatorChar,Path.AltDirectorySeparatorChar);
        if(String.Equals(dir,volume.TrimEnd(Path.DirectorySeparatorChar,Path.AltDirectorySeparatorChar),StringComparison.OrdinalIgnoreCase))
        {
            Guard.Require(!legacy,"Choose an existing installation folder, not a drive root.");
            return Path.Combine(volume,ParentFolder);
        }
        if(String.Equals(Path.GetFileName(dir),ParentFolder,StringComparison.OrdinalIgnoreCase))
            return dir;
        if(legacy && ExistingRoot(dir)) return dir;

        // Refuse to nest another installation inside the game/cache. A STALKER child
        // can be recognized without disk I/O; an old root requires explicit resume.
        string child=dir;
        for(string parent=Path.GetDirectoryName(child);!String.IsNullOrEmpty(parent);child=parent,parent=Path.GetDirectoryName(child))
        {
            if(!new[]{"Anomaly","GAMMA",".gamma-cache",".gamma-standard-cache"}.Contains(Path.GetFileName(child),StringComparer.OrdinalIgnoreCase)) continue;
            if(String.Equals(Path.GetFileName(parent),ParentFolder,StringComparison.OrdinalIgnoreCase)) return parent;
            if(legacy && ExistingRoot(parent)) return parent;
        }
        Guard.Require(!legacy,"No existing installation was found. Turn off legacy resume to create STALKER.");
        return Path.Combine(dir,ParentFolder);
    }

    // Call on the validated installation path before any writes, not during a preview.
    public static void RequireNotNested(string root)
    {
        for(var dir=new DirectoryInfo(root);dir.Parent!=null;dir=dir.Parent)
            if(new[]{"Anomaly","GAMMA",".gamma-cache",".gamma-standard-cache"}.Contains(dir.Name,StringComparer.OrdinalIgnoreCase) && ExistingRoot(dir.Parent.FullName))
                throw new IOException("Select the existing installation root instead of a game or cache subfolder.");
    }

    public static bool InProgress(string root)
    {
        return !File.Exists(Path.Combine(root,"install.json")) && !Complete(root) &&
            (Directory.Exists(Path.Combine(root,".gamma-cache","downloads")) ||
             File.Exists(Path.Combine(root,"Anomaly","bin","AnomalyDX11.exe")));
    }

    public static bool Complete(string root)
    {
        var path=Path.Combine(root,"install-live.json");
        if(!File.Exists(path)) return false;
        try
        {
            var row=new JavaScriptSerializer().Deserialize<Dictionary<string,object>>(File.ReadAllText(path));
            return row.ContainsKey("ManualRemaining") && Object.Equals(row["ManualRemaining"],0)
                && File.Exists(Path.Combine(root,"GAMMA","profiles","G.A.M.M.A","modlist.txt"));
        }
        catch(Exception) { return false; }
    }

    // The per-revision folder belongs to GitHub, not to the game.
    public static string Project(SpecialRepoSpec repo,string name)
    {
        if(repo==SpecialRepos.StalkerGamma || repo==SpecialRepos.GammaSetup)
        {
            if(repo==SpecialRepos.StalkerGamma)
            {
                if(!name.StartsWith("G.A.M.M.A/",StringComparison.Ordinal)) return null;
                name=name.Substring("G.A.M.M.A/".Length);
            }
            if(name.StartsWith("modpack_addons/",StringComparison.Ordinal)) return "m/"+name.Substring("modpack_addons/".Length);
            if(name.StartsWith("modpack_patches/",StringComparison.Ordinal)) return "p/"+name.Substring("modpack_patches/".Length);
            return null;
        }
        return name;
    }

    public static void ApplyGuns(string source,string target,CancellationToken token, HashSet<string> files = null)
    {
        int count=0;
        foreach(string file in SevenZip.Files(source).OrderBy(f=>f,StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            string name="/"+file.Substring(source.Length+1).Replace('\\','/');
            int start=name.IndexOf("/gamedata/",StringComparison.OrdinalIgnoreCase);
            if(start<0) continue;
            var dest=Guard.Child(target,name.Substring(start+1));
            Directory.CreateDirectory(Path.GetDirectoryName(dest));
            File.Copy(file,dest,true);
            if(files!=null) files.Add(dest);
            count++;
        }
        Guard.Require(count>0,"No Gunslinger gamedata files found.");
    }

    public static Dictionary<int,string> SafeArchiveNames(List<Mod> mods,Func<Mod,string> name)
    {
        var result=mods.ToDictionary(m=>m.Number,name);
        // Keep valid deduplication for identical source+digest. Never reuse a filename across different identities.
        foreach(var group in mods.GroupBy(name,StringComparer.OrdinalIgnoreCase))
        {
            if(group.Select(m=>m.Source+"|"+(m.Md5??"")).Distinct(StringComparer.Ordinal).Count()<2) continue;
            foreach(var identity in group.GroupBy(m=>m.Source+"|"+(m.Md5??""),StringComparer.Ordinal))
            {
                var first=identity.OrderBy(m=>m.Number).First();
                string candidate="isolated-mod-"+first.Number+Path.GetExtension(name(first));
                while(result.Values.Contains(candidate,StringComparer.OrdinalIgnoreCase)) candidate="x-"+candidate;
                foreach(var m in identity) result[m.Number]=candidate;
            }
        }
        return result;
    }

    public static bool MatchesArchive(string file,string md5,CancellationToken token)
    {
        if(!File.Exists(file)) return false;
        Guard.Plain(file);
        if(!HasPayload(file)) return false;
        return String.IsNullOrEmpty(md5) || Guard.Md5Digest(file,token).Equals(md5,StringComparison.OrdinalIgnoreCase);
    }

    public static void TrackOverlay(HashSet<string> files,string source,string target,bool directoriesOnly,bool includeUserLtx=false)
    {
        var paths=directoriesOnly ? Directory.EnumerateDirectories(source).SelectMany(d=>SevenZip.Files(d)) : SevenZip.Files(source);
        foreach(var file in paths)
        {
            string rel=file.Substring(source.Length+1);
            if(!includeUserLtx && rel.Replace('\\','/').Equals("appdata/user.ltx",StringComparison.OrdinalIgnoreCase)) continue;
            files.Add(Guard.Child(target,rel));
        }
    }

    public sealed class CoreCheckpoint
    {
        public string Root {get;set;}
        public string Stamp {get;set;}
        public string[] Files {get;set;}
    }

    public static void SaveCoreCheckpoint(string path,string root,string stamp,HashSet<string> files)
    {
        string prefix=Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar)+Path.DirectorySeparatorChar;
        Guard.Require(files.Count>0 && files.All(f=>Guard.IsInside(f,prefix)),"Invalid core file inventory.");
        var checkpoint=new CoreCheckpoint {Root=root,Stamp=stamp,Files=files.Select(f=>f.Substring(prefix.Length)).OrderBy(f=>f,StringComparer.OrdinalIgnoreCase).ToArray()};
        var serializer=new JavaScriptSerializer {MaxJsonLength=Int32.MaxValue};
        Guard.AtomicWriteAllText(path,serializer.Serialize(checkpoint));
    }

    // This is a presence checkpoint, not a cryptographic verification of every installed file.
    public static bool CoreReady(string path,string root,string stamp,CancellationToken token)
    {
        if(!File.Exists(path)) return false;
        try
        {
            Guard.Plain(path);
            var serializer=new JavaScriptSerializer {MaxJsonLength=Int32.MaxValue};
            var c=serializer.Deserialize<CoreCheckpoint>(File.ReadAllText(path));
            if(c==null || !String.Equals(c.Root,root,StringComparison.OrdinalIgnoreCase) || c.Stamp!=stamp || c.Files==null || c.Files.Length==0) return false;
            foreach(var rel in c.Files)
            {
                token.ThrowIfCancellationRequested();
                string file=Guard.Child(root,rel);
                if(!File.Exists(file) || !Guard.IsInside(file,root)) return false;
                Guard.Plain(file);
            }
            return true;
        }
        catch(Exception ex) when (ex is IOException || ex is InvalidDataException || ex is ArgumentException || ex is InvalidOperationException || ex is UnauthorizedAccessException) { return false; }
    }

    // Preserve the pinned ordering and extraction instructions even if the API changes.
    public static List<Mod> Resolve(string maker,string tsv)
    {
        var mods=Catalog.Parse(maker);
        List<Mod> live=null;
        if(!String.IsNullOrWhiteSpace(tsv))
            try { live=Catalog.Parse(tsv); }
            catch(InvalidDataException) { }
        if(live!=null)
        {
            // Category insertion changes row numbers. Match immutable source and installation
            // instructions instead; accept only an unambiguous published archive identity.
            var bySource=live.ToLookup(m=>m.Source,StringComparer.Ordinal);
            foreach(var mod in mods)
            {
                var matches=bySource[mod.Source].Where(row=>row.Name==mod.Name &&
                    row.Patch==mod.Patch && row.Selections.SequenceEqual(mod.Selections) &&
                    (String.IsNullOrEmpty(mod.Md5) || mod.Md5==row.Md5) &&
                    !String.IsNullOrEmpty(row.Md5) && !String.IsNullOrEmpty(row.Archive)).ToArray();
                if(matches.Length==0 || matches.Select(row=>row.Archive+"|"+row.Md5).Distinct(StringComparer.Ordinal).Count()!=1) continue;
                mod.Archive=matches[0].Archive;
                mod.Md5=matches[0].Md5;
            }
        }
        foreach(var mod in mods)
        {
            // GitHub repository ID 849555365: old URL redirects to the renamed repository.
            // Preserve the upstream branch and extraction wrapper, not a different mod/version.
            if(mod.Source=="https://github.com/andtheherois/Mark-Switch-10-GAMMA-ver./archive/refs/heads/main.zip" &&
               mod.Name=="Mark Switch")
            {
                mod.Source="https://github.com/andtheherois/Mark-Switch-10-GAMMA-version/archive/refs/heads/main.zip";
                mod.Page="https://github.com/andtheherois/Mark-Switch-10-GAMMA-version";
            }
        }
        return mods;
    }

    // Match explicitly chosen folders and browser Downloads only by published MD5.
    // A browser may save foo (1).zip or the upstream filename instead of the cache name.
    public static string FindImportedArchive(string folder,string name,string source,string md5,CancellationToken token)
    {
        if(String.IsNullOrEmpty(folder) || String.IsNullOrEmpty(md5) || !Directory.Exists(folder)) return null;
        try
        {
            Guard.Plain(folder);
            var names=new HashSet<string>(StringComparer.OrdinalIgnoreCase){name};
            Uri url;
            if(Uri.TryCreate(source,UriKind.Absolute,out url))
            {
                var upstream=Path.GetFileName(Uri.UnescapeDataString(url.AbsolutePath));
                if(new[]{".zip",".7z",".rar"}.Contains(Path.GetExtension(upstream),StringComparer.OrdinalIgnoreCase)) names.Add(upstream);
            }
            foreach(var file in Directory.EnumerateFiles(folder))
            {
                token.ThrowIfCancellationRequested();
                var filename=Path.GetFileName(file);
                var normalized=System.Text.RegularExpressions.Regex.Replace(filename,@" \(\d+\)(?=\.[^.]+$)","");
                if(!names.Contains(filename) && !names.Contains(normalized)) continue;
                try { if(MatchesArchive(file,md5,token)) return file; }
                catch(Exception ex) when(ex is IOException || ex is UnauthorizedAccessException || ex is InvalidDataException) { }
            }
        }
        catch(Exception ex) when(ex is IOException || ex is UnauthorizedAccessException || ex is InvalidDataException) { }
        return null;
    }

    public static bool HasPayload(string file)
    {
        if(!File.Exists(file)) return false;
        using(var input=File.OpenRead(file))
        {
            byte[] b=new byte[8];
            if(input.Read(b,0,b.Length)<8) return false;
            var prefix=BitConverter.ToString(b);
            if(prefix.StartsWith("50-4B-03-04")) return HasZipPayload(input);
            return prefix.StartsWith("37-7A-BC-AF-27-1C") ||
                prefix.StartsWith("52-61-72-21-1A-07");
        }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    static bool HasZipPayload(Stream input)
    {
        try
        {
            input.Position=0;
            using(var zip=new ZipArchive(input,ZipArchiveMode.Read,true)) return zip.Entries.Count>0;
        }
        catch(InvalidDataException) { return false; }
    }

    public static void PublishDownload(string part,string target)
    {
        if(File.Exists(target))
        {
            Guard.Plain(target);
            var previous=Path.Combine(Path.GetDirectoryName(target),"previous-"+Guid.NewGuid().ToString("N"));
            File.Replace(part,target,previous);
        }
        else File.Move(part,target);
    }

    public static string[] MissingEnabled(string profile,string mods)
    {
        return profile.Split('\n').Select(l=>l.TrimEnd()).Where(l=>l.StartsWith("+") && !l.EndsWith("_separator"))
            .Select(l=>l.Substring(1)).Where(n=>{
                var dir=Guard.Child(mods,n);
                return !Directory.Exists(dir) || !SevenZip.Files(dir).Any(f=>!Path.GetFileName(f).Equals("meta.ini",StringComparison.OrdinalIgnoreCase));
            }).ToArray();
    }

    public static string VerifyLayout(string root)
    {
        string reason;
        if(!Mo2Launcher.CanLaunch(root,out reason)) return reason+" Resume setup to continue.";
        var gamma=Path.Combine(root,"GAMMA");
        var names=MissingEnabled(File.ReadAllText(Path.Combine(gamma,"profiles","G.A.M.M.A","modlist.txt")),Path.Combine(gamma,"mods"));
        if(names.Length>0) return names.Length+" enabled mods have no content. First missing mod: "+names[0];
        return "DX11, portable MO2 and enabled mod folders are present. This checks the layout only, not every file checksum.";
    }

    public static string Tool(string folder)
    {
        var file=Path.Combine(folder,"7zr.exe");
        using(var resource=typeof(LiveSupport).Assembly.GetManifestResourceStream("7zr.exe"))
        {
            Guard.Require(resource!=null,"The installer is missing its bundled 7z extractor.");
            using(var dest=File.Open(file,FileMode.CreateNew,FileAccess.Write,FileShare.None)) resource.CopyTo(dest);
        }
        Guard.Require(Guard.Digest(file,CancellationToken.None).Equals("256FECA8E274E5DA655E2A284FABAFD9F554365EB164862089DACD4E8276D282",StringComparison.OrdinalIgnoreCase),"Bundled extractor checksum mismatch.");
        return file;
    }
}



// Access is serialized by the caller. A single 429 or challenge, or three consecutive
// provider failures, stops further remote requests until the user explicitly retries.
sealed class ModDbCircuit
{
    int failures;
    DateTime nextRequestUtc;
    readonly string cooldownPath;
    public ModDbCircuit(string cooldownPath=null)
    {
        this.cooldownPath=cooldownPath;
        if(String.IsNullOrEmpty(cooldownPath) || !File.Exists(cooldownPath)) return;
        DateTime until;
        Guard.Plain(cooldownPath);
        string[] saved=File.ReadAllLines(cooldownPath);
        if(saved.Length>0 && DateTime.TryParse(saved[0],null,System.Globalization.DateTimeStyles.RoundtripKind,out until) && until.ToUniversalTime()>DateTime.UtcNow)
        { Paused=true; Reason=(saved.Length>1 && saved[1]=="challenge"?"Cloudflare challenge; local cooldown until ":"Provider cooldown until ")+until.ToUniversalTime().ToString("u"); }
    }
    public bool Paused {get;private set;}
    public string Reason {get;private set;}
    public async Task PaceAsync(CancellationToken token)
    {
        var wait=nextRequestUtc-DateTime.UtcNow;
        if(wait>TimeSpan.Zero) await Task.Delay(wait,token).ConfigureAwait(false);
        nextRequestUtc=DateTime.UtcNow.AddSeconds(1);
    }
    public void Success() { failures=0; }
    public void Block(SourceHttpException failure)
    {
        TimeSpan wait=failure.RetryAfter??TimeSpan.FromMinutes(failure.Kind==DownloadFailureKind.Challenge?5:1);
        if(wait<TimeSpan.Zero) wait=TimeSpan.Zero;
        if(failure.Kind==DownloadFailureKind.RateLimited || failure.Kind==DownloadFailureKind.Challenge || failure.RetryAfter.HasValue)
        {
            // Store the provider's cooldown across resume clicks. This is one small write per restriction.
            DateTime until=DateTime.UtcNow.Add(wait>TimeSpan.FromDays(365)?TimeSpan.FromDays(365):wait);
            Paused=true; Reason=failure.Message+"; "+(failure.Kind==DownloadFailureKind.Challenge && !failure.RetryAfter.HasValue?"local cooldown until ":"retry after ")+until.ToString("u");
            if(!String.IsNullOrEmpty(cooldownPath))
            {
                try { Guard.AtomicWriteAllText(cooldownPath,until.ToString("o")+(failure.Kind==DownloadFailureKind.Challenge && !failure.RetryAfter.HasValue?Environment.NewLine+"challenge":"")); }
                catch(IOException) { Reason+=" (could not save cooldown)"; }
                catch(UnauthorizedAccessException) { Reason+=" (could not save cooldown)"; }
            }
        }
        else Failure(failure.Message,true);
    }
    public void Failure(string reason,bool immediate)
    {
        failures++;
        if(immediate || failures>=3) { Paused=true; Reason=reason; }
    }
}
