using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

sealed class TrustedSourceSpec
{
    public string Id { get; set; }
    public string Kind { get; set; } // "Anomaly", "MO2", "Repo", "Mod"
    public string Label { get; set; }
    public string Url { get; set; }
    public string LocalPath { get; set; }
    public string ExpectedSha256 { get; set; }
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
}

// Trusted orchestration layer connecting Cache -> Journal -> UserLtx -> InstallJob.Fresh.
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

    public static async Task<PipelineOutcome> AcquireAndInstallAsync(
        ResolvedPipelineRequest request,
        Cache cache,
        SevenZip extractor,
        CancellationToken token,
        Action<string> status,
        Action<DownloadProgress> downloadProgress = null)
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

        // Collect all unique trusted download specs (preserving independent mod entries).
        var orderedSpecs = new List<TrustedSourceSpec> { request.Gamma, request.Anomaly, request.Organizer };
        orderedSpecs.AddRange(request.ModSources.Values);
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

        var outcome = new PipelineOutcome { Journal = journal };
        var resolvedBySha = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var spec in orderedSpecs)
        {
            token.ThrowIfCancellationRequested();
            string cachedPath;
            if (resolvedBySha.TryGetValue(spec.ExpectedSha256, out cachedPath))
            {
                journal.SetState(spec.Id, JobItemState.DownloadedVerified, null, cachedPath);
                journal.Save(journalPath);
                outcome.DedupedSkipped++;
                continue;
            }

            if (status != null) status("Acquiring " + spec.Label);
            journal.SetState(spec.Id, JobItemState.Downloading);
            journal.Save(journalPath);

            try
            {
                var dl = await cache.FetchVerified(
                    spec.ExpectedSha256,
                    spec.LocalPath,
                    spec.Url,
                    spec.SizeLimit,
                    spec.Label,
                    token,
                    downloadProgress).ConfigureAwait(false);
                if (dl.CacheHit) outcome.CacheHits++;
                else outcome.DownloadedCount++;

                resolvedBySha[spec.ExpectedSha256] = dl.Path;
                journal.SetState(spec.Id, JobItemState.DownloadedVerified, null, dl.Path);
                journal.Save(journalPath);
            }
            catch (OperationCanceledException)
            {
                journal.SetState(spec.Id, JobItemState.Cancelled, "Cancelled by user.");
                journal.Save(journalPath);
                throw;
            }
            catch (Exception ex)
            {
                journal.SetState(spec.Id, JobItemState.Failed, ex.Message);
                journal.Save(journalPath);
                throw;
            }
        }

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
            foreach (var sha in resolvedBySha.Values.Select(p => Path.GetFileName(p)).ToArray())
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
