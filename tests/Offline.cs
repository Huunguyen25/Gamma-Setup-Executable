using System;
using System.IO;
using System.Linq;
using System.Diagnostics;
using System.Threading;
using System.Collections.Generic;
using System.Text;

class Offline
{
    static readonly CancellationToken none=CancellationToken.None;
    static string root, tool;
    static void Check(bool ok,string label)
    {
        if(!ok) throw new Exception(label);
        Console.WriteLine("PASS "+label);
    }
    static void Reject(Action action,string label)
    {
        try { action(); }
        catch(IOException) { Check(true,label);return; }
        catch(InvalidDataException) { Check(true,label);return; }
        throw new Exception("Did not reject "+label);
    }
    static Artifact Pack(string name,Dictionary<string,string> files)
    {
        var folder=Path.Combine(root,name);
        foreach(var pair in files)
        {
            var f=Guard.Child(folder,pair.Key);
            Directory.CreateDirectory(Path.GetDirectoryName(f));
            File.WriteAllText(f,pair.Value);
        }
        string output=folder+".7z";
        using(var proc=Process.Start(new ProcessStartInfo(tool,"a -t7z -bd -bso0 \""+output+"\" ."){WorkingDirectory=folder,UseShellExecute=false}))
        {
            proc.WaitForExit();
            if(proc.ExitCode!=0) throw new Exception("fixture archive failed");
        }
        return new Artifact {Source=name,LocalPath=output,Hash=Guard.Digest(output,none),ExpandedLimit=100000};
    }
    static string Hash(string data) {return Guard.Hash(new MemoryStream(Encoding.UTF8.GetBytes(data)),none);}
    [STAThread]
    static void Main(string[] args)
    {
        tool=Path.GetFullPath(args[0]);
#if WINDOWS_SMOKE
        Smoke.CheckWindow();
#endif
        root=Directory.CreateDirectory(Path.Combine(Path.GetTempPath(),"gs "+Guid.NewGuid())).FullName;
        try { Test(); } finally { Directory.Delete(root,true); }
    }
    static void Test()
    {
        StandardTests.Run(root);
        HttpFixtures.Run(root);
        HttpResilienceTests.Run(root);
        ModDbRecoveryTests.Run(root);
        ArchiveTests.Run(root, tool);
        LiveFlowTests.Run(tool);
        ConfigAndRepairTests.Run(root);
        LifecycleTests.Run(root, tool);
        foreach(string name in new[]{"../x","..\\x","/x","C:\\file","\\\\server\\dir","file:ads","AUX.txt","x. ","ok/../x","bin//x"})
            Reject(()=>Guard.Relative(name),name);
        Reject(()=>SevenZip.Inspect(new[]{"Path = link","Attributes = A lrwxrwxrwx","Encrypted = -","Size = 2"},100),"symlink");
        Reject(()=>SevenZip.Inspect(new[]{"Path = big","Attributes = A","Encrypted = -","Size = 200"},100),"size budget");
        Reject(()=>Catalog.Parse("https://other.invalid/x\t0\t- author\tname"),"unknown provider");
        Reject(()=>Catalog.Parse("https://github.com/x/y\t../x\t- author\tname"),"invalid selection");
        const string url="https://www.moddb.com/addons/start/123";
        string maker="Audio\n"+url+"\tBase:Patch\t- Dev\tFX\n";
        string order="+Audio_separator\n+2- FX - Dev\n+BuiltIn\n";
        string defaults="renderer renderer_r4\n";
        var plan=new Plan {Revision=new string('a',40),MakerHash=Hash(maker),ProfileHash=Hash(order),DefaultHash=Hash(defaults),
            Anomaly=Pack("base",new Dictionary<string,string>{{"AnomalyLauncher.exe","fake"},{"bin/AnomalyDX11.exe","fake"},{"data.txt","stock"}}),
            Organizer=Pack("mo2",new Dictionary<string,string>{{"ModOrganizer.exe","fake"}}),
            Gamma=Pack("pack",new Dictionary<string,string>{{"G.A.M.M.A/"+Catalog.Maker,maker},{"G.A.M.M.A/"+Catalog.Order,order},
                {"G.A.M.M.A/"+Catalog.Defaults,defaults},{"G.A.M.M.A/modpack_patches/data.txt","patched"},{"G.A.M.M.A/modpack_addons/BuiltIn/gamedata/a.txt","builtin"}})};
        var mod=Pack("mod",new Dictionary<string,string>{{"Base/gamedata/sound.txt","original"},{"Patch/sound.txt","overlay"}});
        mod.Source=url;
        plan.Mods.Add("2",mod);
        string dest=Path.Combine(root,"Thử nghiệm");
        var extractor=new SevenZip(tool);
        var job=new InstallJob(extractor,none,Console.WriteLine);
        var cache=new Cache(Path.Combine(root,"cache"),null);
        var cached=cache.Get(mod.Hash,mod.LocalPath,null,100000,none).GetAwaiter().GetResult();
        Check(cache.Get(mod.Hash,null,null,100000,none).GetAwaiter().GetResult()==cached,"offline reuse");
        Reject(()=>cache.Get(new string('0',64),mod.LocalPath,null,100000,none).GetAwaiter().GetResult(),"bad cache import");
        Reject(()=>extractor.Extract(cached,new string('0',64),dest,100000,none),"bad digest");
        var invalid=Path.Combine(root,"invalid");
        File.WriteAllText(invalid,"invalid");
        Reject(()=>extractor.Extract(invalid,Guard.Digest(invalid,none),dest,1000,none),"invalid 7z");
        using(File.Create(dest+".install.lock")) Reject(()=>job.Fresh(dest,plan),"exclusive lock");
        File.Delete(dest+".install.lock");
        plan.DefaultHash=Hash("other");
        Reject(()=>job.Fresh(dest,plan),"mixed revision");
        Check(!Directory.Exists(dest),"no partial promotion");
        plan.DefaultHash=Hash(defaults);
        var cancel=new CancellationTokenSource();
        try { new InstallJob(extractor,cancel.Token,x=>cancel.Cancel()).Fresh(dest,plan); throw new Exception("no cancellation"); }
        catch(OperationCanceledException) {Check(!Directory.Exists(dest),"cancelled before promotion");}
        job.Fresh(dest,plan);
        Func<string,string> read=p=>File.ReadAllText(Guard.Child(dest,p));
        Check(read("GAMMA/profiles/G.A.M.M.A/modlist.txt")==order,"load order");
        Check(read("GAMMA/ModOrganizer.ini").Contains(Profile.GamePath(Path.Combine(dest,"Anomaly"))),"portable path");
        Check(read("GAMMA/mods/2- FX - Dev/gamedata/sound.txt")=="overlay","ordered selections");
        Check(read("Anomaly/data.txt")=="patched" && read("Anomaly/appdata/user.ltx")==defaults,"upstream patches");
        Check(!InstallJob.Verify(dest,none).Any(),"clean inventory");
        File.WriteAllText(Guard.Child(dest,"Anomaly/appdata/user.ltx"),"custom");
        Reject(()=>job.Fresh(dest,plan),"existing install");
        Check(read("Anomaly/appdata/user.ltx")=="custom" && !InstallJob.Verify(dest,none).Any(),"preserve settings");
        File.Delete(Guard.Child(dest,"Anomaly/data.txt"));
        File.WriteAllText(Guard.Child(dest,"GAMMA/mods/BuiltIn/gamedata/a.txt"),"corrupt");
        var issues=InstallJob.Verify(dest,none).ToList();
        Check(issues.Count==2 && issues.Any(x=>x.StartsWith("Missing")) && issues.Any(x=>x.StartsWith("Changed")),"patch and mod damage");
    }
}
