using System;
using System.IO;
using System.Linq;

static class StandardTests
{
    static void Check(bool b,string msg) {if(!b)throw new Exception(msg);Console.WriteLine("PASS "+msg);}
    static void Reject(Action action,string msg)
    {
        try{action();}catch(InvalidDataException){Console.WriteLine("PASS "+msg);return;}
        throw new Exception(msg);
    }
    public static void Run(string parent)
    {
        string fresh=Path.Combine(parent,"new-install");
        string resolved=Path.Combine(fresh,"STALKER");
        Check(LiveSupport.ChooseRoot(fresh)==resolved && !Directory.Exists(fresh),"new selected parent resolves to STALKER without writing during preview");
        Check(LiveSupport.ChooseRoot(resolved)==resolved && LiveSupport.ChooseRoot(resolved+Path.DirectorySeparatorChar)==resolved,"STALKER suffix is idempotent, including trailing separator");
        string volume=Path.GetPathRoot(parent);
        Check(LiveSupport.ChooseRoot(volume)==Path.Combine(volume,"STALKER"),"drive root automatically receives STALKER child");
        Check(LiveSupport.DownloadsDir(resolved)==Path.Combine(resolved,".gamma-cache","downloads"),"shared cache layout for both modes");
        string unrelated=Directory.CreateDirectory(Path.Combine(parent,"unrelated")).FullName;
        Directory.CreateDirectory(Path.Combine(unrelated,"Anomaly"));
        Check(LiveSupport.ChooseRoot(unrelated)==Path.Combine(unrelated,"STALKER"),"unrelated folder name does not bypass STALKER");
        string root=Directory.CreateDirectory(Path.Combine(parent,"standard-mode")).FullName;
        var packages=Standard.Package.All();
        Check(packages.Length==2 && packages[1].FileName=="GAMMA RC3.7z","standard installer retains original archive identities");
        Check(packages[1].Accepts("2ceda1782b0b7737747c16974f1fe014bc1915caf1b08a1cba71e7950485192d") &&
            !packages[1].Accepts(new string('0',64)),"RC3 alternate published checksum retained");
        StandardSetup.MarkStandardRoot(root);
        Check(Directory.Exists(LiveSupport.DownloadsDir(root)),"Standard creates shared cache even for local packages");
        Check(LiveSupport.ChooseRoot(root)==Path.Combine(root,"STALKER"),"existing markers cannot hijack fresh parent selection");
        Check(LiveSupport.ChooseRoot(root,true)==root && LiveSupport.ChooseRoot(LiveSupport.CacheDir(root),true)==root && LiveSupport.ChooseRoot(LiveSupport.DownloadsDir(root),true)==root,"explicit legacy resume preserves original location");
        Check(LiveSupport.ChooseRoot(volume)==Path.Combine(volume,"STALKER"),"drive selection remains independent of prior installation");
        Reject(()=>LiveSupport.ChooseRoot(fresh,true),"legacy option requires an existing install");
        string modern=Directory.CreateDirectory(Path.Combine(parent,"modern","STALKER")).FullName;
        Check(LiveSupport.ChooseRoot(modern)==modern && LiveSupport.ChooseRoot(LiveSupport.DownloadsDir(modern))==modern,"modern root and cache child resolve without nesting");
        string legacy=Directory.CreateDirectory(Path.Combine(parent,"old-standard")).FullName;
        string oldCache=Directory.CreateDirectory(LiveSupport.LegacyStandardCache(legacy)).FullName;
        string oldArchive=Path.Combine(oldCache,"GAMMA RC3.7z");
        File.WriteAllText(oldArchive,"original archive");
        Check(packages[1].Detect(legacy)==oldArchive && LiveSupport.ChooseRoot(legacy,true)==legacy,"legacy Standard cache remains reusable");
        string newArchive=Path.Combine(Directory.CreateDirectory(LiveSupport.DownloadsDir(legacy)).FullName,packages[1].FileName);
        File.WriteAllText(newArchive,"new archive");
        Check(packages[1].Detect(legacy)==newArchive && File.Exists(oldArchive),"new shared cache takes priority without removing legacy archive");
        Check(LiveSupport.ChooseRoot(legacy)==Path.Combine(legacy,"STALKER"),"stale legacy archive cache never overrides fresh destination");
        try { LiveSupport.RequireNotNested(Path.Combine(LiveSupport.DownloadsDir(legacy),"STALKER")); throw new Exception("nested cache installation accepted"); }
        catch(IOException) { Console.WriteLine("PASS nested cache installation rejected"); }
        Reject(()=>StandardSetup.RequireIndependentRoot(root),"Standard root protected from Advanced install");
        string other=Directory.CreateDirectory(Path.Combine(parent,"advanced-mode")).FullName;
        File.WriteAllText(Path.Combine(other,"install-live.json"),"{}");
        Reject(()=>StandardSetup.RequireStandardRoot(other),"Advanced root protected from Standard install");
        string game=Directory.CreateDirectory(Path.Combine(root,"Anomaly")).FullName;
        string gamma=Directory.CreateDirectory(Path.Combine(root,"GAMMA")).FullName;
        string ini="[General]\r\ngameName=Old\r\ngamePath=old\r\nkeep=1\r\n[Settings]\r\ncustomKey=preserve\r\n";
        string bound=StandardSetup.BindGamePath(ini,game);
        Check(bound.Contains("gamePath="+Profile.GamePath(game)) && bound.Contains("keep=1") && bound.Contains("customKey=preserve") &&
            !bound.Contains("gamePath=old"),"MO2 binding preserves unrelated settings");
        File.WriteAllText(Path.Combine(gamma,"ModOrganizer.ini"),bound);
        File.WriteAllText(Path.Combine(gamma,"portable.txt"),"");
        Check(StandardSetup.CorrectMo2(root),"portable MO2 location validated");
        Check(!StandardSetup.CompletionText("Installation finished? no") && !StandardSetup.CompletionText("Installation failed") &&
            StandardSetup.CompletionText("[12:34:56] Installation finished."),"official completion status must match exact positive line");
        string reason;
        Check(!StandardSetup.ReadyLayout(root,out reason),"partial RC3 cannot signal completion");
        Reject(()=>StandardSetup.ConfirmComplete(root),"manual confirmation still requires actual layout");
        File.WriteAllText(Path.Combine(gamma,"ModOrganizer.exe"),"mock");
        string bin=Directory.CreateDirectory(Path.Combine(game,"bin")).FullName;
        File.WriteAllText(Path.Combine(bin,"AnomalyDX11.exe"),"mock");
        string appdata=Directory.CreateDirectory(Path.Combine(game,"appdata")).FullName;
        File.WriteAllText(Path.Combine(appdata,"user.ltx"),"renderer renderer_r4");
        string profile=Directory.CreateDirectory(Path.Combine(gamma,"profiles","G.A.M.M.A")).FullName;
        File.WriteAllText(Path.Combine(profile,"modlist.txt"),"+Required Mod\n");
        Directory.CreateDirectory(Path.Combine(gamma,"mods"));
        Check(!StandardSetup.ReadyLayout(root,out reason),"missing enabled mod blocks Standard completion");
        string mod=Directory.CreateDirectory(Path.Combine(gamma,"mods","Required Mod")).FullName;
        File.WriteAllText(Path.Combine(mod,"payload.txt"),"fixture");
        Check(StandardSetup.ReadyLayout(root,out reason),"complete Standard layout verified");
        StandardSetup.ConfirmComplete(root);
        Check(File.ReadAllText(Path.Combine(root,"standard-setup.state"))=="complete","verified completion checkpoint");
    }
}
