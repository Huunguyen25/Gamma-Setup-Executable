using System;
using System.IO;
using System.Linq;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

enum RecoveryTier
{
    OfficialSource,
    VerifiedMirror,
    LocalCache,
    ManualFallback
}

sealed class RecoveryFailure
{
    public string Id { get; set; }
    public string Label { get; set; }
    public string OriginalUrl { get; set; }
    public string ExpectedSha256 { get; set; }
    public string Reason { get; set; }
    public List<RecoveryTier> AttemptedTiers { get; set; } = new List<RecoveryTier>();
    public string ManualInstructions { get; set; }
}

sealed class TrustedSourceSpec
{
    public string Id { get; set; }
    public string Kind { get; set; } // "Anomaly", "MO2", "Repo", "Mod"
    public string Label { get; set; }
    public string Url { get; set; }
    public List<string> VerifiedMirrorUrls { get; set; } = new List<string>();
    public string LocalPath { get; set; }
    public string ExpectedSha256 { get; set; }
    public string ExpectedMd5 { get; set; }
    public long SizeLimit { get; set; }
    public long ExpandedLimit { get; set; }
    public string TopLevelPrefix { get; set; }
}

sealed class ResolvedPipelineRequest
{
    public string InstallRoot { get; set; }
    public string CacheDir { get; set; }
    public string Revision { get; set; }
    public string MakerHash { get; set; }
    public string ProfileHash { get; set; }
    public string DefaultHash { get; set; }
    public CacheMode CacheMode { get; set; } = CacheMode.Standard;
    public int MaxConcurrentDownloads { get; set; } = 3;
    public TrustedSourceSpec Anomaly { get; set; }
    public TrustedSourceSpec Organizer { get; set; }
    public TrustedSourceSpec Gamma { get; set; }
    public List<RepoOverlay> AdditionalRepoSpecs { get; set; } = new List<RepoOverlay>();
    public Dictionary<string, TrustedSourceSpec> ModSources { get; set; } = new Dictionary<string, TrustedSourceSpec>();
    public string ExistingUserLtxPath { get; set; }
}

sealed class PipelineOutcome
{
    public Receipt Receipt;
    public InstallJournal Journal;
    public UserLtxMergeResult UserLtxResult;
    public int CacheHits;
    public int DownloadedCount;
    public int DedupedSkipped;
    public List<RecoveryFailure> Failures = new List<RecoveryFailure>();
    public bool Succeeded { get { return Failures.Count == 0 && Receipt != null; } }
}

// Trusted orchestration layer connecting Cache -> 4-tier Recovery -> Journal -> UserLtx -> InstallJob.Fresh.
// Never constructs or executes an unverified/unsigned downloaded plan.
static class PlanBuilder
{
    static void ValidateSpec(TrustedSourceSpec spec)
    {
        Guard.Require(spec != null, "Missing source specification.");
        Guard.Require(!String.IsNullOrEmpty(spec.ExpectedSha256) && spec.ExpectedSha256.Length == 64,
            "Unverified archive (missing pinned SHA-256) for " + (spec.Label ?? spec.Id));
        Guard.Require(spec.ExpandedLimit > 0 && spec.SizeLimit > 0,
            "Invalid size limits for " + (spec.Label ?? spec.Id));
    }

    static void WaitIfPaused(ManualResetEventSlim pauseGate, CancellationToken token)
    {
        if (pauseGate != null && !pauseGate.IsSet)
            pauseGate.Wait(token);
    }

