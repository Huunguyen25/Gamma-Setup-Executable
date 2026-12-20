using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

enum SourceResolutionStatus
{
    Resolved,
    ManualFallbackRequired,
    RateLimited,
    Unavailable,
    Unsupported
}

sealed class SourceResolution
{
    public SourceResolutionStatus Status;
    public string OriginalUrl;
    public string DirectDownloadUrl;
    public string ExpectedFileName;
    public string Reason;
    public TimeSpan? RetryAfter { get; set; }
    public string ManualInstructions;
}

static class ModDbResolver
{
    static readonly Regex ChallengePattern = new Regex(
        @"cf-browser-verification|challenges\.cloudflare\.com|captcha|g-recaptcha|h-captcha|turnstile|Just a moment\.\.\.",
        RegexOptions.IgnoreCase);

    static readonly Regex MirrorLinkPattern = new Regex(
        @"href\s*=\s*[""'](https://(?:www\.)?moddb\.com/downloads/mirror/[^""']+|/downloads/mirror/[^""']+)[""']",
        RegexOptions.IgnoreCase);

    static readonly Regex ScriptLinkPattern = new Regex(
        @"window\.location\.href\s*=\s*[""'](https://(?:www\.)?moddb\.com/downloads/mirror/[^""']+|/downloads/mirror/[^""']+)[""']",
        RegexOptions.IgnoreCase);

    public static bool IsChallenge(string html) { return !String.IsNullOrEmpty(html) && ChallengePattern.IsMatch(html); }

    // Accept only actual provider-advertised links for the same download ID.
    public static List<string> AdvertisedMirrors(string html,string original)
    {
        var result=new List<string>();
        Uri seed;
        if(!Uri.TryCreate(original,UriKind.Absolute,out seed)) return result;
        var identity=seed.AbsolutePath.Split('/');
        foreach(var match in ScriptLinkPattern.Matches(html??"").Cast<Match>().Concat(MirrorLinkPattern.Matches(html??"").Cast<Match>()))
        {
            Uri candidate;
            if(!Uri.TryCreate(new Uri("https://www.moddb.com"),System.Net.WebUtility.HtmlDecode(match.Groups[1].Value),out candidate)) continue;
            var parts=candidate.AbsolutePath.Split('/');
            if(candidate.Scheme!="https" || !candidate.IsDefaultPort || candidate.UserInfo.Length!=0 ||
                !(candidate.Host=="www.moddb.com" || candidate.Host=="moddb.com") ||
                identity.Length<5 || parts.Length<5 || parts[3]!=identity[3] ||
                !candidate.AbsolutePath.StartsWith("/downloads/mirror/",StringComparison.OrdinalIgnoreCase)) continue;
            if(!result.Contains(candidate.AbsoluteUri)) result.Add(candidate.AbsoluteUri);
        }
        if(!result.Contains(original)) result.Insert(0,original);
        return result;
    }

