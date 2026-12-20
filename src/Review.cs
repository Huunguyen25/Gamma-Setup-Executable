using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Net.Http;
using System.Web.Script.Serialization;

static class Review
{
    public static async Task<string> Run(string folder, string local, bool offline, CancellationToken token, Action<string> report)
    {
        return await Run(folder, Path.Combine(folder, ".gamma-cache"), CacheMode.Standard, local, offline, token, report);
    }

    public static async Task<string> Run(
        string folder,
        string cacheDirectory,
        CacheMode cacheMode,
        string local,
        bool offline,
        CancellationToken token,
        Action<string> report)
    {
        Directory.CreateDirectory(cacheDirectory);
        using (var client = offline ? null : new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }))
        {
            var cache = new Cache(cacheDirectory, client);
            using (var gate = new FileStream(Path.Combine(cacheDirectory, "review.lock"), FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose))
            {
                if (local != null)
                {
                    report("Checking SHA-256 of Anomaly 1.5.3…");
                    Guard.Require(Guard.Digest(local, token) == Catalog.BaseHash, "Anomaly SHA-256 mismatch. Original file preserved.");
                }
                foreach (var entry in Catalog.Hashes)
                {
                    report("Checking " + entry.Key);
                    var manual = Path.Combine(folder, Path.GetFileName(entry.Key));
                    await cache.Get(entry.Value, File.Exists(manual) ? manual : null, Catalog.Raw + entry.Key, 2000000, token);
                }
                var records = Catalog.Parse(File.ReadAllText(Path.Combine(cacheDirectory, Catalog.Hashes[Catalog.Maker])));
                string digestSource = "pinned GitHub maker list";
                if (!offline && client != null)
                {
                    try
                    {
                        report("Checking live GAMMA API mod digests…");
                        var liveTsv = await client.GetStringAsync(ApiCatalog.Endpoint).ConfigureAwait(false);
                        var liveRecords = Catalog.Parse(liveTsv);
                        if (liveRecords.Count(m => m.Md5 != null) > records.Count(m => m.Md5 != null))
                        {
                            records = liveRecords;
                            digestSource = "live GAMMA API TSV";
                        }
                    }
                    catch { }
                }
                var names = Catalog.Profile(File.ReadAllText(Path.Combine(cacheDirectory, Catalog.Hashes[Catalog.Order])));
                var profileMatch = Catalog.MatchProfile(records, names);
                var deduped = Catalog.GroupByDownload(records);
                bool hasFull7z = new SevenZip(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "7zr.exe")).HasFullExtractor;
                var readiness = ManifestResolver.EvaluateLiveReadiness(records, names, ApiCatalog.LiveSchemaValidated, false, hasFull7z);
                var storage = StoragePreflight.Evaluate(
                    folder,
                    cacheDirectory,
                    cacheMode,
                    StoragePreflight.EstimatedAnomalyDownloadBytes,
                    StoragePreflight.EstimatedAnomalyExpandedBytes,
                    StoragePreflight.EstimatedGammaModsDownloadBytes,
                    StoragePreflight.EstimatedGammaModsExpandedBytes,
                    StoragePreflight.EstimatedPeakStagingBufferBytes);

                int missing = records.Count(m => m.Md5 == null);
                var result = new
                {
                    Schema = 2,
                    Ready = readiness.CanRunLiveInstall,
                    Repository = Catalog.Raw,
                    Revision = Catalog.Revision,
                    DefinitionVersion = Catalog.DefinitionVersion,
                    ApiFormat = ApiCatalog.ObservedLiveFormat,
                    ApiObservedSha256 = ApiCatalog.ObservedLiveSha256,
                    Files = Catalog.Hashes,
                    SpecialRepos = SpecialRepos.All.Select(r => new { r.Id, r.CommitSha, r.DestinationTarget, r.DirectoriesOnly, r.Validated, r.Notes }),
                    AnomalySha256 = Catalog.BaseHash,
                    AnomalyChecked = local != null,
                    HasFullSevenZip = hasFull7z,
                    Mods = records,
                    UniqueDownloads = deduped.Count,
                    Profile = names,
                    Unmatched = profileMatch.UnmatchedMakerFolders,
                    CaseOnlyMismatches = profileMatch.CaseOnlyMismatches,
                    UnmatchedProfileEntries = profileMatch.UnmatchedProfileEntries,
                    WithoutPublishedDigest = missing,
                    LiveBlockers = readiness.Blockers,
                    LiveWarnings = readiness.Warnings,
                    StoragePassed = storage.Passed,
                    StorageErrors = storage.Errors
                };
                var target = Path.Combine(cacheDirectory, "review-" + Guid.NewGuid().ToString("N") + ".json");
                token.ThrowIfCancellationRequested();
                File.WriteAllText(target + ".part", new JavaScriptSerializer { MaxJsonLength = 16000000 }.Serialize(result));
                File.Move(target + ".part", target);
                return records.Count + " mods (" + deduped.Count + " unique downloads)   /   " + names.Length + " profile entries   /   " +
                    profileMatch.UnmatchedMakerFolders.Count + " unmatched names (" + profileMatch.CaseOnlyMismatches.Count + " case-only)\r\n" +
                    missing + " records lack a digest (source: " + digestSource + "). " + readiness.Blockers.Count + " live install blockers remain.\r\n" +
                    "Full 7z.exe (RAR support): " + (hasFull7z ? "detected" : "missing") + "   •   Storage (" + cacheMode + "): " + (storage.Passed ? "OK" : String.Join("; ", storage.Errors.Take(1))) + "\r\n" +
                    (local == null ? "Anomaly archive not selected." : "Anomaly SHA-256 verified.") +
                    "\r\nReport saved in cache. No game files installed.";
            }
        }
    }
}
