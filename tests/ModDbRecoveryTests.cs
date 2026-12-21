using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

static class ModDbRecoveryTests
{
    static readonly CancellationToken None=CancellationToken.None;
    const string Page="https://www.moddb.com/addons/start/123";
    const string First="https://www.moddb.com/downloads/mirror/123/1/old";
    const string Second="https://www.moddb.com/downloads/mirror/123/2/new";
    static string Link(string url) { return "<a href=\""+url+"\">Download</a>"; }
    static Task NoWait(CancellationToken ct) { ct.ThrowIfCancellationRequested(); return Task.FromResult(0); }
    static void Check(bool ok,string name) { if(!ok) throw new Exception(name); Console.WriteLine("PASS "+name); }

    public static void Run(string root)
    {
        string html="<script>window.location.href = '"+First+"';</script>";
        Check(ModDbResolver.ParseDownloadPage(Page,html,"a.zip").DirectDownloadUrl==First,"ModDB script redirect recognized");
        var mirrors=ModDbResolver.AdvertisedMirrors(Link(Second)+Link("https://www.moddb.com/downloads/mirror/999/3/x"),First);
        Check(mirrors.Contains(Second) && mirrors.Count==2,"only advertised mirrors for the same addon");
        var used=new List<string>();
        int all=0;
        var svc=new ModDbDownloadService(
            (url,ct)=>{ if(url.EndsWith("/all")) { all++; return Task.FromResult(Link(Second)); } return Task.FromResult(html); },
            (url,ct)=>{ used.Add(url); if(url==First) throw new SourceHttpException(502,"mirror"); return Task.FromResult(0); },
            NoWait,(attempt,ct)=>NoWait(ct));
        svc.RunAsync(Page,"a.zip",None).GetAwaiter().GetResult();
        Check(all==1 && used.SequenceEqual(new[]{First,Second}),"mirror failure refreshes advertised mirrors and succeeds");

        int healthRequests=0;
        var ranked=new MirrorPreferences((url,ct)=>{
            healthRequests++;
            if(url==MirrorPreferences.AvailabilityUrl) return Task.FromResult("primary\t1\t80 %\nsecondary\t2\t5 %");
            throw new Exception("unexpected availability fallback");
        });
        var offered=new List<string>{First,Second};
        Check(ranked.RankAsync(offered,None).GetAwaiter().GetResult().SequenceEqual(new[]{Second,First}),
            "public load data ranks only advertised mirror URLs");
        Check(ranked.RankAsync(offered,None).GetAwaiter().GetResult().Count==2 && healthRequests==1,
            "mirror information fetched once per installation");
        var fallback=new MirrorPreferences((url,ct)=>Task.FromResult(url==MirrorPreferences.AvailabilityUrl?"invalid response":"2\n999\n1"));
        Check(fallback.RankAsync(offered,None).GetAwaiter().GetResult().SequenceEqual(new[]{Second,First}),
            "unknown availability format falls back to public mirror list; no new URL invented");
        var unavailable=new MirrorPreferences((url,ct)=>{throw new HttpRequestException("offline");});
        Check(unavailable.RankAsync(offered,None).GetAwaiter().GetResult().SequenceEqual(offered),
            "both advisory sources unavailable preserves provider order");
        used.Clear();
        svc=new ModDbDownloadService((url,ct)=>Task.FromResult(html+Link(Second)),
            (url,ct)=>{used.Add(url);return Task.FromResult(0);},NoWait,(attempt,ct)=>NoWait(ct),ranked);
        svc.RunAsync(Page,"a.zip",None).GetAwaiter().GetResult();
        Check(used.SequenceEqual(new[]{Second}),"actual download service chooses preferred advertised mirror");
        int requests=0;
        var restricted=new ModDbDownloadService((url,ct)=>{
            requests++; throw new SourceHttpException(403,"page",DownloadFailureKind.Challenge);
        },(url,ct)=>{throw new Exception("must not download");},NoWait,(attempt,ct)=>NoWait(ct));
        try { restricted.RunAsync(Page,"a.zip",None).GetAwaiter().GetResult(); throw new Exception("missing challenge error"); }
        catch(SourceHttpException ex) { Check(ex.Kind==DownloadFailureKind.Challenge && requests==1,"challenge stops immediately"); }
        using(var response=new HttpResponseMessage(HttpStatusCode.Forbidden))
        {
            response.Headers.TryAddWithoutValidation("cf-mitigated","challenge");
            Check(SourceHttpException.FromResponse(response,"page").Kind==DownloadFailureKind.Challenge,"Cloudflare response header classified before status");
        }
        using(var response=new HttpResponseMessage((HttpStatusCode)429))
        {
            response.Headers.RetryAfter=new RetryConditionHeaderValue(TimeSpan.FromMinutes(5));
            var ex=SourceHttpException.FromResponse(response,"page");
            string cooldown=Path.Combine(root,"test-cooldown.txt");
            var circuit=new ModDbCircuit(cooldown);
            circuit.Block(ex);
            Check(ex.RetryAfter==TimeSpan.FromMinutes(5) && new ModDbCircuit(cooldown).Paused,"429 cooldown survives resume");
        }
        var limit=new ModDbCircuit();
        limit.Block(new SourceHttpException(429,"page",DownloadFailureKind.RateLimited,TimeSpan.FromHours(1)));
        Check(!limit.WaitForRetryAsync(n=>{},None).GetAwaiter().GetResult() && limit.Paused,"long cooldown never retried early");
        limit.Block(new SourceHttpException(429,"page",DownloadFailureKind.RateLimited,TimeSpan.FromMinutes(1)));
        using(var stop=new CancellationTokenSource())
        {
            try { limit.WaitForRetryAsync(n=>stop.Cancel(),stop.Token).GetAwaiter().GetResult(); throw new Exception("Stop ignored"); }
            catch(OperationCanceledException) { Check(limit.Paused,"Stop cancels cooldown without resetting it"); }
        }
        string challengeCooldown=Path.Combine(root,"challenge-cooldown.txt");
        new ModDbCircuit(challengeCooldown).Block(new SourceHttpException(403,"page",DownloadFailureKind.Challenge));
        Check(new ModDbCircuit(challengeCooldown).Paused,"Cloudflare challenge cooldown survives resume");
        new ModDbCircuit(challengeCooldown).Block(new SourceHttpException(403,"page",DownloadFailureKind.Challenge,TimeSpan.FromSeconds(10)));
        var savedChallenge=new ModDbCircuit(challengeCooldown);
        Check(savedChallenge.Challenge && !savedChallenge.WaitForRetryAsync(n=>{},None).GetAwaiter().GetResult(),
            "saved browser challenge with Retry-After never auto-retries");
        File.WriteAllText(challengeCooldown,DateTime.UtcNow.AddMinutes(-1).ToString("o"));
        Check(!new ModDbCircuit(challengeCooldown).Paused,"expired challenge permits ordinary retry");
        string oldMark="https://github.com/andtheherois/Mark-Switch-10-GAMMA-ver./archive/refs/heads/main.zip";
        string record=oldMark+"\tMark-Switch-10-GAMMA-version-main/Mark Switch (Update 10) GAMMA Version\t- Dev\tMark Switch";
        var mark=LiveSupport.Resolve(record,null).Single();
        Check(mark.Source.Contains("Mark-Switch-10-GAMMA-version/archive/") && mark.Number==1 &&
            mark.Selections.Single().StartsWith("Mark-Switch-10-GAMMA-version-main/"),"renamed Mark Switch retains pinned selection");
        string maker=Page+"\t0\t- Dev\tTest";
        string mdl="0123456789abcdef0123456789abcdef";
        string api="New category\n"+maker+"\thttps://www.moddb.com/addons/test\tarchive.7z "+mdl;
        var enriched=LiveSupport.Resolve(maker,api).Single();
        Check(enriched.Number==1 && enriched.Archive=="archive.7z" && enriched.Md5==mdl,"catalog metadata matches despite shifted row");
        Check(LiveSupport.Resolve(maker,api+"\n"+maker+"\thttps://www.moddb.com/addons/test\tother.7z "+mdl).Single().Md5==null,
            "ambiguous archive identity is not imported");
        string imports=Directory.CreateDirectory(Path.Combine(root,"imports")).FullName;
        string imported=Path.Combine(imports,"archive (1).7z");
        File.WriteAllBytes(imported,new byte[]{0x37,0x7a,0xbc,0xaf,0x27,0x1c,0,0,1});
        string digest=Guard.Md5Digest(imported,None);
        Check(LiveSupport.FindImportedArchive(imports,"archive.7z",Page,digest,None)==imported,"browser duplicate name accepted with matching checksum");
        Check(LiveSupport.FindImportedArchive(imports,"archive.7z",Page,mdl,None)==null &&
            LiveSupport.FindImportedArchive(imports,"archive.7z",Page,null,None)==null,"bulk import rejects wrong or absent checksum");
        string existing=Directory.CreateDirectory(Path.Combine(root,"previous-gamma","GAMMA","downloads")).FullName;
        string renamed=Path.Combine(existing,"renamed-mod.7z");
        File.WriteAllBytes(renamed,new byte[]{0x37,0x7a,0xbc,0xaf,0x27,0x1c,0,0,2});
        string renamedDigest=Guard.Md5Digest(renamed,None);
        File.WriteAllText(Path.Combine(existing,"not-an-archive.zip"),"html");
        var index=new ArchiveImportIndex(ArchiveImportIndex.Folders(root,Path.Combine(root,"missing-cache"),Path.Combine(root,"previous-gamma")),None);
        Check(index.Find("original-name.7z",renamedDigest,None)==renamed && File.Exists(renamed),
            "existing official GAMMA download folder reused by checksum despite arbitrary rename");
        Check(index.Find("original-name.7z",null,None)==null && index.Find("original-name.7z",mdl,None)==null,
            "checksum index never accepts absent or wrong digest");
        using(var stop=new CancellationTokenSource())
        {
            stop.Cancel();
            try {index.Find("original-name.7z",renamedDigest,stop.Token);throw new Exception("import ignored cancellation");}
            catch(OperationCanceledException) {Console.WriteLine("PASS archive index respects Stop");}
        }
        var entries=SevenZip.Inspect(new[]{"Path = folder","Attributes = A","Folder = +","Encrypted = -","Size = 0","",
            "Path = dir2","Attributes = DA","Encrypted = -","Size = 0","",
            "Path = empty.txt","Attributes = A","Encrypted = -","Size = 0","",
            "Path = obsolete.txt","Attributes = A","Anti = +","Encrypted = -","Size = 0"},100);
        Check(entries["folder"]==-1 && entries["dir2"]==-1 && entries["empty.txt"]==0 && entries["obsolete.txt"]==-2,
            "directory markers and anti-items distinguished from zero-byte files");
        int calls=0;
        svc=new ModDbDownloadService((url,ct)=>Task.FromResult(html),(url,ct)=>{
            calls++; throw new SourceHttpException(503,"mirror",DownloadFailureKind.Transient,TimeSpan.FromMinutes(1));
        },NoWait,(attempt,ct)=>NoWait(ct));
        try { svc.RunAsync(Page,"a.zip",None).GetAwaiter().GetResult(); throw new Exception("missing cooldown error"); }
        catch(SourceHttpException ex) { Check(ex.RetryAfter.HasValue && calls==1,"Retry-After prevents premature mirror retries"); }
        string checkpoint=Path.Combine(root,"test-live-resume.json");
        var journal=new LiveResumeJournal(checkpoint,root,"rev");
        journal.Set("a","Downloading"); journal.Set("b","Installed");
        Check(!File.Exists(checkpoint),"resume states buffered, not written per event");
        journal.Flush();
        var loaded=new LiveResumeJournal(checkpoint,root,"rev");
        Check(loaded.Get("a")=="Downloading" && loaded.Get("b")=="Installed","batched checkpoint roundtrip");
        Check(new LiveResumeJournal(checkpoint,root,"other").Get("b")==null,"changed revision ignores checkpoint");

        TestTransfer(root);
        TestOfficialDownloads(root);
    }