    // Executes the 4-tier recovery ladder for a single archive:
    // 1. Official source -> 2. Verified mirror -> 3. Local cache / user-supplied path -> 4. ManualFallback report.
    static async Task<DownloadResult> FetchWithRecoveryAsync(
        TrustedSourceSpec spec,
        Cache cache,
        CancellationToken token,
        ManualResetEventSlim pauseGate,
        Action<DownloadProgress> progress,
        List<RecoveryTier> attempted)
    {
        WaitIfPaused(pauseGate, token);
        Exception lastError = null;

        // Tier 0 (fast-path): already verified in local cache.
        string cachedPath = Path.Combine(cache.Root, spec.ExpectedSha256);
        if (File.Exists(cachedPath))
        {
            attempted.Add(RecoveryTier.LocalCache);
            return await cache.FetchVerified(spec.ExpectedSha256, null, null, spec.SizeLimit, spec.Label, token, progress).ConfigureAwait(false);
        }

        // Tier 1: Official source URL.
        if (!String.IsNullOrEmpty(spec.Url))
        {
            attempted.Add(RecoveryTier.OfficialSource);
            try
            {
                return await cache.FetchVerified(spec.ExpectedSha256, null, spec.Url, spec.SizeLimit, spec.Label, token, progress).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { lastError = ex; }
        }

        // Tier 2: Verified alternative mirror URLs (same pinned SHA-256 required!).
        if (spec.VerifiedMirrorUrls != null)
        {
            foreach (string mirrorUrl in spec.VerifiedMirrorUrls)
            {
                WaitIfPaused(pauseGate, token);
                if (String.IsNullOrEmpty(mirrorUrl)) continue;
                if (!attempted.Contains(RecoveryTier.VerifiedMirror)) attempted.Add(RecoveryTier.VerifiedMirror);
                try
                {
                    return await cache.FetchVerified(spec.ExpectedSha256, null, mirrorUrl, spec.SizeLimit, spec.Label, token, progress).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { lastError = ex; }
            }
        }

        // Tier 3: Explicit local/user-supplied archive fallback.
        if (!String.IsNullOrEmpty(spec.LocalPath) && File.Exists(spec.LocalPath))
        {
            attempted.Add(RecoveryTier.LocalCache);
            return await cache.FetchVerified(spec.ExpectedSha256, spec.LocalPath, null, spec.SizeLimit, spec.Label, token, progress).ConfigureAwait(false);
        }

        // Tier 4: Surface actionable manual fallback.
        attempted.Add(RecoveryTier.ManualFallback);
        throw lastError ?? new FileNotFoundException("Archive unavailable for " + (spec.Label ?? spec.Id) + ". Supply it manually.");
    }

    public static async Task<PipelineOutcome> AcquireAndInstallAsync(
        ResolvedPipelineRequest request,
        Cache cache,
        SevenZip extractor,
        CancellationToken token,
        Action<string> status,
        Action<DownloadProgress> downloadProgress = null,
        ManualResetEventSlim pauseGate = null)
    {
        Guard.Require(request != null && cache != null && extractor != null, "Invalid pipeline request.");
        Guard.Require(!String.IsNullOrEmpty(request.InstallRoot), "Missing install root.");
        ValidateSpec(request.Anomaly);
        ValidateSpec(request.Organizer);
        ValidateSpec(request.Gamma);
        foreach (var pair in request.ModSources) ValidateSpec(pair.Value);

        // Store active journal in cache.Root (never pre-create InstallRoot before atomic staging promotion).
        string journalPath = Path.Combine(cache.Root, "install-journal.json");
        Directory.CreateDirectory(Path.GetDirectoryName(journalPath));
        InstallJournal journal;
        if (File.Exists(journalPath))
        {
            journal = InstallJournal.Load(journalPath);
            Guard.Require(String.Equals(journal.Revision, request.Revision, StringComparison.OrdinalIgnoreCase),
                "Existing journal belongs to a different revision. Clear or finish it before starting a new version.");
            journal.ReconcileWithDisk(token);
        }
        else
        {
            journal = new InstallJournal
            {
                InstallRoot = Path.GetFullPath(request.InstallRoot),
                CacheRoot = cache.Root,
                Revision = request.Revision
            };
        }

        var orderedSpecs = new List<TrustedSourceSpec> { request.Gamma, request.Anomaly, request.Organizer };
        orderedSpecs.AddRange(request.ModSources.Values);
        object journalLock = new object();
        lock (journalLock)
        {
            foreach (var spec in orderedSpecs)
            {
                if (!journal.Items.Any(i => i.Id == spec.Id))
                {
                    journal.Items.Add(new JobItemRecord
                    {
                        Id = spec.Id,
                        Kind = spec.Kind,
                        Label = spec.Label,
                        SourceUrl = spec.Url,
                        ExpectedSha256 = spec.ExpectedSha256,
                        State = JobItemState.Pending
                    });
                }
            }
            journal.Save(journalPath);
        }

        var outcome = new PipelineOutcome { Journal = journal };
        var resolvedBySha = new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var uniqueSpecs = new List<TrustedSourceSpec>();
        var seenShas = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var spec in orderedSpecs)
        {
            if (seenShas.Add(spec.ExpectedSha256)) uniqueSpecs.Add(spec);
            else outcome.DedupedSkipped++;
        }

        // Bounded concurrent downloads across unique archives.
        int maxParallel = Math.Max(1, request.MaxConcurrentDownloads);
        using (var gate = new SemaphoreSlim(maxParallel, maxParallel))
        {
            var failures = new ConcurrentBag<RecoveryFailure>();
            int cacheHits = 0;
            int downloaded = 0;

            var tasks = uniqueSpecs.Select(async spec =>
            {
                await gate.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    token.ThrowIfCancellationRequested();
                    WaitIfPaused(pauseGate, token);
                    if (status != null) status("Acquiring " + spec.Label);
                    lock (journalLock) { journal.SetState(spec.Id, JobItemState.Downloading); journal.Save(journalPath); }

                    var attempted = new List<RecoveryTier>();
                    try
                    {
                        var dl = await FetchWithRecoveryAsync(spec, cache, token, pauseGate, downloadProgress, attempted).ConfigureAwait(false);
                        if (dl.CacheHit) Interlocked.Increment(ref cacheHits);
                        else Interlocked.Increment(ref downloaded);

                        resolvedBySha[spec.ExpectedSha256] = dl.Path;
                        lock (journalLock)
                        {
                            foreach (var dup in orderedSpecs.Where(s => String.Equals(s.ExpectedSha256, spec.ExpectedSha256, StringComparison.OrdinalIgnoreCase)))
                                journal.SetState(dup.Id, JobItemState.DownloadedVerified, null, dl.Path);
                            journal.Save(journalPath);
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        lock (journalLock) { journal.SetState(spec.Id, JobItemState.Cancelled, "Cancelled by user."); journal.Save(journalPath); }
                        throw;
                    }
                    catch (Exception ex)
                    {
                        lock (journalLock) { journal.SetState(spec.Id, JobItemState.Failed, ex.Message); journal.Save(journalPath); }
                        failures.Add(new RecoveryFailure
                        {
                            Id = spec.Id,
                            Label = spec.Label,
                            OriginalUrl = spec.Url,
                            ExpectedSha256 = spec.ExpectedSha256,
                            Reason = ex.Message,
                            AttemptedTiers = attempted,
                            ManualInstructions = "Download " + (spec.Label ?? spec.Id) + (String.IsNullOrEmpty(spec.Url) ? "" : " from " + spec.Url) + " and import it into the cache."
                        });
                    }
                }
                finally
                {
                    gate.Release();
                }
            }).ToArray();

            await Task.WhenAll(tasks).ConfigureAwait(false);
            outcome.CacheHits = cacheHits;
            outcome.DownloadedCount = downloaded;
            outcome.Failures.AddRange(failures);
        }

        // Do NOT claim install complete or promote staging if any required archive failed!
        if (outcome.Failures.Count > 0)
            return outcome;

        // Assemble verified Plan strictly in code using resolved cache paths.
        var plan = new Plan
        {
            Revision = request.Revision,
            MakerHash = request.MakerHash,
            ProfileHash = request.ProfileHash,
            DefaultHash = request.DefaultHash,
            Anomaly = ToArtifact(request.Anomaly, resolvedBySha[request.Anomaly.ExpectedSha256]),
            Organizer = ToArtifact(request.Organizer, resolvedBySha[request.Organizer.ExpectedSha256]),
            Gamma = ToArtifact(request.Gamma, resolvedBySha[request.Gamma.ExpectedSha256]),
            AdditionalRepos = request.AdditionalRepoSpecs ?? new List<RepoOverlay>()
        };
        foreach (var kv in request.ModSources)
            plan.Mods[kv.Key] = ToArtifact(kv.Value, resolvedBySha[kv.Value.ExpectedSha256]);

        var job = new InstallJob(extractor, token, msg => { if (status != null) status(msg); });
        outcome.Receipt = job.Fresh(request.InstallRoot, plan, journalPath);
        if (File.Exists(journalPath))
            outcome.Journal = InstallJournal.Load(journalPath);

        // Integrate UserLtx.MergeWithOfficialDefaults when migrating an existing user.ltx into the new installation.
        if (!String.IsNullOrEmpty(request.ExistingUserLtxPath) && File.Exists(request.ExistingUserLtxPath))
        {
            string freshUserLtx = Path.Combine(request.InstallRoot, "Anomaly", "appdata", "user.ltx");
            string officialDefault = File.ReadAllText(freshUserLtx);
            string backupDir = Path.Combine(cache.Root, "backups");
            outcome.UserLtxResult = UserLtx.MergeWithOfficialDefaults(request.ExistingUserLtxPath, officialDefault, backupDir, false);
            Guard.AtomicWriteAllText(freshUserLtx, outcome.UserLtxResult.MergedContent);
        }

        // In Minimal mode, prune only unpinned non-user installer archives after successful apply.
        if (request.CacheMode == CacheMode.Minimal)
        {
            var pinned = Cache.CollectProtectedHashes(request.InstallRoot, cache.Root);
            foreach (var sha in resolvedBySha.Keys.ToArray())
                cache.RemoveIfMinimal(sha, request.CacheMode, pinned);
        }

        return outcome;
    }

    static Artifact ToArtifact(TrustedSourceSpec spec, string resolvedPath)
    {
        return new Artifact
        {
            Source = spec.Url ?? spec.Label,
            Hash = spec.ExpectedSha256,
            ExpandedLimit = spec.ExpandedLimit,
            TopLevelPrefix = spec.TopLevelPrefix,
            LocalPath = resolvedPath
        };
    }
}
