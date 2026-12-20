using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Collections.Generic;
using System.Threading;
using System.Web.Script.Serialization;

sealed class Artifact
{
    public string Source { get; set; }
    public string Hash { get; set; }
    public long ExpandedLimit { get; set; }
    [ScriptIgnore] public string LocalPath {get;set;}
}

sealed class Plan
{
    public string Revision { get; set; }
    public string MakerHash { get; set; }
    public string ProfileHash { get; set; }
    public string DefaultHash { get; set; }
    public Artifact Anomaly { get; set; }
    public Artifact Organizer { get; set; }
    public Artifact Gamma { get; set; }
    public Dictionary<string,Artifact> Mods=new Dictionary<string,Artifact>();
}

sealed class Receipt
{
    public int Schema=1;
    public Plan Plan;
    public string Destination;
    public Dictionary<string,string> Inventory=new Dictionary<string,string>();
}

static class Profile
{
    public static string GamePath(string path)
    {
        // Qt byte array with UTF-8 bytes. Escape every byte to avoid greedy hex escapes.
        return "@ByteArray("+String.Concat(Encoding.UTF8.GetBytes(path.Replace('\\','/')).Select(b=>"\\x"+b.ToString("x2")))+")";
    }

    public static void Write(string gamma,string game,string order)
    {
        string dir=Path.Combine(gamma,"profiles","G.A.M.M.A");
        Directory.CreateDirectory(dir);
        foreach(string name in Catalog.Profile(order))
        {
            var folder=Guard.Child(gamma,"mods/"+name);
            if(name.EndsWith("_separator")) Directory.CreateDirectory(folder);
            Guard.Require(Directory.Exists(folder),"No verified mapping for profile entry "+name);
        }
        File.WriteAllText(Path.Combine(dir,"modlist.txt"),order);
        File.WriteAllText(Path.Combine(dir,"settings.txt"),"[General]\r\nLocalSaves=false\r\nLocalSettings=true\r\nAutomaticArchiveInvalidation=false\r\n");
        File.WriteAllText(Path.Combine(gamma,"portable.txt"),"");
        string bin=game.Replace('\\','/')+"/bin";
        Guard.Require(bin.IndexOfAny(new[]{'"','\r','\n'})<0,"Unsupported executable path.");
        File.WriteAllLines(Path.Combine(gamma,"ModOrganizer.ini"),new[]{
            "[General]","gameName=STALKER Anomaly","gamePath="+GamePath(game),
            "selected_profile=@ByteArray(G.A.M.M.A)","first_start=false","version=2.5.2",
            "[customExecutables]","size=1",@"1\title=Anomaly (DX11)",
            "1\\binary=\""+bin+"/AnomalyDX11.exe\"","1\\workingDirectory=\""+bin+"\"",
            @"1\arguments=",@"1\hide=false","[Settings]","MainWindow_executablesListBox_index=0"
        });
    }
}

sealed class InstallJob
{
    readonly SevenZip archives;
    readonly CancellationToken token;
    readonly Action<string> report;
    public InstallJob(SevenZip archives,CancellationToken token,Action<string> progress)
    {
        this.archives=archives; this.token=token; report=progress;
    }

    void Copy(string from,string to,bool overlay)
    {
        Guard.Require(Directory.Exists(from),"Missing input "+from);
        foreach(string file in SevenZip.Files(from))
        {
            token.ThrowIfCancellationRequested();
            var target=Guard.Child(to,file.Substring(from.Length+1));
            Directory.CreateDirectory(Path.GetDirectoryName(target));
            File.Copy(file,target,overlay);
        }
    }

    void AddMod(string input,string mods,Mod mod)
    {
        string folder=Guard.Child(mods,mod.Folder);
        Guard.Require(!Directory.Exists(folder),"Duplicate mod "+mod.Folder);
        foreach (var selection in mod.Selections)
        {
            string source=selection=="0"?input:Guard.Child(input,selection);
            if(!Directory.Exists(Path.Combine(source,"gamedata")))
            {
                Guard.Require(selection!="0","Unknown mod root for "+mod.Folder);
                Copy(source,Path.Combine(folder,"gamedata"),true);
            }
            else foreach(string part in new[]{"gamedata","db","appdata","fomod"})
            {
                var child=Path.Combine(source,part);
                if(Directory.Exists(child)) Copy(child,Path.Combine(folder,part),true);
            }
        }
        Guard.Require(Directory.Exists(folder) && SevenZip.Files(folder).Any(),"Empty mod "+mod.Folder);
        foreach(var file in SevenZip.Files(folder))
            Guard.Require(!new[]{".exe",".dll",".cmd",".bat",".ps1",".lnk",".com",".scr",".msi",".vbs",".js"}.Contains(Path.GetExtension(file),StringComparer.OrdinalIgnoreCase),"Executable content needs review: "+mod.Folder);
        File.WriteAllLines(Path.Combine(folder,"meta.ini"),new[]{"[General]","url="+new Uri(mod.Source).AbsoluteUri,"repository=Other"});
    }

    void Expand(Artifact item,string dest)
    {
        token.ThrowIfCancellationRequested();
        report("Verifying and extracting "+item.Source);
        archives.Extract(item.LocalPath,item.Hash,dest,item.ExpandedLimit,token);
    }