    // Inspects ModDB HTML safely without attempting to bypass challenges or bot protection.
    public static SourceResolution ParseDownloadPage(string pageUrl, string html, string expectedArchiveName)
    {
        Guard.Require(!String.IsNullOrEmpty(pageUrl), "Missing ModDB page URL.");
        if (String.IsNullOrWhiteSpace(html))
        {
            return new SourceResolution
            {
                Status = SourceResolutionStatus.Unavailable,
                OriginalUrl = pageUrl,
                ExpectedFileName = expectedArchiveName,
                Reason = "Empty response from ModDB.",
                ManualInstructions = "Open " + pageUrl + " in your browser and select the downloaded file manually."
            };
        }

        if (IsChallenge(html))
        {
            return new SourceResolution
            {
                Status = SourceResolutionStatus.ManualFallbackRequired,
                OriginalUrl = pageUrl,
                ExpectedFileName = expectedArchiveName,
                Reason = "ModDB returned an anti-bot or browser verification challenge. The installer will not attempt to bypass it.",
                ManualInstructions = "Download " + (expectedArchiveName ?? "the archive") + " manually in your browser from " + pageUrl + " and import it."
            };
        }

        var match = ScriptLinkPattern.Match(html);
        if(!match.Success) match = MirrorLinkPattern.Match(html);
        if (!match.Success)
        {
            return new SourceResolution
            {
                Status = SourceResolutionStatus.ManualFallbackRequired,
                OriginalUrl = pageUrl,
                ExpectedFileName = expectedArchiveName,
                Reason = "Could not locate a direct ModDB mirror link in the page markup.",
                ManualInstructions = "Open " + pageUrl + " in your browser, download the archive, and import it into GAMMA Setup."
            };
        }

        string raw = System.Net.WebUtility.HtmlDecode(match.Groups[1].Value);
        Uri resolved = raw.StartsWith("/")
            ? new Uri(new Uri("https://www.moddb.com"), raw)
            : new Uri(raw);

        if (resolved.Scheme != "https" || (!resolved.Host.Equals("www.moddb.com", StringComparison.OrdinalIgnoreCase) && !resolved.Host.Equals("moddb.com", StringComparison.OrdinalIgnoreCase)))
        {
            return new SourceResolution
            {
                Status = SourceResolutionStatus.Unsupported,
                OriginalUrl = pageUrl,
                ExpectedFileName = expectedArchiveName,
                Reason = "Resolved ModDB link pointed to an unexpected host: " + resolved.Host
            };
        }

        return new SourceResolution
        {
            Status = SourceResolutionStatus.Resolved,
            OriginalUrl = pageUrl,
            DirectDownloadUrl = resolved.AbsoluteUri,
            ExpectedFileName = expectedArchiveName,
            Reason = "Direct ModDB mirror link resolved."
        };
    }
}

sealed class GitHubAsset
{
    public string Name;
    public string DownloadUrl;
    public long Size;
    public string Digest; // e.g. "sha256:..." when published by GitHub
}

static class GitHubResolver
{
    public static string PinnedCommitArchiveUrl(string owner, string repo, string commitSha)
    {
        Guard.Require(Regex.IsMatch(owner ?? "", @"\A[A-Za-z0-9_.-]+\z"), "Invalid GitHub owner.");
        Guard.Require(Regex.IsMatch(repo ?? "", @"\A[A-Za-z0-9_.-]+\z"), "Invalid GitHub repository.");
        Guard.Require(Regex.IsMatch(commitSha ?? "", @"\A[a-f0-9]{40}\z"), "GitHub archive URL requires a 40-character pinned commit SHA.");
        return "https://github.com/" + owner + "/" + repo + "/archive/" + commitSha + ".zip";
    }

