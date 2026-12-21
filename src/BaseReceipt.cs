using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Web.Script.Serialization;

// A base receipt describes only selected archive output, never unrelated files
// carried forward from an older folder. Final overlays can invalidate a base
// on interruption. In that case rebuild it and replay overlays in order.
sealed class BaseReceipt
{
    public string Recipe {get;set;}
    public string ArchiveSha256 {get;set;}
    public Dictionary<string,string> Files {get;set;}

    static JavaScriptSerializer Json() => new JavaScriptSerializer {MaxJsonLength=32*1024*1024};

    public static bool Matches(string path,string folder,string recipe,string sha,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if(!File.Exists(path) || !Directory.Exists(folder)) return false;
        Guard.Plain(path);
        Guard.Plain(folder);
        try
        {
            var r=Json().Deserialize<BaseReceipt>(File.ReadAllText(path));
            if(r==null || r.Recipe!=recipe || r.Files==null ||
                !System.Text.RegularExpressions.Regex.IsMatch(r.ArchiveSha256??"", @"\A[a-f0-9]{64}\z") ||
                (sha!=null && r.ArchiveSha256!=sha) ||
                r.Files.Count<2 || !r.Files.ContainsKey("meta.ini")) return false;
            foreach(var item in r.Files)
            {
                token.ThrowIfCancellationRequested();
                var file=Guard.Child(folder,item.Key);
                if(!File.Exists(file)) return false;
                for(var parent=Path.GetDirectoryName(file);parent!=folder;parent=Path.GetDirectoryName(parent))
                    Guard.Plain(parent);
                if(Guard.Digest(file,token)!=item.Value) return false;
            }
            return true;
        }
        catch(Exception e) when(e is ArgumentException || e is InvalidOperationException ||
            e is InvalidDataException || e is IOException || e is FormatException) { return false; }
    }

    public static void Publish(string path,string prepared,string folder,string recipe,string sha,CancellationToken token)
    {
        var receipt=new BaseReceipt { Recipe=recipe,ArchiveSha256=sha,
            Files=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase) };
        foreach(var file in SevenZip.Files(prepared))
        {
            token.ThrowIfCancellationRequested();
            receipt.Files.Add(file.Substring(prepared.Length+1),Guard.Digest(file,token));
        }
        Guard.Require(receipt.Files.Count>=2 && receipt.Files.ContainsKey("meta.ini"),"Missing base content: "+folder);
        var json=Json().Serialize(receipt);
        string backup=null;
        if(Directory.Exists(folder))
        {
            // Preserve extras in the new tree and retain the original, including
            // any customized files that collide with the selected archive.
            foreach(var old in SevenZip.Files(folder))
            {
                token.ThrowIfCancellationRequested();
                var dest=Guard.Child(prepared,old.Substring(folder.Length+1));
                if(File.Exists(dest)) continue;
                Directory.CreateDirectory(Path.GetDirectoryName(dest));
                File.Copy(old,dest);
            }
            var gamma=Directory.GetParent(folder).Parent.FullName;
            backup=Path.Combine(gamma,".previous-"+Guid.NewGuid().ToString("N").Substring(0,10)+"-"+Path.GetFileName(folder).Split('-')[0]);
        }
        token.ThrowIfCancellationRequested();
        if(backup!=null) Directory.Move(folder,backup);
        try
        {
            Directory.Move(prepared,folder);
            try { Guard.AtomicWriteAllText(path,json); }
            catch { Directory.Move(folder,prepared); throw; }
        }
        catch
        {
            if(backup!=null && !Directory.Exists(folder)) Directory.Move(backup,folder);
            throw;
        }
    }
}