    static void TestOfficialDownloads(string root)
    {
        var records=OfficialDownloads.Entries.ToArray();
        Check(records.Length==384 && records.Select(r=>r.Md5).Distinct().Count()==384,"384 distinct official ModDB archive identities");
        var body=new Mod { Source="https://www.moddb.com/addons/start/233156" };
        var theme=new Mod { Source=Catalog.GammaLargeFilesPlaceholderUrl };
        var live=new Mod { Source=body.Source,Archive="new.zip",Md5=new string('a',32) };
        var mods=new[]{body,theme,live};
        Check(OfficialDownloads.FillMissing(mods,"different")==0,"no fallback on another maker revision");
        Check(OfficialDownloads.FillMissing(mods,Catalog.Hashes[Catalog.Maker])==2 &&
            body.Archive=="swm_visible_body.12.zip" && theme.Archive=="Groks_main_menu_theme.zip" &&
            live.Archive=="new.zip" && live.Md5==new string('a',32),"offline identities cover theme and #236 without overriding live data");
        var gamma=Directory.CreateDirectory(Path.Combine(root,"compare","GAMMA")).FullName;
        var downloads=Directory.CreateDirectory(Path.Combine(gamma,"downloads")).FullName;
        var installer=Directory.CreateDirectory(Path.Combine(gamma,".Grok's Modpack Installer")).FullName;
        File.WriteAllText(Path.Combine(installer,"mods.txt"),body.Source+"\n"+First+"?token=private");
        File.WriteAllText(Path.Combine(downloads,body.Archive),"invalid");
        var report=OfficialDownloads.Compare(gamma,None,s=>{});
        Check(report.Contains("Start pages 1") && report.Contains("Mirror links 1") && !report.Contains("private") &&
            report.Contains("Unverified   "+body.Archive) && report.Contains("Missing   "+theme.Archive) &&
            Directory.GetFiles(downloads).Length==1,"read-only comparison distinguishes missing and invalid archives without leaking links");
    }

