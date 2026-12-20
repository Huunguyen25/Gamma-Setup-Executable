using System;
using System.IO;
using System.Diagnostics;
using System.Text;
using System.Linq;
using System.Collections.Generic;
using System.Threading;
using System.Text.RegularExpressions;

sealed class SevenZip
{
    readonly string tool;
    public SevenZip(string path) { tool=Path.GetFullPath(path); }

    void Run(string args,string working,CancellationToken token,Action<string> output)
    {
        token.ThrowIfCancellationRequested();
        var start=new ProcessStartInfo(tool,args) {
            WorkingDirectory=working, UseShellExecute=false, CreateNoWindow=true,
            RedirectStandardInput=true, RedirectStandardOutput=true, StandardOutputEncoding=Encoding.UTF8
        };
        using (var p=Process.Start(start))
        {
            p.StandardInput.Close();
            Action stop=()=>{try { if (!p.HasExited) p.Kill(); } catch (InvalidOperationException) {} };
            using (token.Register(stop))
            {
                try
                {
                    string line;
                    while ((line=p.StandardOutput.ReadLine())!=null) output(line);
                    p.WaitForExit();
                    token.ThrowIfCancellationRequested();
                    Guard.Require(p.ExitCode==0,"7zr failed ("+p.ExitCode+"). Check archive integrity and available disk space.");
                }
                finally { stop(); p.WaitForExit(); }
            }
        }
    }

    internal static Dictionary<string,long> Inspect(IEnumerable<string> lines,long budget)
    {
        var entries=new Dictionary<string,long>(StringComparer.OrdinalIgnoreCase);
        var row=new Dictionary<string,string>();
        foreach (var line in lines.Concat(new[]{""}))
        {
            if (line!="")
            {
                int pos=line.IndexOf(" = ",StringComparison.Ordinal);
                Guard.Require(pos>0,"Malformed archive listing.");
                var key=line.Substring(0,pos);
                Guard.Require(!row.ContainsKey(key) && !key.Contains("Link") && key!="Alternate Stream","Unsupported archive metadata: "+key);
                row.Add(key,line.Substring(pos+3));
                continue;
            }
            if (row.Count==0) continue;
            string path=Guard.Relative(row["Path"]);
            string attr=row["Attributes"];
            long size=0;
            Guard.Require(!entries.ContainsKey(path) && entries.Count<300000 &&
                !Regex.IsMatch(attr,@"^[^ ]*L| [^d-]") && row["Encrypted"]=="-" &&
                long.TryParse(row["Size"],out size) && size>=0 && size<=budget,
                "Unsafe, oversized or duplicate archive entry: "+path);
            budget-=size;
            entries.Add(path,attr.StartsWith("D")?-1:size);
            row.Clear();
        }
        Guard.Require(entries.Count>0,"Empty archive.");
        return entries;
    }

    public static IEnumerable<string> Files(string dir)
    {
        Guard.Plain(dir);
        foreach(var path in Directory.EnumerateFileSystemEntries(dir))
        {
            Guard.Plain(path);
            if (Directory.Exists(path)) { foreach(var child in Files(path)) yield return child; }
            else yield return path;
        }
    }

    public void Extract(string source,string hash,string dest,long budget,CancellationToken token)
    {
        source=Path.GetFullPath(source);
        Guard.Plain(source);
        Guard.Require(!Directory.Exists(dest) && !source.Contains("\""),"Invalid archive or destination.");
        using (var input=File.Open(source,FileMode.Open,FileAccess.Read,FileShare.Read))
        {
            Guard.Require(Guard.Hash(input,token)==hash,"SHA-256 mismatch: "+Path.GetFileName(source));
            var listing=new List<string>();
            string options=" -t7z -sccUTF-8 -- \""+source+"\"";
            Run("l -ba -slt"+options,Path.GetDirectoryName(dest),token,line=>{
                Guard.Require(listing.Count<4000000 && line.Length<4096,"Archive listing too large.");
                listing.Add(line);
            });
            var expected=Inspect(listing,budget);
            foreach(var path in expected.Keys) Guard.Child(dest,path);
            Directory.CreateDirectory(dest);
            Run("x -aos -y -bb0"+options,dest,token,line=>{});
            foreach(var file in Files(dest))
            {
                token.ThrowIfCancellationRequested();
                var key=file.Substring(dest.Length+1).Replace('\\','/');
                long length;
                Guard.Require(expected.TryGetValue(key,out length) && new FileInfo(file).Length==length,"Archive contents changed: "+key);
                expected.Remove(key);
            }
            Guard.Require(expected.Values.All(x=>x<0),"Incomplete extraction.");
        }
    }
}
