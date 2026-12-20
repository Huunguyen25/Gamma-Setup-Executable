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

    async Task<HttpResponseMessage> Fetch(string url,CancellationToken token)
    {
        for(int attempt=0;;attempt++)
        {
            var delay=TimeSpan.FromMilliseconds(500*(1<<attempt)+new Random().Next(250));
            try
            {
                var response=await client.GetAsync(url,HttpCompletionOption.ResponseHeadersRead,token).ConfigureAwait(false);
                int code=(int)response.StatusCode;
                if(attempt>=2 || !(code==408 || code==429 || code==500 || code==502 || code==503 || code==504))
                    return response;
                using(response)
                {
                    var after=response.Headers.RetryAfter;
                    if(after!=null)
                    {
                        delay=after.Delta ?? (after.Date.Value-DateTimeOffset.UtcNow);
                        if(delay<TimeSpan.Zero) delay=TimeSpan.Zero;
                        if(delay.TotalSeconds>30) throw new IOException("Server requested a longer wait. Retry later: "+url);
                    }
                }
            }
            catch(HttpRequestException) when(attempt<2) { }
            await Task.Delay(delay,token).ConfigureAwait(false);
        }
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
        if(local==null && (client==null || url==null)) throw new FileNotFoundException("Offline cache missing "+(url??sha)+". Place the matching file in the selected folder.");
        if(local==null) Guard.Require(Catalog.Hashes.Any(x=>Catalog.Raw+x.Key==url && x.Value==sha),"Unapproved source "+url);
        string temp=path+"."+Guid.NewGuid().ToString("N")+".part";
        try
        {
            using(var timeout=CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(45));
                using(var response=local!=null ? null : await Fetch(url,timeout.Token).ConfigureAwait(false))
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
