using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using System.Threading;
using System.Security.Cryptography;

static class Guard
{
    public static void Require(bool ok, string reason)
    {
        if (!ok) throw new InvalidDataException(reason);
    }

    // Apply Windows filename rules even when tests run on Unix.
    public static string Relative(string path)
    {
        var parts = path.Replace('\\','/').Split('/');
        foreach (string part in parts)
            Require(part.Length > 0 && !part.EndsWith(".") && !part.EndsWith(" ") &&
                !Regex.IsMatch(part, @"[\x00-\x1f<>:""|?*]|^(CON|PRN|AUX|NUL|CONIN\$|CONOUT\$|COM[0-9¹²³]|LPT[0-9¹²³]) *(?:\.|$)",RegexOptions.IgnoreCase),
                "Unsafe path component in " + path);
        return String.Join("/", parts);
    }

    public static string Child(string root,string relative)
    {
        var path = Path.Combine(root,Relative(relative).Replace('/',Path.DirectorySeparatorChar));
        Require(path.Length < 248, "Path too long. Choose a shorter root. " + relative);
        return path;
    }

    public static void Plain(string path)
    {
        Require((File.GetAttributes(path) & FileAttributes.ReparsePoint)==0,"Linked file or directory refused: " + path);
    }

    public static string Hash(Stream stream,CancellationToken token)
    {
        using (var sha = SHA256.Create())
        {
            var buffer = new byte[1024*1024];
            int n;
            while ((n=stream.Read(buffer,0,buffer.Length))>0)
            {
                token.ThrowIfCancellationRequested();
                sha.TransformBlock(buffer,0,n,null,0);
            }
            sha.TransformFinalBlock(buffer,0,0);
            return BitConverter.ToString(sha.Hash).Replace("-","").ToLowerInvariant();
        }
    }

    public static string Digest(string path,CancellationToken token)
    {
        Plain(path);
        using (var input = File.OpenRead(path)) return Hash(input,token);
    }
}

sealed class Mod
{
    public int Number;
    public string Source, Patch, Name, Page, Archive, Md5;
    public string[] Selections;
    public string Folder { get { return Number+"- "+Name+" "+Patch; } }
}

static class Catalog
{
    public const string Revision = "91ad3917ee9d13ddc43e734fc85c4c895206ad21";
    public const string Raw = "https://raw.githubusercontent.com/Grokitach/Stalker_GAMMA/"+Revision+"/G.A.M.M.A/";
    public const string Maker = "modpack_data/modpack_maker_list.txt";
    public const string Order = "modpack_data/modlist.txt";
    public const string Defaults = "modpack_patches/appdata/user.ltx";
    public const string BaseName = "Anomaly-1.5.3-Full.2.7z";
    public const string BaseHash = "e564d9110e673eacfa5604b0837f6e6208eae4cd46cd5682326ed59f931527ae";
    public static readonly Dictionary<string,string> Hashes = new Dictionary<string,string> {
        {Maker,"6acb4720f705bbecf0a61cb4ff5aa4ee3b38fb4843cd417ab032e2a1f96fadc4"},
        {Order,"97e5ae965699987a51e388807feb4312f439186e43796245bf7f70818d994c1a"},
        {Defaults,"064c44982555b2c88df956cc042768aee5e73ec7a08168ebb520e48a5170f93e"}
    };

    public static List<Mod> Parse(string data)
    {
        int index=0;
        var mods=new List<Mod>();
        foreach (var line in data.Split('\n'))
        {
            if (String.IsNullOrWhiteSpace(line)) continue;
            index++; // Category headings occupy a number in the upstream profile.
            var f=line.TrimEnd('\r').Split('\t').Select(x=>x.Trim()).ToArray();
            var error="Unsupported maker record "+index;
            if (f.Length==1 && Regex.IsMatch(f[0],@"^[\w (),.-]+$")) continue;
            Uri link;
            Guard.Require(f.Length>=4 && f.Length<=7 && Uri.TryCreate(f[0],UriKind.Absolute,out link)
                && link.Scheme=="https" && link.IsDefaultPort && link.UserInfo==""
                && (link.Host=="github.com" || link.Host=="www.moddb.com")
                && f[1]!="" && f[2]!="" && f[3]!="",error);
            var mod=new Mod {Number=index, Source=f[0], Patch=f[2],Name=f[3], Page=f.ElementAtOrDefault(4)};
            Guard.Require(!Guard.Relative(mod.Folder).Contains("/"),error);
            mod.Selections=f[1].Split(':').Select(x=>{
                x=x.Trim();
                if (x.StartsWith("\\") && !x.StartsWith("\\\\")) x=x.Substring(1);
                Guard.Require(!Regex.IsMatch(x,@"^[a-zA-Z]$"),error);
                return Guard.Relative(x);
            }).ToArray();
            if (f.Length>=6)
            {
                string tail=String.Join(" ",f.Skip(5)).Trim();
                var match=Regex.Match(tail,@"^(?:(.+?)\s+)?([a-fA-F0-9]{32})$");
                Guard.Require(match.Success,error+" (archive identity)");
                mod.Archive=match.Groups[1].Value;
                if (mod.Archive!="") Guard.Require(!Guard.Relative(mod.Archive).Contains("/"),error);
                mod.Md5=match.Groups[2].Value;
            }
            mods.Add(mod);
        }
        Guard.Require(mods.Count>0,"No mod records.");
        return mods;
    }

    public static string[] Profile(string data)
    {
        var names=new List<string>();
        foreach(var raw in data.Split('\n'))
        {
            var line=raw.TrimEnd();
            if (line=="" || line.StartsWith("#")) continue;
            Guard.Require((line[0]=='+' || line[0]=='-') && !Guard.Relative(line.Substring(1)).Contains("/"),"Invalid profile entry: "+line);
            names.Add(line.Substring(1));
        }
        Guard.Require(names.Count>0,"Empty MO2 profile.");
        return names.ToArray();
    }
}
