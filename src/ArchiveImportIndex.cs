using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

// A run-local, read-only index of known archive directories. Never searches a drive
// recursively. Hash each candidate at most once per run, and reverify before extraction.
sealed class ArchiveImportIndex
{
    readonly List<string> paths = new List<string>();
    readonly Dictionary<string,string> digests = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
    readonly object sync = new object();

    public ArchiveImportIndex(IEnumerable<string> folders,CancellationToken token)
    {
        var seen=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach(var folder in folders)
        {
            token.ThrowIfCancellationRequested();
            if(String.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder)) continue;
            try
            {
                Guard.Plain(folder);
                foreach(var path in Directory.EnumerateFiles(folder))
                {
                    token.ThrowIfCancellationRequested();
                    if(!new[]{".zip",".7z",".rar"}.Contains(Path.GetExtension(path),StringComparer.OrdinalIgnoreCase)) continue;
                    if(seen.Add(path)) paths.Add(path);
                }
            }
            catch(Exception ex) when(ex is IOException || ex is UnauthorizedAccessException || ex is InvalidDataException) {}
        }
    }

    // A legacy Advanced root can be the parent of a newer official install.
    // Only consult the exact archive path, never the other installation's mods.
    public static string LegacyDownloads(string root)
    {
        if(String.Equals(Path.GetFileName(root),LiveSupport.ParentFolder,StringComparison.OrdinalIgnoreCase)) return null;
        try
        {
            var path=root;
            foreach(var part in new[]{LiveSupport.ParentFolder,"GAMMA","downloads"})
            {
                path=Path.Combine(path,part);
                if(!Directory.Exists(path)) return null;
                Guard.Plain(path);
            }
            return path;
        }
        catch(Exception ex) when(ex is IOException || ex is UnauthorizedAccessException || ex is InvalidDataException)
        { return null; }
    }

    public static IEnumerable<string> Folders(string installRoot,string cacheDir,string selected)
    {
        yield return Path.Combine(cacheDir,"downloads");
        yield return Path.Combine(installRoot,"GAMMA","downloads");
        yield return Path.Combine(installRoot,".gamma-standard-cache");
        var nested=LegacyDownloads(installRoot);
        if(nested!=null) yield return nested;
        if(!String.IsNullOrWhiteSpace(selected))
        {
            yield return selected;
            // Accept the official GAMMA folder or the outer STALKER folder too.
            yield return Path.Combine(selected,"downloads");
            yield return Path.Combine(selected,"GAMMA","downloads");
            yield return Path.Combine(selected,".gamma-cache","downloads");
        }
    }

    public string Find(string name,string md5,CancellationToken token)
    {
        if(String.IsNullOrEmpty(md5)) return null;
        lock(sync)
        {
            token.ThrowIfCancellationRequested();
            // Prefer matching filenames; a renamed file is still accepted by its
            // published digest, not by the filename or archive size alone.
            foreach(var path in paths.OrderBy(p=>String.Equals(Path.GetFileName(p),name,StringComparison.OrdinalIgnoreCase)?0:1))
            {
                token.ThrowIfCancellationRequested();
                string digest;
                if(!digests.TryGetValue(path,out digest))
                {
                    digest=null;
                    try
                    {
                        Guard.Plain(path);
                        if(LiveSupport.HasPayload(path)) digest=Guard.Md5Digest(path,token);
                    }
                    catch(Exception ex) when(ex is IOException || ex is UnauthorizedAccessException || ex is InvalidDataException) {}
                    digests[path]=digest;
                }
                if(String.Equals(digest,md5,StringComparison.OrdinalIgnoreCase) && File.Exists(path)) return path;
            }
            return null;
        }
    }
}
