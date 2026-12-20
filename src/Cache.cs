using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Text.RegularExpressions;

sealed class Cache
{
    readonly string root;
    readonly HttpClient client;
    public Cache(string directory,HttpClient http)
    {
        root=directory;
        client=http;
        Directory.CreateDirectory(root);
        Guard.Plain(root);
    }

    public async Task<string> Get(string sha,string local,string url,long limit,CancellationToken token)
    {
        Guard.Require(Regex.IsMatch(sha,@"\A[a-f0-9]{64}\z"),"Missing trusted SHA-256.");
        var path=Path.Combine(root,sha);
        token.ThrowIfCancellationRequested();
        if(File.Exists(path))
        {
            Guard.Require(new FileInfo(path).Length<=limit && Guard.Digest(path,token)==sha,"Corrupt cache entry: "+sha);
            return path;
        }
        if(local!=null) Guard.Plain(local);
        if(local==null && (client==null || url==null)) throw new FileNotFoundException("Offline cache missing "+sha);
        if(local==null) Guard.Require(Catalog.Hashes.Any(x=>Catalog.Raw+x.Key==url && x.Value==sha),"Unapproved source "+url);
        string temp=path+"."+Guid.NewGuid().ToString("N")+".part";
        try
        {
            using(var timeout=CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(45));
                using(var response=local!=null ? null : await client.GetAsync(url,HttpCompletionOption.ResponseHeadersRead,timeout.Token).ConfigureAwait(false))
                {
                    if(response!=null) Guard.Require(response.StatusCode==HttpStatusCode.OK,"Source returned "+response.StatusCode+" for "+url);
                    using(var input=local!=null ? File.OpenRead(local) : await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                    using(var output=File.Open(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None))
                    {
                        byte[] buffer=new byte[131072];
                        int n;
                        while((n=await input.ReadAsync(buffer,0,buffer.Length,timeout.Token).ConfigureAwait(false))!=0)
                        {
                            timeout.CancelAfter(TimeSpan.FromSeconds(45));
                            Guard.Require(n<=limit,"Source exceeds size limit.");
                            limit-=n;
                            await output.WriteAsync(buffer,0,n,token).ConfigureAwait(false);
                        }
                    }
                }
            }
            Guard.Require(Guard.Digest(temp,token)==sha,"SHA-256 mismatch for "+(local??url));
            token.ThrowIfCancellationRequested();
            File.Move(temp,path);
            return path;
        }
        finally { if(File.Exists(temp)) File.Delete(temp); }
    }
}
