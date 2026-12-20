using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using System.Collections.Generic;
using System.Web.Script.Serialization;

static class LiveSupport
{
    public static string ChooseRoot(string selected)
    {
        string full=Path.GetFullPath(selected);
        if(full==Path.GetPathRoot(full)) return Path.Combine(full,"STALKER");
        string dir = full.TrimEnd(Path.DirectorySeparatorChar);
        if (String.Equals(Path.GetFileName(dir), "STALKER", StringComparison.OrdinalIgnoreCase) ||
            Directory.Exists(Path.Combine(dir, ".gamma-cache")) ||
            Directory.Exists(Path.Combine(dir, "Anomaly")) || Directory.Exists(Path.Combine(dir, "GAMMA")) ||
            File.Exists(Path.Combine(dir, "install-live.json")) || File.Exists(Path.Combine(dir, "install.json")))
            return dir;
        return Path.Combine(dir, "STALKER");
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

    public static void ApplyGuns(string source,string target,CancellationToken token)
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
            count++;
        }
        Guard.Require(count>0,"No Gunslinger gamedata files found.");
    }

    // Preserve the pinned ordering and extraction instructions even if the API changes.
    public static List<Mod> Resolve(string maker,string tsv)
    {
        var mods=Catalog.Parse(maker);
        if(String.IsNullOrWhiteSpace(tsv)) return mods;
        List<Mod> live;
        try { live=Catalog.Parse(tsv); }
        catch(InvalidDataException) { return mods; }
        var byNumber=live.ToDictionary(m=>m.Number);
        foreach(var mod in mods)
        {
            Mod row;
            if(!byNumber.TryGetValue(mod.Number,out row) || row.Source!=mod.Source ||
               row.Folder!=mod.Folder || !row.Selections.SequenceEqual(mod.Selections) ||
               (mod.Md5!=null && mod.Md5!=row.Md5)) continue;
            if(!String.IsNullOrEmpty(row.Archive)) mod.Archive=row.Archive;
            if(!String.IsNullOrEmpty(row.Md5)) mod.Md5=row.Md5;
        }
        return mods;
    }

    public static bool HasPayload(string file)
    {
        if(!File.Exists(file)) return false;
        using(var input=File.OpenRead(file))
        {
            byte[] b=new byte[8];
            if(input.Read(b,0,b.Length)<8) return false;
            var prefix=BitConverter.ToString(b);
            if(prefix.StartsWith("50-4B-03-04"))
            {
                try
                {
                    input.Position=0;
                    using(var zip=new ZipArchive(input,ZipArchiveMode.Read,true)) return zip.Entries.Count>0;
                }
                catch(InvalidDataException) { return false; }
            }
            return prefix.StartsWith("37-7A-BC-AF-27-1C") ||
                prefix.StartsWith("52-61-72-21-1A-07");
        }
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
