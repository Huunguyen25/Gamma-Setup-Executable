using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;

sealed class HttpFixtures : HttpMessageHandler
{
    int calls;
    int[] replies;
    const string content="Audio\nhttps://www.moddb.com/addons/start/123\t0\t- Dev\tFX\n";
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token)
    {
        var code=replies[calls++];
        var response=new HttpResponseMessage((HttpStatusCode)code){Content=new StringContent(content)};
        response.Headers.RetryAfter=new RetryConditionHeaderValue(TimeSpan.Zero);
        return Task.FromResult(response);
    }
    public static void Run(string root)
    {
        string sha=Catalog.Hashes[Catalog.Maker];
        var directory=Path.Combine(root,"http");
        var fake=new HttpFixtures();
        using(var client=new HttpClient(fake))
        {
            var cache=new Cache(directory,client);
            Func<string,string> fetch=url=>cache.Get(Catalog.Hashes[Catalog.Maker],null,url,1000,CancellationToken.None).GetAwaiter().GetResult();
            string urlOk=Catalog.Raw+Catalog.Maker;
            try
            {
                foreach(var code in new[]{200,206,302,403,416})
                {
                    fake.calls=0;
                    fake.replies=new[]{code};
                    try { fetch(urlOk); throw new Exception("Accepted invalid response "+code); }
                    catch(InvalidDataException) { }
                    if(fake.calls!=1 || Directory.EnumerateFiles(directory).Any()) throw new Exception("Bad response published.");
                    Console.WriteLine("PASS rejected "+code+" with no verified body");
                }
                try {fetch("https://example.org/");throw new Exception("Unapproved URL");}
                catch(InvalidDataException) {Console.WriteLine("PASS source allowlist");}
                // Confined to this test process. Restore the production pin even on failure.
                Catalog.Hashes[Catalog.Maker]=Guard.Hash(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(content)),CancellationToken.None);
                fake.calls=0;
                fake.replies=new[]{429,503,200};
                string path=fetch(urlOk);
                if(fake.calls!=3 || File.ReadAllText(path)!=content) throw new Exception("Retry failed");
                Console.WriteLine("PASS 429 and 503 retry then verified 200");
                File.AppendAllText(path,"changed");
                try {fetch(urlOk);throw new Exception("Stale cache");}
                catch(InvalidDataException) {Console.WriteLine("PASS cache tampering");}
            }
            finally {Catalog.Hashes[Catalog.Maker]=sha;}
        }
    }
}
