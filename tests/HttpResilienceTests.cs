using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using System.Collections.Generic;
using System.Web.Script.Serialization;

sealed class RangeMockHandler : HttpMessageHandler
{
    public Func<HttpRequestMessage, HttpResponseMessage> Responder;
    public List<HttpRequestMessage> Requests = new List<HttpRequestMessage>();
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Requests.Add(request);
        return Task.FromResult(Responder(request));
    }
}

static class HttpResilienceTests
{
    static readonly CancellationToken none = CancellationToken.None;

    static void Assert(bool ok, string label)
    {
        if (!ok) throw new Exception("HttpResilienceTests FAILED: " + label);
        Console.WriteLine("PASS " + label);
    }

    static string Sha(byte[] bytes)
    {
        return Guard.Hash(new MemoryStream(bytes), none);
    }

    static DownloadOptions TestOptions()
    {
        return new DownloadOptions
        {
            EnforceCatalogAllowlist = false,
            EnableRangeResume = true,
            BackoffBaseMs = 10,
            MaxRetries = 2
        };
    }

    public static void Run(string root)
    {
        string dir = Directory.CreateDirectory(Path.Combine(root, "http_resilience")).FullName;
        byte[] payload = Encoding.UTF8.GetBytes(new string('A', 2000) + new string('B', 2000));
        string payloadSha = Sha(payload);
        string url = "https://github.com/Grokitach/test/releases/download/v1/file.bin";

        // 1. Valid HTTP 206 Range resume from existing .part + .part.meta.
        {
            string cdir = Path.Combine(dir, "resume_ok");
            Directory.CreateDirectory(cdir);
            string part = Path.Combine(cdir, payloadSha + ".part");
            File.WriteAllBytes(part, payload.Take(1500).ToArray());
            File.WriteAllText(part + ".meta", new JavaScriptSerializer().Serialize(new PartialMeta
            {
                Url = url,
                ETag = "\"v1-strong\"",
                TotalLength = payload.Length,
                ExpectedSha256 = payloadSha
            }));

            var handler = new RangeMockHandler();
            handler.Responder = req =>
            {
                Assert(req.Headers.Range != null && req.Headers.Range.Ranges.First().From == 1500, "Range header starts at 1500");
                var resp = new HttpResponseMessage(HttpStatusCode.PartialContent);
                resp.Headers.ETag = new EntityTagHeaderValue("\"v1-strong\"");
                resp.Content = new ByteArrayContent(payload.Skip(1500).ToArray());
                resp.Content.Headers.ContentRange = new ContentRangeHeaderValue(1500, payload.Length - 1, payload.Length);
                return resp;
            };
            using (var client = new HttpClient(handler))
            {
                var cache = new Cache(cdir, client, TestOptions());
                var res = cache.FetchVerified(payloadSha, null, url, 100000, "file.bin", none, null).GetAwaiter().GetResult();
                Assert(res.Resumed && File.ReadAllBytes(res.Path).SequenceEqual(payload), "valid 206 Range resume");
            }
        }

        // 2. Changed ETag on 206 restarts cleanly from byte 0.
        {
            string cdir = Path.Combine(dir, "resume_changed_etag");
            Directory.CreateDirectory(cdir);
            string part = Path.Combine(cdir, payloadSha + ".part");
            File.WriteAllBytes(part, Encoding.UTF8.GetBytes(new string('X', 500)));
            File.WriteAllText(part + ".meta", new JavaScriptSerializer().Serialize(new PartialMeta
            {
                Url = url,
                ETag = "\"old-etag\"",
                TotalLength = payload.Length,
                ExpectedSha256 = payloadSha
            }));
            int n = 0;
            var handler = new RangeMockHandler();
            handler.Responder = req =>
            {
                n++;
                if (n == 1)
                {
                    var resp = new HttpResponseMessage(HttpStatusCode.PartialContent);
                    resp.Headers.ETag = new EntityTagHeaderValue("\"new-etag\"");
                    resp.Content = new ByteArrayContent(payload.Skip(500).ToArray());
                    resp.Content.Headers.ContentRange = new ContentRangeHeaderValue(500, payload.Length - 1, payload.Length);
                    return resp;
                }
                var full = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) };
                full.Headers.ETag = new EntityTagHeaderValue("\"new-etag\"");
                return full;
            };
            using (var client = new HttpClient(handler))
            {
                var cache = new Cache(cdir, client, TestOptions());
                var res = cache.FetchVerified(payloadSha, null, url, 100000, "file.bin", none, null).GetAwaiter().GetResult();
                Assert(!res.Resumed && n == 2 && File.ReadAllBytes(res.Path).SequenceEqual(payload), "changed ETag restarts cleanly");
            }
        }

        // 3. HTTP 416 restarts cleanly from byte 0.
        {
            string cdir = Path.Combine(dir, "resume_416");
            Directory.CreateDirectory(cdir);
            string part = Path.Combine(cdir, payloadSha + ".part");
            File.WriteAllBytes(part, payload.Take(1000).ToArray());
            File.WriteAllText(part + ".meta", new JavaScriptSerializer().Serialize(new PartialMeta
            {
                Url = url,
                ETag = "\"v1\"",
                TotalLength = payload.Length,
                ExpectedSha256 = payloadSha
            }));
            int n = 0;
            var handler = new RangeMockHandler();
            handler.Responder = req =>
            {
                n++;
                if (n == 1) return new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) };
            };
            using (var client = new HttpClient(handler))
            {
                var cache = new Cache(cdir, client, TestOptions());
                var res = cache.FetchVerified(payloadSha, null, url, 100000, "file.bin", none, null).GetAwaiter().GetResult();
                Assert(!res.Resumed && n == 2 && res.Size == payload.Length, "HTTP 416 restarts cleanly");
            }
        }

        // 4. Redirect to authorized HTTPS host succeeds; unauthorized host and HTTP downgrade are refused.
        {
            string cdir = Path.Combine(dir, "redirects");
            var handler = new RangeMockHandler();
            int n = 0;
            handler.Responder = req =>
            {
                n++;
                if (n == 1)
                {
                    var r = new HttpResponseMessage(HttpStatusCode.Found);
                    r.Headers.Location = new Uri("https://objects.githubusercontent.com/blob/ok");
                    return r;
                }
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) };
            };
            using (var client = new HttpClient(handler))
            {
                var cache = new Cache(cdir, client, TestOptions());
                var res = cache.FetchVerified(payloadSha, null, url, 100000, "ok", none, null).GetAwaiter().GetResult();
                Assert(res.Size == payload.Length && n == 2, "authorized HTTPS redirect followed");
            }

            foreach (var badTarget in new[] { "https://evil.example.org/file", "http://objects.githubusercontent.com/downgrade" })
            {
                var badHandler = new RangeMockHandler();
                badHandler.Responder = req =>
                {
                    var r = new HttpResponseMessage(HttpStatusCode.Found);
                    r.Headers.Location = new Uri(badTarget);
                    return r;
                };
                using (var client = new HttpClient(badHandler))
                {
                    var cache = new Cache(Path.Combine(dir, "bad_redir_" + Guid.NewGuid().ToString("N")), client, TestOptions());
                    bool rejected = false;
                    try { cache.FetchVerified(payloadSha, null, url, 100000, "bad", none, null).GetAwaiter().GetResult(); }
                    catch (InvalidDataException) { rejected = true; }
                    Assert(rejected, "blocked redirect to " + badTarget);
                }
            }
        }

        // 5. Unknown Content-Length reports null ETA (never fake ETA).
        {
            string cdir = Path.Combine(dir, "no_eta");
            var handler = new RangeMockHandler();
            handler.Responder = req =>
            {
                var resp = new HttpResponseMessage(HttpStatusCode.OK);
                resp.Content = new StreamContent(new MemoryStream(payload));
                resp.Content.Headers.ContentLength = null;
                return resp;
            };
            bool sawNullEta = false;
            using (var client = new HttpClient(handler))
            {
                var cache = new Cache(cdir, client, TestOptions());
                cache.FetchVerified(payloadSha, null, url, 100000, "stream", none, p => { if (!p.Eta.HasValue) sawNullEta = true; }).GetAwaiter().GetResult();
            }
            Assert(sawNullEta, "unknown length never reports fake ETA");
        }
    }
}
