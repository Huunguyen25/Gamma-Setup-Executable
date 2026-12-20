using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Net.Http;

static class StandardTests
{
    static void Check(bool b,string msg) {if(!b)throw new Exception(msg);Console.WriteLine("PASS "+msg);}
    static void Reject(Action action,string msg)
    {
        try{action();}catch(InvalidDataException){Console.WriteLine("PASS "+msg);return;}
        throw new Exception(msg);
    }
    static string SettingsRoot(string parent,string name)
    {
        string root=Directory.CreateDirectory(Path.Combine(parent,name)).FullName;
        Directory.CreateDirectory(Path.Combine(root,"Anomaly"));
        return root;
    }
    static string SettingsFile(string root) => Path.Combine(root,"Anomaly","appdata","user.ltx");
    static void WriteSettings(string root,string content)
    {
        string path=SettingsFile(root);
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        File.WriteAllText(path,content);
    }

    static void TestSettings(string parent)
    {
        var token=CancellationToken.None;
        Action<string> progress=_=>{};
        string config="default_controls\r\nunbindall\r\nrenderer renderer_r4\r\nrs_v_sync off\r\n";
        byte[] defaults=new UTF8Encoding(false).GetBytes(config);
        string savedHash=Catalog.Hashes[Catalog.Defaults];
        try
        {
            // Fixture only: the production pin remains the actual upstream SHA-256.
            Catalog.Hashes[Catalog.Defaults]=Guard.Hash(new MemoryStream(defaults),token);
            string root=SettingsRoot(parent,"standard-settings");
            int fetched=0,launched=0;
            Func<CancellationToken,byte[]> fetch=ct=>{fetched++;return defaults;};
            Func<bool> launch=()=>{launched++;return false;};
            Check(StandardSetup.InitializeSettings(root,token,progress,fetch,launch) && fetched==1 && launched==0 &&
                File.ReadAllBytes(SettingsFile(root)).SequenceEqual(defaults),"Standard writes exact pinned defaults and skips game launch");
            WriteSettings(root,"renderer renderer_r4\r\nrs_v_sync on\r\n");
            string custom=File.ReadAllText(SettingsFile(root));
            Check(StandardSetup.InitializeSettings(root,token,progress,fetch,launch) && fetched==1 && launched==0 &&
                File.ReadAllText(SettingsFile(root))==custom,"valid custom user.ltx reused without fetch, rewrite or game launch");

            WriteSettings(root,"not-a-valid-command");
            Reject(()=>StandardSetup.InitializeSettings(root,token,progress,fetch,launch),"invalid existing settings require explicit intervention");
            Check(File.ReadAllText(SettingsFile(root))=="not-a-valid-command" && fetched==1 && launched==0,"invalid existing user.ltx is never reset automatically");

            string cached=SettingsRoot(parent,"standard-settings-cached");
            string cacheDir=Directory.CreateDirectory(LiveSupport.CacheDir(cached)).FullName;
            File.WriteAllBytes(Path.Combine(cacheDir,Catalog.Hashes[Catalog.Defaults]),defaults);
            Check(StandardSetup.InitializeSettings(cached,token,progress,ct=>StandardSetup.LoadPinnedDefaults(cached,ct),launch) &&
                File.ReadAllBytes(SettingsFile(cached)).SequenceEqual(defaults) && launched==0,"real pinned-default loader reuses verified cache entirely offline");

            string race=SettingsRoot(parent,"standard-settings-race");
            Check(StandardSetup.InitializeSettings(race,token,progress,ct=>{WriteSettings(race,custom);return defaults;},launch) &&
                File.ReadAllText(SettingsFile(race))==custom && launched==0,"settings created during retrieval are preserved");

            string offline=SettingsRoot(parent,"standard-settings-offline");
            Check(StandardSetup.InitializeSettings(offline,token,progress,ct=>{throw new HttpRequestException("offline");},
                ()=>{launched++;Check(!File.Exists(SettingsFile(offline)),"unavailable defaults never produce unverified settings");WriteSettings(offline,custom);return true;}) &&
                launched==1,"network failure uses game-generated settings");

            string tampered=SettingsRoot(parent,"standard-settings-tampered");
            Check(StandardSetup.InitializeSettings(tampered,token,progress,ct=>Encoding.UTF8.GetBytes(custom),
                ()=>{launched++;Check(!File.Exists(SettingsFile(tampered)),"hash mismatch never publishes settings");WriteSettings(tampered,config);return true;}) &&
                launched==2,"untrusted defaults fall back to game");

            byte[] malformed=Encoding.UTF8.GetBytes("broken config without renderer");
            Catalog.Hashes[Catalog.Defaults]=Guard.Hash(new MemoryStream(malformed),token);
            string invalid=SettingsRoot(parent,"standard-settings-malformed");
            Check(!StandardSetup.InitializeSettings(invalid,token,progress,ct=>malformed,()=>{launched++;return true;}) &&
                launched==3 && !File.Exists(SettingsFile(invalid)),"syntactically unsuitable defaults rejected and fallback must actually generate settings");
            Catalog.Hashes[Catalog.Defaults]=Guard.Hash(new MemoryStream(defaults),token);

            string canceled=SettingsRoot(parent,"standard-settings-canceled");
            using(var stop=new CancellationTokenSource())
            {
                try
                {
                    StandardSetup.InitializeSettings(canceled,stop.Token,progress,ct=>{stop.Cancel();throw new OperationCanceledException(ct);},launch);
                    throw new Exception("cancellation ignored");
                }
                catch(OperationCanceledException) {}
            }
            Check(launched==3 && !File.Exists(SettingsFile(canceled)),"Stop during default retrieval never launches Anomaly");

            string timeout=SettingsRoot(parent,"standard-settings-timeout");
            Check(StandardSetup.InitializeSettings(timeout,token,progress,ct=>{throw new OperationCanceledException();},
                ()=>{WriteSettings(timeout,config);return true;}),"internal download timeout permits fallback rather than treating it as Stop");
        }
        finally {Catalog.Hashes[Catalog.Defaults]=savedHash;}

        Func<double,TimeSpan> sec=TimeSpan.FromSeconds;
        Check(!StandardSetup.ShouldCloseInitializedGame(null,sec(5),true),"fallback cannot close a nonresponsive game");
        Check(!StandardSetup.ShouldCloseInitializedGame(sec(10),sec(2),true),"fallback waits for stable settings");
        Check(!StandardSetup.ShouldCloseInitializedGame(sec(4),sec(3),true),"fallback gives game window time to initialize");
        Check(StandardSetup.ShouldCloseInitializedGame(sec(10),sec(3),true),"fallback closes after responsive window and stable valid settings");
        Check(!StandardSetup.ShouldCloseInitializedGame(sec(59),sec(20),false) &&
            !StandardSetup.ShouldCloseInitializedGame(sec(60),null,false),"fallback waits for shutdown-only settings and avoids closing while file is unreadable");
        Check(StandardSetup.ShouldCloseInitializedGame(sec(60),sec(3),false),"fallback supports engines that write settings at graceful shutdown");
    }

    public static void Run(string parent)
    {
        TestSettings(parent);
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
