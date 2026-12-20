using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

enum DownloadFailureKind { Transient, Forbidden, Missing, RateLimited, Challenge, InvalidArchive, ExpiredLink, Unavailable, Deferred }

sealed class SourceHttpException : IOException
{
    public readonly int StatusCode;
    public readonly DownloadFailureKind Kind;
    public readonly TimeSpan? RetryAfter;
    public SourceHttpException(int code, string label, DownloadFailureKind kind, TimeSpan? retryAfter = null)
        : base("HTTP " + code + " for " + label + " (" + kind + ")")
    {
        StatusCode=code; Kind=kind; RetryAfter=retryAfter;
    }
    public SourceHttpException(int code,string label) : this(code,label,Classify(code)) {}
    public static DownloadFailureKind Classify(int code)
    {
        if(code==429) return DownloadFailureKind.RateLimited;
        if(code==401 || code==403) return DownloadFailureKind.Forbidden;
        if(code==404 || code==410) return DownloadFailureKind.Missing;
        if(code==408 || code>=500 && code<=504) return DownloadFailureKind.Transient;
        return DownloadFailureKind.Unavailable;
    }
    public static bool IsChallenge(HttpResponseMessage response)
    {
        IEnumerable<string> values;
        return response.Headers.TryGetValues("cf-mitigated",out values) &&
            values.Any(v=>v.Trim().Equals("challenge",StringComparison.OrdinalIgnoreCase));
    }
    public static SourceHttpException FromResponse(HttpResponseMessage response,string label,string body=null)
    {
        int code=(int)response.StatusCode;
        var kind=IsChallenge(response) || ModDbResolver.IsChallenge(body) ? DownloadFailureKind.Challenge : Classify(code);
        if(kind==DownloadFailureKind.Forbidden && label.StartsWith("Archive transfer:",StringComparison.Ordinal) &&
            !String.IsNullOrEmpty(body) && (body.IndexOf("<Code>ExpiredToken</Code>",StringComparison.OrdinalIgnoreCase)>=0 ||
            body.IndexOf("<Code>RequestExpired</Code>",StringComparison.OrdinalIgnoreCase)>=0))
            kind=DownloadFailureKind.ExpiredLink;
        return new SourceHttpException(code,label,kind,GitHubResolver.ParseRateLimitWait(response));
    }
}

// Only follows mirrors advertised by the provider; never bypasses a challenge or rate limit.
sealed class ModDbDownloadService
{
    readonly Func<string,CancellationToken,Task<string>> fetch;
    readonly Func<string,CancellationToken,Task> download;
    readonly Func<CancellationToken,Task> pace;
    readonly Func<int,CancellationToken,Task> delay;
    readonly MirrorPreferences preferences;
    public ModDbDownloadService(Func<string,CancellationToken,Task<string>> fetch,
        Func<string,CancellationToken,Task> download, Func<CancellationToken,Task> pace,
        Func<int,CancellationToken,Task> delay=null,MirrorPreferences preferences=null)
    {
        this.fetch=fetch; this.download=download; this.pace=pace; this.preferences=preferences;
        this.delay=delay??((attempt,token)=>Task.Delay(2000*(1<<attempt)+new Random().Next(250),token));
    }

    public async Task RunAsync(string page,string archive,CancellationToken token)
    {
        var attempted=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Exception last=null;
        for(int attempt=0;attempt<3;attempt++)
        {
            token.ThrowIfCancellationRequested();
            if(attempt>0) await delay(attempt-1,token).ConfigureAwait(false);
            // A failed page request is distinct from a failed archive transfer.
            string html;
            try { await pace(token).ConfigureAwait(false); html=await fetch(page,token).ConfigureAwait(false); }
            catch(Exception ex) when (!token.IsCancellationRequested && IsTransient(ex))
            { last=ex; continue; }
            var resolution=ModDbResolver.ParseDownloadPage(page,html,archive);
            if(resolution.Status!=SourceResolutionStatus.Resolved)
                throw new SourceHttpException(200,"ModDB page: "+resolution.Reason,
                    ModDbResolver.IsChallenge(html)?DownloadFailureKind.Challenge:DownloadFailureKind.Unavailable);
            var mirrors=ModDbResolver.AdvertisedMirrors(html,resolution.DirectDownloadUrl);
            if(attempt>0)
            {
                // Refresh the provider's actual mirror list only after a normal transfer failure.
                try
                {
                    await pace(token).ConfigureAwait(false);
                    string all=await fetch(page.TrimEnd('/')+"/all",token).ConfigureAwait(false);
                    if(ModDbResolver.IsChallenge(all))
                        throw new SourceHttpException(200,"ModDB mirror list",DownloadFailureKind.Challenge);
                    mirrors.AddRange(ModDbResolver.AdvertisedMirrors(all,resolution.DirectDownloadUrl));
                }
                catch(SourceHttpException ex) when(!ex.RetryAfter.HasValue && (ex.Kind==DownloadFailureKind.Missing || ex.Kind==DownloadFailureKind.Transient))
                { /* The freshly resolved default can still be used. */ }
            }
            if(preferences!=null) mirrors=await preferences.RankAsync(mirrors,token).ConfigureAwait(false);
            var link=mirrors.FirstOrDefault(m=>!attempted.Contains(MirrorKey(m)))??resolution.DirectDownloadUrl;
            attempted.Add(MirrorKey(link));
            try
            {
                await pace(token).ConfigureAwait(false);
                await download(link,token).ConfigureAwait(false);
                return;
            }
            catch(Exception ex) when(!token.IsCancellationRequested && IsMirrorFailure(ex))
            { last=ex; }
        }
        throw last??new IOException("ModDB download failed.");
    }

    static string MirrorKey(string link)
    {
        var parts=new Uri(link).AbsolutePath.Split('/');
        return parts.Length>4?parts[4]:link;
    }
    public static bool IsTransient(Exception ex)
    {
        var http=ex as SourceHttpException;
        if(http!=null) return !http.RetryAfter.HasValue && http.Kind==DownloadFailureKind.Transient;
        return ex is HttpRequestException || ex is OperationCanceledException || ex is IOException && !(ex is InvalidDataException);
    }
    static bool IsMirrorFailure(Exception ex)
    {
        var http=ex as SourceHttpException;
        if(http!=null) return !http.RetryAfter.HasValue && (http.Kind==DownloadFailureKind.Transient || http.Kind==DownloadFailureKind.Missing ||
            http.Kind==DownloadFailureKind.InvalidArchive || http.Kind==DownloadFailureKind.ExpiredLink);
        return IsTransient(ex);
    }
}
