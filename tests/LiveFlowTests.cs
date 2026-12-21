using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

// Exercise the same RunAsync entry point as the wizard. Never contact a real host.
sealed class LiveFlowTests : HttpMessageHandler
{
    readonly Dictionary<string,byte[]> bodies = new Dictionary<string,byte[]>();
    int coreRequests;
    int modDbRequests;
    bool simulateCooldown;
    const string addon = "https://github.com/sample/test/releases/download/v1/a.zip";
    const string sound="105- Re-sound for BAS snipers and pistols - Rex1534";
    const string texture = "76- Boomsticks and Sharpsticks - Mich/gamedata/textures/wpn/wpn_addon_crosshair_docter_dynamic.dds";
    const string camp = "203- YACS Better Campfire Saves (forces campfire saves but they are better) - Ishmaeel/gamedata/scripts/ish_campfire_saving.script";

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req,CancellationToken token)
    {
        string url = req.RequestUri.AbsoluteUri;
        byte[] data;
        if(url.Contains("/archive/")) Interlocked.Increment(ref coreRequests);
        if(req.RequestUri.Host=="www.moddb.com")
        {
            int request=Interlocked.Increment(ref modDbRequests);
            if(simulateCooldown)
            {
                if(request==1)
                {
                    var limited=new HttpResponseMessage((HttpStatusCode)429);
                    limited.Headers.RetryAfter=new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(1));
                    return Task.FromResult(limited);
                }
                var challenge=new HttpResponseMessage(HttpStatusCode.Forbidden);
                challenge.Headers.TryAddWithoutValidation("cf-mitigated","challenge");
                return Task.FromResult(challenge);
            }
        }
        if(!bodies.TryGetValue(url,out data))
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=new ByteArrayContent(data)});
    }

    static byte[] Zip(params string[] names)
    {
        using(var output=new MemoryStream())
        {
            using(var zip=new ZipArchive(output,ZipArchiveMode.Create,true))
                foreach(var name in names)
                    using(var writer=new StreamWriter(zip.CreateEntry(name).Open()))
                        writer.Write(name.EndsWith(".dds",StringComparison.Ordinal) ? new string('\0',2*1024*1024) : name.Contains("modpack_addons/") && name.EndsWith("shared.txt") ? "overlay" : "contents");
            return output.ToArray();
        }
    }

    static void Check(bool ok,string message)
    {
        if(!ok) throw new Exception(message);
        Console.WriteLine("PASS "+message);
    }

    void Bind(string name,string data)
    {
        var bytes=Encoding.UTF8.GetBytes(data);
        bodies.Add(Catalog.Raw+name,bytes);
        Catalog.Hashes[name]=Guard.Hash(new MemoryStream(bytes),CancellationToken.None);
    }

    public static void Run(string tool)
    {
        var original=new Dictionary<string,string>(Catalog.Hashes);
        var root=Directory.CreateDirectory(Path.Combine(Path.GetTempPath(),"gs"+Guid.NewGuid().ToString("N").Substring(0,6))).FullName;
        try
        {
            var handler=new LiveFlowTests();
            handler.Test(root,tool);
            var second=new LiveFlowTests {simulateCooldown=true};
            second.Test(Directory.CreateDirectory(Path.Combine(root,"retry")).FullName,tool);
        }
        finally
        {
            foreach(var pair in original) Catalog.Hashes[pair.Key]=pair.Value;
            Directory.Delete(root,true);
        }
    }

    void Test(string root,string tool)
    {
        Check(LiveSupport.ChooseRoot(root)==Path.Combine(root,"STALKER"),"single parent for a new installation");
        var toolDir=Directory.CreateDirectory(Path.Combine(root,"portable-check")).FullName;
        Check(Guard.Digest(LiveSupport.Tool(toolDir),CancellationToken.None)==Guard.Digest(tool,CancellationToken.None),"bundled extractor matches CI copy");
        string cache=Path.Combine(root,".gamma-cache");
        string dl=Directory.CreateDirectory(Path.Combine(cache,"downloads")).FullName;
        string broken=Path.Combine(dl,"Stalker_GAMMA-"+Catalog.Revision.Substring(0,8)+".zip");
        File.WriteAllBytes(broken,new byte[]{80,75,3,4,0,0,0,0,0});
        Check(!LiveSupport.HasPayload(broken),"truncated central directory rejected before reuse");
        Directory.CreateDirectory(Path.Combine(root,"GAMMA","mods"));
        string bin=Directory.CreateDirectory(Path.Combine(root,"Anomaly","bin")).FullName;
        File.WriteAllText(Path.Combine(bin,"AnomalyDX11.exe"),"test");
        File.WriteAllText(Path.Combine(root,"GAMMA","ModOrganizer.exe"),"test");
        string settings=Path.Combine(Directory.CreateDirectory(Path.Combine(root,"Anomaly","appdata")).FullName,"user.ltx");
        File.WriteAllText(settings,"my settings");
        Check(LiveSupport.ChooseRoot(root,true)==root && LiveSupport.InProgress(root),"resume original layout without nesting");
        string maker="Audio\n"+addon+"\t0\t- Dev\tTest\n"+String.Concat(Enumerable.Range(1,4).Select(n=>"https://www.moddb.com/addons/start/"+n+"\t0\t- Dev\tBlocked "+n+"\n"))+
            String.Concat(Enumerable.Repeat("Group\n",98))+
            addon+"\t0\t- Rex1534\tRe-sound for BAS snipers and pistols\n"+
            String.Concat(Enumerable.Repeat("Group\n",206))+
            Catalog.GammaLargeFilesPlaceholderUrl+"\t0\t- Team\tGunslinger Guns for Anomaly\n";
        const string bodyRow="https://www.moddb.com/addons/start/233156\tswm_visible_body\t- Wang_Laoshi & SWM Team\t1st Person Visible Body Ported from SWM";
        if(simulateCooldown)
            maker=maker.Replace(String.Concat(Enumerable.Repeat("Group\n",206)),
                String.Concat(Enumerable.Repeat("Group\n",130))+bodyRow+"\n"+String.Concat(Enumerable.Repeat("Group\n",75)));
        Bind(Catalog.Maker,maker);
        Bind(Catalog.Order,"+2- Test - Dev\n"+String.Concat(Enumerable.Range(1,4).Select(n=>"+"+(n+2)+"- Blocked "+n+" - Dev\n"))+
            "+"+sound+"\n+312- Gunslinger Guns for Anomaly - Team\n");
        Bind(Catalog.Defaults,"default_controls\n");
        bodies[ApiCatalog.Endpoint]=Encoding.UTF8.GetBytes("<html>unexpected</html>");
        if(simulateCooldown)
        {
            var source=Directory.CreateDirectory(Path.Combine(root,"official","GAMMA","downloads")).FullName;
            var saved=Path.Combine(source,"renamed.zip");
            File.WriteAllBytes(saved,Zip("gamedata/local.txt"));
            string row="https://www.moddb.com/addons/start/1\t0\t- Dev\tBlocked 1";
            var nested=Directory.CreateDirectory(Path.Combine(root,"STALKER","GAMMA","downloads")).FullName;
            var bodyFile=Path.Combine(nested,"swm_visible_body.12.zip");
            File.WriteAllBytes(bodyFile,Zip("swm_visible_body/gamedata/body.txt"));
            bodies[ApiCatalog.Endpoint]=Encoding.UTF8.GetBytes(row+"\t\tlocal.zip "+Guard.Md5Digest(saved,CancellationToken.None)+
                "\n"+bodyRow+"\t\tswm_visible_body.12.zip "+Guard.Md5Digest(bodyFile,CancellationToken.None));
            File.WriteAllText(Path.Combine(cache,"import-folder.txt"),Path.Combine(root,"official"));
        }
        foreach(var repo in new[]{SpecialRepos.StalkerGamma,SpecialRepos.GammaSetup,SpecialRepos.GammaLargeFilesV2,SpecialRepos.TeivazGunslinger})
        {
            string top=repo.ArchivePrefix+"-"+repo.CommitSha+"/";
            if(repo==SpecialRepos.StalkerGamma)
            {
                string entry=top+"G.A.M.M.A/modpack_addons/"+camp;
                Check(Path.Combine(dl,entry).Length>=248,"original step 3 path exceeded the limit");
                bodies[repo.ArchiveUrl]=Zip(entry,top+"G.A.M.M.A/modpack_addons/"+sound+"/gamedata/shared.txt",top+"G.A.M.M.A/modpack_patches/appdata/user.ltx");
            }
            else if(repo==SpecialRepos.GammaSetup)
                bodies[repo.ArchiveUrl]=Zip(top+"modpack_addons/Fix/test.txt",top+"modpack_patches/appdata/user.ltx",top+"modpack_addons/"+texture);
            else if(repo==SpecialRepos.GammaLargeFilesV2)
                bodies[repo.ArchiveUrl]=Zip(top+"Large/test.txt");
            else bodies[repo.ArchiveUrl]=Zip(top+"P90/gamedata/weapons.txt");
        }
        using(var client=new HttpClient(this))
        {
            var live=new LiveInstaller(tool,client);
            var events=new System.Collections.Concurrent.ConcurrentBag<LiveProgressEvent>();
            Func<LiveInstallOutcome> run=()=>live.RunAsync(root,cache,null,CacheMode.Standard,CancellationToken.None,e=>events.Add(e)).GetAwaiter().GetResult();
            string seeded=Directory.CreateDirectory(Guard.Child(root,"GAMMA/mods/"+sound)).FullName;
            File.WriteAllText(Path.Combine(seeded,"meta.ini"),"legacy");
            File.WriteAllText(Path.Combine(seeded,"custom.txt"),"keep");
            var candidate=Directory.CreateDirectory(Path.Combine(root,"candidate")).FullName;
            File.WriteAllText(Path.Combine(candidate,"meta.ini"),"new");
            File.WriteAllText(Path.Combine(candidate,"payload.txt"),"new");
            var blockedPath=Path.Combine(root,"file-not-directory");
            File.WriteAllText(blockedPath,"test");
            try
            {
                BaseReceipt.Publish(Path.Combine(blockedPath,"receipt.json"),candidate,seeded,"recipe",new string('a',64),CancellationToken.None);
                throw new Exception("Receipt write unexpectedly succeeded");
            }
            catch(IOException) { }
            Check(File.ReadAllText(Path.Combine(seeded,"meta.ini"))=="legacy" &&
                !File.Exists(Path.Combine(seeded,"payload.txt")),"failed receipt write restores the original folder");
            var paused=run();
            if(simulateCooldown)
            {
                Check(File.Exists(Guard.Child(root,"GAMMA/mods/3- Blocked 1 - Dev/gamedata/local.txt")),
                    "reuse official archive by checksum before network acquisition");
                Check(File.Exists(Guard.Child(root,"GAMMA/mods/236- 1st Person Visible Body Ported from SWM - Wang_Laoshi & SWM Team/gamedata/body.txt")) &&
                    File.Exists(Guard.Child(root,"STALKER/GAMMA/downloads/swm_visible_body.12.zip")),
                    "legacy root reuses #236 in nested official downloads and preserves source");
                Check(paused.ManualDownloads.First().BlockedRequest &&
                    paused.ManualDownloads.Count(m=>m.BlockedRequest)==1,"blocked request appears before alphabetically sorted deferred rows");
                Check(events.Any(e=>e.Title=="ModDB cooldown") && modDbRequests==2,
                    "429 automatically resumes once and stops on browser verification");
                Check(paused.BrowserVerification && !paused.Succeeded && paused.ManualCount==5 &&
                    paused.ManualDownloads.Count(m=>m.Deferred)==3,"deferred queue keeps challenge separate from individual failures");
                return;
            }
            Check(!File.Exists(Guard.Child(root,"GAMMA/mods/"+camp)),"pending bases defer final overlays");
            Check(paused.ManualDownloads.Any(m=>m.Name.StartsWith("Re-sound")),"#105 overlay-only tree still requires its archive");
            Check(paused.ManualCount==6 && !paused.Succeeded && !LiveSupport.Complete(root),"blocked downloads never signal success");
            Check(modDbRequests==3 && paused.ManualDownloads.Count(m=>m.Deferred)==1,
                "provider pauses after three HTTP failures and defers remaining requests");
            Check(paused.ManualDownloads.Count(m=>m.Reason.Contains("HTTP 403"))==6,
                "actual HTTP status preserved instead of empty response");
            Check(events.Any(e=>e.Title.StartsWith("Checked") && e.Detail.StartsWith("Pending:") && e.Percent<100),"progress distinguishes failed work");
            var breaker=new ModDbCircuit(); breaker.Failure("HTTP 429",true);
            Check(breaker.Paused,"rate limit pauses provider immediately");
            var same=new List<Mod>{new Mod{Number=1,Source="https://www.moddb.com/addons/start/1",Archive="a.zip"},new Mod{Number=2,Source="https://www.moddb.com/addons/start/1",Archive="a.zip"},new Mod{Number=3,Source="https://www.moddb.com/addons/start/2",Archive="a.zip"}};
            var names=LiveSupport.SafeArchiveNames(same,m=>m.Archive);
            Check(names[1]==names[2] && names[1]!=names[3],"same filename across distinct sources isolated while shared identity deduplicates");
            string selected=Path.Combine(root,"download (1).zip");
            File.WriteAllBytes(selected,Zip("gamedata/test.txt","gamedata/shared.txt"));
            foreach(var pending in paused.ManualDownloads) live.SelectedFiles[pending.FileName]=selected;
            events=new System.Collections.Concurrent.ConcurrentBag<LiveProgressEvent>();
            using(var cancel=new CancellationTokenSource())
            {
                try
                {
                    live.RunAsync(root,cache,null,CacheMode.Standard,cancel.Token,e=>{
                        if(e.Title=="Applying "+SpecialRepos.GammaSetup.Repo) cancel.Cancel();
                    }).GetAwaiter().GetResult();
                    throw new Exception("Unexpected success on cancellation");
                }
                catch(OperationCanceledException) { }
            }
            Check(!LiveSupport.Complete(root),"interrupted overlays cannot mark setup complete");
            string shared=Guard.Child(seeded,"gamedata/shared.txt");
            Check(File.ReadAllText(shared)=="overlay","definition wins a base collision");
            var damaged=Guard.Child(root,"GAMMA/mods/2- Test - Dev/gamedata/test.txt");
            File.WriteAllText(damaged,"tampered");
            // Simulate a restart where the manually selected source for intact
            // bases is gone. Only the two damaged recipes need it again.
            foreach(var item in paused.ManualDownloads.Where(m=>m.Name.StartsWith("Blocked")))
                live.SelectedFiles.Remove(item.FileName);
            var done=run();
            Check(done.SkippedMods==4 && done.InstalledMods==2,"only changed bases rebuilt on resume");
            Check(File.ReadAllText(damaged)=="contents","same-length changed file repaired");
            Check(File.ReadAllText(shared)=="overlay" && File.Exists(Guard.Child(seeded,"gamedata/test.txt")) &&
                File.ReadAllText(Path.Combine(seeded,"custom.txt"))=="keep","#105 preserves base, overlay and unrelated user content");
            Check(File.Exists(Guard.Child(root,"GAMMA/mods/"+camp)),"long GitHub path installed without wrapper");
            Check(new FileInfo(Guard.Child(root,"GAMMA/mods/"+texture)).Length==2*1024*1024,"step 3 high-ratio texture installed");
            Check(modDbRequests==3,"manual archives still work after provider pause");
            Check(done.Succeeded && LiveSupport.Complete(root) && coreRequests==4,"manual retry reused all four repository archives");
            Check(File.Exists(selected) && LiveSupport.VerifyLayout(root).StartsWith("DX11"),"manual archive kept and layout verified");
            Check(File.ReadAllText(settings)=="my settings","existing user.ltx survives both passes");
            Check(File.Exists(Guard.Child(root,"GAMMA/mods/312- Gunslinger Guns for Anomaly - Team/gamedata/weapons.txt")),"Gunslinger merged into profile");
        }
    }
}

