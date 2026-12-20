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
    const string addon = "https://github.com/sample/test/releases/download/v1/a.zip";
    const string texture = "76- Boomsticks and Sharpsticks - Mich/gamedata/textures/wpn/wpn_addon_crosshair_docter_dynamic.dds";
    const string camp = "203- YACS Better Campfire Saves (forces campfire saves but they are better) - Ishmaeel/gamedata/scripts/ish_campfire_saving.script";

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req,CancellationToken token)
    {
        string url = req.RequestUri.AbsoluteUri;
        byte[] data;
        if(url.Contains("/archive/")) Interlocked.Increment(ref coreRequests);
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
                        writer.Write(name.EndsWith(".dds",StringComparison.Ordinal) ? new string('\0',2*1024*1024) : "contents");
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
        Check(LiveSupport.ChooseRoot(root)==root && LiveSupport.InProgress(root),"resume original layout without nesting");
        string maker="Audio\n"+addon+"\t0\t- Dev\tTest\n"+String.Concat(Enumerable.Repeat("Group\n",309))+
            Catalog.GammaLargeFilesPlaceholderUrl+"\t0\t- Team\tGunslinger Guns for Anomaly\n";
        Bind(Catalog.Maker,maker);
        Bind(Catalog.Order,"+2- Test - Dev\n+312- Gunslinger Guns for Anomaly - Team\n");
        Bind(Catalog.Defaults,"default_controls\n");
        bodies[ApiCatalog.Endpoint]=Encoding.UTF8.GetBytes("<html>unexpected</html>");
        foreach(var repo in new[]{SpecialRepos.StalkerGamma,SpecialRepos.GammaSetup,SpecialRepos.GammaLargeFilesV2,SpecialRepos.TeivazGunslinger})
        {
            string top=repo.ArchivePrefix+"-"+repo.CommitSha+"/";
            if(repo==SpecialRepos.StalkerGamma)
            {
                string entry=top+"G.A.M.M.A/modpack_addons/"+camp;
                Check(Path.Combine(dl,entry).Length>=248,"original step 3 path exceeded the limit");
                bodies[repo.ArchiveUrl]=Zip(entry,top+"G.A.M.M.A/modpack_patches/appdata/user.ltx");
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
            Func<LiveInstallOutcome> run=()=>live.RunAsync(root,cache,null,CacheMode.Standard,CancellationToken.None,e=>{}).GetAwaiter().GetResult();
            var paused=run();
            Check(File.Exists(Guard.Child(root,"GAMMA/mods/"+camp)),"long GitHub path installed without wrapper");
            Check(new FileInfo(Guard.Child(root,"GAMMA/mods/"+texture)).Length==2*1024*1024,"step 3 high-ratio texture installed");
            Check(paused.ManualCount==1 && !paused.Succeeded && !LiveSupport.Complete(root),"blocked download never signals success");
            string selected=Path.Combine(root,"download (1).zip");
            File.WriteAllBytes(selected,Zip("gamedata/test.txt"));
            live.SelectedFiles[paused.ManualDownloads.Single().FileName]=selected;
            var done=run();
            Check(done.Succeeded && LiveSupport.Complete(root) && coreRequests==4,"manual retry reused all four repository archives");
            Check(File.Exists(selected) && LiveSupport.VerifyLayout(root).StartsWith("DX11"),"manual archive kept and layout verified");
            Check(File.ReadAllText(settings)=="my settings","existing user.ltx survives both passes");
            Check(File.Exists(Guard.Child(root,"GAMMA/mods/312- Gunslinger Guns for Anomaly - Team/gamedata/weapons.txt")),"Gunslinger merged into profile");
        }
    }
}