    // Only trusted, fully resolved plans are constructed in code. Never deserialize a downloaded plan for execution.
    public Receipt Fresh(string destination,Plan plan)
    {
        destination=Path.GetFullPath(destination);
        Guard.Require(!Directory.Exists(destination) && !File.Exists(destination),"Choose a new installation directory. Existing data is preserved.");
        var parent=Directory.GetParent(destination);
        Guard.Require(parent!=null && parent.Exists,"Choose an existing parent.");
        for(var dir=parent;dir!=null;dir=dir.Parent) Guard.Plain(dir.FullName);
        var work=Path.Combine(parent.FullName,".gs-"+Guid.NewGuid().ToString("N"));
        var staged=Path.Combine(work,"install");
        var game=Path.Combine(staged,"Anomaly");
        var gamma=Path.Combine(staged,"GAMMA");
        using(var gate=new FileStream(destination+".install.lock",FileMode.CreateNew,FileAccess.Write,FileShare.None,1,FileOptions.DeleteOnClose))
        {
            Directory.CreateDirectory(staged);
            try
            {
                Expand(plan.Gamma,Path.Combine(work,"upstream"));
                string pack=Path.Combine(work,"upstream","G.A.M.M.A");
                var maker=Guard.Child(pack,Catalog.Maker);
                var order=Guard.Child(pack,Catalog.Order);
                var defaults=Guard.Child(pack,Catalog.Defaults);
                Guard.Require(Guard.Digest(maker,token)==plan.MakerHash && Guard.Digest(order,token)==plan.ProfileHash &&
                    Guard.Digest(defaults,token)==plan.DefaultHash,"Mixed revision or altered upstream files.");
                var mods=Catalog.Parse(File.ReadAllText(maker));
                Guard.Require(plan.Mods.Count==mods.Count && mods.All(m=>plan.Mods.ContainsKey(m.Number.ToString()) && plan.Mods[m.Number.ToString()].Source==m.Source),
                    "Incomplete archive identities for "+plan.Revision);
                Expand(plan.Anomaly,game);
                Expand(plan.Organizer,gamma);
                string modRoot=Path.Combine(gamma,"mods");
                foreach(var mod in mods)
                {
                    string temp=Path.Combine(work,"mod"+mod.Number);
                    Expand(plan.Mods[mod.Number.ToString()],temp);
                    AddMod(temp,modRoot,mod);
                    Directory.Delete(temp,true);
                }
                Copy(Path.Combine(pack,"modpack_addons"),modRoot,true);
                Copy(Path.Combine(pack,"modpack_patches"),game,true);
                Guard.Require(File.Exists(Path.Combine(game,"AnomalyLauncher.exe")) &&
                    File.Exists(Path.Combine(game,"bin","AnomalyDX11.exe")) && File.Exists(Path.Combine(gamma,"ModOrganizer.exe")) &&
                    Guard.Digest(Path.Combine(game,"appdata","user.ltx"),token)==plan.DefaultHash,"Missing engine, MO2 or patched settings.");
                Profile.Write(gamma,Path.Combine(destination,"Anomaly"),File.ReadAllText(order));
                report("Recording installed files");
                var receipt=new Receipt {Destination=destination,Plan=plan};
                foreach(var file in SevenZip.Files(staged))
                {
                    var key=file.Substring(staged.Length+1).Replace('\\','/');
                    if(!UserOwned(key)) receipt.Inventory.Add(key,Guard.Digest(file,token));
                }
                File.WriteAllText(Path.Combine(staged,"install.json"),Json().Serialize(receipt));
                token.ThrowIfCancellationRequested();
                Directory.Move(staged,destination);
                return receipt;
            }
            finally { if(Directory.Exists(work)) Directory.Delete(work,true); }
        }
    }

    static JavaScriptSerializer Json() { return new JavaScriptSerializer { MaxJsonLength=64000000 }; }
    static bool UserOwned(string key)
    {
        return new[]{"Anomaly/appdata/","GAMMA/profiles/","GAMMA/ModOrganizer.ini","GAMMA/overwrite/"}
            .Any(prefix=>key.StartsWith(prefix,StringComparison.OrdinalIgnoreCase));
    }

    public static IEnumerable<string> Verify(string root,CancellationToken token)
    {
        Guard.Plain(root);
        var path=Path.Combine(root,"install.json");
        Guard.Plain(path);
        var receipt=Json().Deserialize<Receipt>(File.ReadAllText(path));
        Guard.Require(receipt.Schema==1 && receipt.Inventory.Count>0 && receipt.Destination==Path.GetFullPath(root),"Unknown installation state.");
        foreach(var item in receipt.Inventory)
        {
            token.ThrowIfCancellationRequested();
            var file=Guard.Child(root,item.Key);
            for(var d=Directory.GetParent(file);d!=null && d.FullName!=root;d=d.Parent)
                if(d.Exists) Guard.Plain(d.FullName);
            if(!File.Exists(file)) yield return "Missing: "+item.Key;
            else if(Guard.Digest(file,token)!=item.Value) yield return "Changed: "+item.Key;
        }
    }
}