    sealed class Handler : HttpMessageHandler
    {
        public byte[] Data;
        public int Requests;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req,CancellationToken token)
        {
            Requests++;
            if(Requests==1)
            {
                var partial=new ByteArrayContent(Data.Take(8).ToArray());
                partial.Headers.ContentLength=Data.Length;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=partial});
            }
            Check(req.Headers.Range!=null && req.Headers.Range.Ranges.First().From==8,"different mirror requests remaining archive bytes");
            var rest=new ByteArrayContent(Data.Skip(8).ToArray());
            rest.Headers.ContentRange=new ContentRangeHeaderValue(8,Data.Length-1,Data.Length);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.PartialContent){Content=rest});
        }
    }

    static void TestTransfer(string root)
    {
        // Synthetic 7z signature; this tests transport/checksum, not extraction.
        byte[] data={0x37,0x7a,0xbc,0xaf,0x27,0x1c,0,0,1,2,3,4,5,6,7,8};
        string dest=Path.Combine(root,"test-partial.7z");
        string fixture=Path.Combine(root,"test-digest.7z");
        File.WriteAllBytes(fixture,data);
        string md5=Guard.Md5Digest(fixture,None);
        var handler=new Handler{Data=data};
        using(var client=new HttpClient(handler))
        {
            var installer=new LiveInstaller(Path.Combine(root,"7zr.exe"),client);
            // Exercise the actual live transfer path without contacting a real host.
            typeof(LiveInstaller).GetField("transfer",BindingFlags.Instance|BindingFlags.NonPublic)
                .SetValue(installer,new Cache(Path.Combine(root,"test-transfer-cache"),client,new DownloadOptions()));
            var method=typeof(LiveInstaller).GetMethod("DownloadToFileAsync",BindingFlags.Instance|BindingFlags.NonPublic);
            Func<string,Task> run=url=>(Task)method.Invoke(installer,new object[]{url,dest,"fixture",4,-1L,None,null,md5,true,null});
            bool failed=false;
            try {run(First).GetAwaiter().GetResult(); }
            catch(Exception ex) when(ex is IOException || ex is InvalidDataException) { failed=true; }
            Check(failed && !File.Exists(dest) && File.Exists(dest+".part"),"unfinished transfer retains only partial file");
            run(Second).GetAwaiter().GetResult();
            Check(File.ReadAllBytes(dest).SequenceEqual(data) && !File.Exists(dest+".part"),"checksum verified across mirror change");
        }
    }
}
