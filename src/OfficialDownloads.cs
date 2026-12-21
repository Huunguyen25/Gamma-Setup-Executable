using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

// Names and compatibility hashes from GAMMA's public catalog. Never use
// these records to generate links or replace newer published checksums.
static class OfficialDownloads
{
    const string MakerHash="6acb4720f705bbecf0a61cb4ff5aa4ee3b38fb4843cd417ab032e2a1f96fadc4";
    const string Prefix="https://www.moddb.com/addons/start/";
    static readonly Lazy<Dictionary<string,Mod>> entries=new Lazy<Dictionary<string,Mod>>(Load);
    internal static IEnumerable<Mod> Entries => entries.Value.Values;

    static Dictionary<string,Mod> Load()
    {
        var result=new Dictionary<string,Mod>(StringComparer.Ordinal);
        using(var stream=typeof(OfficialDownloads).Assembly.GetManifestResourceStream("moddb-v920.tsv"))
        {
            Guard.Require(stream!=null,"Missing bundled ModDB archive index.");
            using(var reader=new StreamReader(stream))
            {
                string line;
                while((line=reader.ReadLine())!=null)
                {
                    var f=line.Split('\t');
                    Guard.Require(f.Length==3 && Regex.IsMatch(f[0],@"^[0-9]+$") &&
                        Regex.IsMatch(f[1],@"^[a-f0-9]{32}$") && !Guard.Relative(f[2]).Contains("/"),
                        "Invalid bundled ModDB record.");
                    var source=Prefix+f[0];
                    result.Add(source,new Mod {Source=source,Md5=f[1],Archive=f[2]});
                }
            }
        }
        return result;
    }

    internal static int FillMissing(IEnumerable<Mod> mods,string verifiedMakerHash)
    {
        if(verifiedMakerHash!=MakerHash) return 0;
        int count=0;
        foreach(var mod in mods)
        {
            Mod match;
            if(!String.IsNullOrEmpty(mod.Md5) || !entries.Value.TryGetValue(mod.Source,out match)) continue;
            if(!String.IsNullOrEmpty(mod.Archive) && mod.Archive!=match.Archive) continue;
            mod.Md5=match.Md5;
            mod.Archive=match.Archive;
            count++;
        }
        return count;
    }

    // No network calls, tool launches, raw URLs, command lines or output files.
    internal static string Compare(string selected,CancellationToken token,Action<string> progress)
    {
        Guard.Plain(selected);
        string gamma=selected;
        if(Path.GetFileName(selected).Equals("downloads",StringComparison.OrdinalIgnoreCase))
            gamma=Path.GetDirectoryName(selected);
        else if(!Directory.Exists(Path.Combine(selected,"downloads")))
        {
            if(Directory.Exists(Path.Combine(selected,"STALKER","GAMMA","downloads")))
                gamma=Path.Combine(selected,"STALKER","GAMMA");
            else gamma=Path.Combine(selected,"GAMMA");
        }
        var folder=Path.Combine(gamma,"downloads");
        Guard.Require(Directory.Exists(folder),"Select the official GAMMA folder or its downloads folder.");
        for(var dir=new DirectoryInfo(folder);dir!=null;dir=dir.Parent) Guard.Plain(dir.FullName);
        var report=new StringBuilder();
        var installer=Path.Combine(gamma,".Grok's Modpack Installer");
        if(Directory.Exists(installer))
        {
            Guard.Plain(installer);
            report.AppendLine("Official installer folder found. List contents alone do not prove which URLs the launcher requested.");
            // Count only URL categories in the local lists. Never export signed links.
            foreach(var name in new[]{"mods.txt","mods_to_check.txt","mirrors.txt"})
            {
                var path=Path.Combine(installer,name);
                if(!File.Exists(path)) { report.AppendLine(name+" unavailable"); continue; }
                Guard.Plain(path);
                if(new FileInfo(path).Length>4000000) { report.AppendLine(name+" larger than 4 MB, skipped"); continue; }
                var lines=File.ReadAllLines(path);
                int starts=0,mirrors=0,api=0;
                foreach(var line in lines)
                {
                    token.ThrowIfCancellationRequested();
                    if(line.IndexOf("moddb.com/addons/start/",StringComparison.OrdinalIgnoreCase)>=0) starts++;
                    if(line.IndexOf("moddb.com/downloads/mirror/",StringComparison.OrdinalIgnoreCase)>=0) mirrors++;
                    if(line.IndexOf("stalker-gamma.com/api/",StringComparison.OrdinalIgnoreCase)>=0) api++;
                }
                report.AppendLine(name+" ("+lines.Length+" lines)   Start pages "+starts+"   Mirror links "+mirrors+"   GAMMA API "+api);
            }
        }
        else report.AppendLine("No official installer folder alongside downloads. Archive check only.");
        var archives=Entries.OrderBy(m=>m.Archive,StringComparer.OrdinalIgnoreCase).ToArray();
        var byDigest=archives.ToDictionary(m=>m.Md5,StringComparer.OrdinalIgnoreCase);
        var expected=new HashSet<string>(archives.Select(m=>m.Archive),StringComparer.OrdinalIgnoreCase);
        var matched=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var found=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var files=Directory.EnumerateFiles(folder).Where(f=>new[]{".zip",".rar",".7z"}.Contains(Path.GetExtension(f),StringComparer.OrdinalIgnoreCase))
            .OrderByDescending(f=>expected.Contains(Path.GetFileName(f))).ToArray();
        int unreadable=0;
        for(int i=0;i<files.Length && matched.Count<archives.Length;i++)
        {
            token.ThrowIfCancellationRequested();
            var file=files[i];
            var name=Path.GetFileName(file);
            found.Add(name);
            progress("Checking "+(i+1)+" / "+files.Length+" archives. Matched "+matched.Count+" / "+archives.Length+".");
            try
            {
                Guard.Plain(file);
                Mod mod;
                if(LiveSupport.HasPayload(file) && byDigest.TryGetValue(Guard.Md5Digest(file,token),out mod))
                    matched.Add(mod.Archive);
            }
            catch(Exception ex) when(ex is IOException || ex is UnauthorizedAccessException || ex is InvalidDataException)
            { unreadable++; }
        }
        report.Insert(0,"ModDB v920   "+matched.Count+" / "+archives.Length+" matched by MD5. Unreadable files "+unreadable+"."+Environment.NewLine);
        foreach(var id in new[]{"222467","233156"})
        {
            var archive=entries.Value[Prefix+id].Archive;
            report.AppendLine(archive+"   "+(matched.Contains(archive)?"matched":found.Contains(archive)?"unverified":"missing"));
        }
        foreach(var mod in archives)
            if(!matched.Contains(mod.Archive))
                report.AppendLine((found.Contains(mod.Archive)?"Unverified   ":"Missing   ")+mod.Archive);
        return report.ToString();
    }
}