    public static List<GitHubAsset> ParseReleaseAssets(string releaseJson)
    {
        Guard.Require(!String.IsNullOrWhiteSpace(releaseJson), "Empty GitHub release response.");
        var dict = new JavaScriptSerializer { MaxJsonLength = 8000000 }.DeserializeObject(releaseJson) as Dictionary<string, object>;
        Guard.Require(dict != null, "Invalid GitHub release JSON.");
        object rawAssets;
        Guard.Require(dict.TryGetValue("assets", out rawAssets) && rawAssets is object[], "Missing assets array in GitHub release JSON.");

        var list = new List<GitHubAsset>();
        foreach (var item in (object[])rawAssets)
        {
            var a = item as Dictionary<string, object>;
            if (a == null) continue;
            object nameObj, urlObj, sizeObj, digestObj;
            string name = a.TryGetValue("name", out nameObj) && nameObj != null ? nameObj.ToString() : null;
            string url = a.TryGetValue("browser_download_url", out urlObj) && urlObj != null ? urlObj.ToString() : null;
            long size = 0;
            if (a.TryGetValue("size", out sizeObj) && sizeObj != null) long.TryParse(sizeObj.ToString(), out size);
            string digest = a.TryGetValue("digest", out digestObj) && digestObj != null ? digestObj.ToString() : null;

            if (String.IsNullOrEmpty(name) || String.IsNullOrEmpty(url)) continue;
            Uri uri;
            Guard.Require(Uri.TryCreate(url, UriKind.Absolute, out uri) && uri.Scheme == "https" && uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase),
                "Unexpected GitHub asset URL: " + url);
            list.Add(new GitHubAsset { Name = name, DownloadUrl = uri.AbsoluteUri, Size = size, Digest = digest });
        }
        return list;
    }

    public static TimeSpan? ParseRateLimitWait(HttpResponseMessage response)
    {
        if (response == null) return null;
        if (response.Headers.RetryAfter != null)
        {
            if (response.Headers.RetryAfter.Delta.HasValue) return response.Headers.RetryAfter.Delta.Value;
            if (response.Headers.RetryAfter.Date.HasValue)
            {
                var diff = response.Headers.RetryAfter.Date.Value - DateTimeOffset.UtcNow;
                return diff < TimeSpan.Zero ? TimeSpan.Zero : diff;
            }
        }
        IEnumerable<string> remainingVals, resetVals;
        if (response.Headers.TryGetValues("X-RateLimit-Remaining", out remainingVals) &&
            remainingVals.FirstOrDefault() == "0" &&
            response.Headers.TryGetValues("X-RateLimit-Reset", out resetVals))
        {
            long epoch;
            if (long.TryParse(resetVals.FirstOrDefault(), out epoch))
            {
                var resetTime = DateTimeOffset.FromUnixTimeSeconds(epoch);
                var wait = resetTime - DateTimeOffset.UtcNow;
                return wait < TimeSpan.Zero ? TimeSpan.Zero : wait;
            }
        }
        return null;
    }
}

sealed class ManifestReadinessReport
{
    public bool CanRunLiveInstall;
    public string Revision = Catalog.Revision;
    public List<string> Blockers = new List<string>();
    public List<string> Warnings = new List<string>();
}

static class ManifestResolver
{
    public static ManifestReadinessReport EvaluateLiveReadiness(List<Mod> mods, string[] profileNames, bool apiSchemaValidated, bool mo2DigestPinned, bool hasFullSevenZip = false)
    {
        var report = new ManifestReadinessReport();
        if (!apiSchemaValidated)
            report.Blockers.Add("Live GAMMA API response (stalker-gamma.com/api/client/v1/mods/list) has not been validated yet.");
        if (!mo2DigestPinned)
            report.Blockers.Add("Mod Organizer 2 v2.5.2 archive (" + Catalog.Mo2AssetName + ", " + Catalog.Mo2AssetSizeBytes + " B) SHA-256 is not yet pinned from an authorized download.");
        foreach (var repo in SpecialRepos.All.Where(r => !r.Validated))
            report.Blockers.Add("Special repository mapping for " + repo.Id + " (" + repo.Owner + "/" + repo.Repo + " @ " + repo.CommitSha.Substring(0, 8) + ") is unvalidated.");

        if (mods != null)
        {
            int missingDigest = mods.Count(m => m.DigestProvenance == DigestKind.None);
            if (missingDigest > 0)
                report.Blockers.Add(missingDigest + " mod records lack a published checksum.");
            int rarCount = mods.Count(m => !String.IsNullOrEmpty(m.Archive) && m.Archive.EndsWith(".rar", StringComparison.OrdinalIgnoreCase));
            if (rarCount > 0 && !hasFullSevenZip)
                report.Blockers.Add(rarCount + " mod archives are .rar; bundled 7zr.exe supports .7z only (full 7z.exe or manual extraction required).");
            if (profileNames != null)
            {
                var match = Catalog.MatchProfile(mods, profileNames);
                if (match.UnmatchedMakerFolders.Count > 0)
                    report.Blockers.Add(match.UnmatchedMakerFolders.Count + " maker folder names have no MO2 profile match.");
                if (match.CaseOnlyMismatches.Count > 0)
                    report.Warnings.Add(match.CaseOnlyMismatches.Count + " maker folder name(s) differ from modlist.txt only by letter casing.");
            }
        }
        report.CanRunLiveInstall = report.Blockers.Count == 0;
        return report;
    }
}
