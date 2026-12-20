using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Net.Http;
using System.Web.Script.Serialization;

static class Review
{
    public static async Task<string> Run(string folder,string local,bool offline,CancellationToken token,Action<string> report)
    {
        string cacheDirectory=Path.Combine(folder,".gamma-cache");
        using(var client=offline?null:new HttpClient(new HttpClientHandler {AllowAutoRedirect=false}))
        {
            var cache=new Cache(cacheDirectory,client);
            using(var gate=new FileStream(Path.Combine(cacheDirectory,"review.lock"),FileMode.CreateNew,FileAccess.Write,FileShare.None,1,FileOptions.DeleteOnClose))
            {
                if(local!=null)
                {
                    report("Checking SHA-256 of Anomaly 1.5.3…");
                    Guard.Require(Guard.Digest(local,token)==Catalog.BaseHash,"Anomaly SHA-256 mismatch. Original file preserved.");
                }
                foreach(var entry in Catalog.Hashes)
                {
                    report("Checking "+entry.Key);
                    var manual=Path.Combine(folder,Path.GetFileName(entry.Key));
                    await cache.Get(entry.Value,File.Exists(manual)?manual:null,Catalog.Raw+entry.Key,2000000,token);
                }
                var records=Catalog.Parse(File.ReadAllText(Path.Combine(cacheDirectory,Catalog.Hashes[Catalog.Maker])));
                var names=Catalog.Profile(File.ReadAllText(Path.Combine(cacheDirectory,Catalog.Hashes[Catalog.Order])));
                var conflicts=records.Where(m=>!names.Contains(m.Folder)).Select(m=>m.Folder).ToArray();
                int missing=records.Count(m=>m.Md5==null);
                var result=new {Schema=1,Ready=false,Repository=Catalog.Raw,Revision=Catalog.Revision,
                    Files=Catalog.Hashes,AnomalySha256=Catalog.BaseHash,AnomalyChecked=local!=null,
                    Mods=records,Profile=names,Unmatched=conflicts,WithoutPublishedDigest=missing};
                var target=Path.Combine(cacheDirectory,"review-"+Guid.NewGuid().ToString("N")+".json");
                token.ThrowIfCancellationRequested();
                File.WriteAllText(target+".part",new JavaScriptSerializer().Serialize(result));
                File.Move(target+".part",target);
                return records.Count+" mods   /   "+names.Length+" profile entries   /   "+conflicts.Length+" unmatched names\r\n"+
                    missing+" records lack a digest. The MO2 and supporting repositories still need validation.\r\n"+
                    (local==null?"Anomaly archive not selected.":"Anomaly SHA-256 verified.")+"\r\nReport saved in .gamma-cache. No game files installed.";
            }
        }
    }
}
