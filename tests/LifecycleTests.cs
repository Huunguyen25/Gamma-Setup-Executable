using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Diagnostics;
using System.Collections.Generic;

static class LifecycleTests
{
    static readonly CancellationToken none = CancellationToken.None;

    static void Assert(bool ok, string label)
    {
        if (!ok) throw new Exception("LifecycleTests FAILED: " + label);
        Console.WriteLine("PASS " + label);
    }

    static Artifact Pack7z(string tool, string root, string name, Dictionary<string, string> files)
    {
        var folder = Path.Combine(root, name);
        foreach (var pair in files)
        {
            var f = Guard.Child(folder, pair.Key);
            Directory.CreateDirectory(Path.GetDirectoryName(f));
            File.WriteAllText(f, pair.Value);
        }
        string output = folder + ".7z";
        using (var proc = Process.Start(new ProcessStartInfo(tool, "a -t7z -bd -bso0 \"" + output + "\" .") { WorkingDirectory = folder, UseShellExecute = false }))
        {
            proc.WaitForExit();
            if (proc.ExitCode != 0) throw new Exception("fixture archive failed");
        }
        return new Artifact { Source = name, LocalPath = output, Hash = Guard.Digest(output, none), ExpandedLimit = 100000 };
    }

    static string HashText(string data) { return Guard.Hash(new MemoryStream(Encoding.UTF8.GetBytes(data)), none); }

    public static void Run(string root, string sevenZipPath)
    {
        string dir = Directory.CreateDirectory(Path.Combine(root, "lifecycle")).FullName;

        // 1. Journal persistence & crash recovery reconciliation.
        string jpath = Path.Combine(dir, "journal.json");
        string dummyFile = Path.Combine(dir, "cached.bin");
        File.WriteAllText(dummyFile, "valid-data");
        string dummySha = Guard.Digest(dummyFile, none);

        var journal = new InstallJournal { InstallRoot = dir, Revision = new string('a', 40) };
        journal.Items.Add(new JobItemRecord { Id = "good", ExpectedSha256 = dummySha, CachedPath = dummyFile, State = JobItemState.DownloadedVerified });
        journal.Items.Add(new JobItemRecord { Id = "stale", ExpectedSha256 = new string('9', 64), CachedPath = dummyFile, State = JobItemState.DownloadedVerified });
        journal.Items.Add(new JobItemRecord { Id = "interrupted", ExpectedSha256 = dummySha, CachedPath = dummyFile, State = JobItemState.Extracting });
        journal.Save(jpath);

        var loaded = InstallJournal.Load(jpath);
        int downgraded = loaded.ReconcileWithDisk(none);
        Assert(downgraded == 2 &&
               loaded.Items.First(i => i.Id == "good").State == JobItemState.DownloadedVerified &&
               loaded.Items.First(i => i.Id == "stale").State == JobItemState.Pending &&
               loaded.Items.First(i => i.Id == "interrupted").State == JobItemState.DownloadedVerified,
               "journal crash recovery preserves verified cache and downgrades stale items");

        // 2. SpecialRepos archive prefix stripping + deduplicated mod extraction in InstallJob.
        const string sharedUrl = "https://www.moddb.com/addons/start/777";
        string maker = "Group\n" + sharedUrl + "\tOptA\t- A\tOne\n" + sharedUrl + "\tOptB\t- B\tTwo\n";
        string order = "+Group_separator\n+2- One - A\n+3- Two - B\n+ExtraAddon\n";
        string defaults = "renderer renderer_r4\n";
        var sharedMod = Pack7z(sevenZipPath, dir, "shared", new Dictionary<string, string>
        {
            { "OptA/gamedata/a.txt", "from-a" },
            { "OptB/gamedata/b.txt", "from-b" }
        });
        sharedMod.Source = sharedUrl;

        var gammaPack = Pack7z(sevenZipPath, dir, "gamma_wrapped", new Dictionary<string, string>
        {
            { "Stalker_GAMMA-" + new string('b', 40) + "/G.A.M.M.A/" + Catalog.Maker, maker },
            { "Stalker_GAMMA-" + new string('b', 40) + "/G.A.M.M.A/" + Catalog.Order, order },
            { "Stalker_GAMMA-" + new string('b', 40) + "/G.A.M.M.A/" + Catalog.Defaults, defaults },
            { "Stalker_GAMMA-" + new string('b', 40) + "/G.A.M.M.A/modpack_patches/p.txt", "patch" },
            { "Stalker_GAMMA-" + new string('b', 40) + "/G.A.M.M.A/modpack_addons/ExtraAddon/gamedata/e.txt", "e" }
        });
        var setupRepo = Pack7z(sevenZipPath, dir, "gamma_setup_repo", new Dictionary<string, string>
        {
            { "gamma_setup-1234/modpack_addons/ExtraAddon/gamedata/setup.txt", "from-setup" }
        });
        var plan = new Plan
        {
            Revision = new string('b', 40),
            MakerHash = HashText(maker),
            ProfileHash = HashText(order),
            DefaultHash = HashText(defaults),
            Anomaly = Pack7z(sevenZipPath, dir, "base2", new Dictionary<string, string> { { "AnomalyLauncher.exe", "x" }, { "bin/AnomalyDX11.exe", "x" } }),
            Organizer = Pack7z(sevenZipPath, dir, "mo22", new Dictionary<string, string> { { "ModOrganizer.exe", "x" } }),
            Gamma = gammaPack,
            AdditionalRepos = new List<RepoOverlay>
            {
                new RepoOverlay { Id = "gamma_setup", ArchivePrefix = "gamma_setup", SourceSubpath = "modpack_addons", DestinationTarget = "GAMMA/mods", Archive = setupRepo }
            }
        };
        plan.Mods["2"] = sharedMod;
        plan.Mods["3"] = sharedMod;

        string dest = Path.Combine(dir, "dedupe_inst");
        string installJournalPath = Path.Combine(dir, "dedupe_journal.json");
        var receipt = new InstallJob(new SevenZip(sevenZipPath), none, _ => { }).Fresh(dest, plan, installJournalPath);
        Assert(File.Exists(Path.Combine(dest, "GAMMA/mods/2- One - A/gamedata/a.txt")) &&
               File.Exists(Path.Combine(dest, "GAMMA/mods/3- Two - B/gamedata/b.txt")) &&
               File.ReadAllText(Path.Combine(dest, "GAMMA/mods/ExtraAddon/gamedata/setup.txt")) == "from-setup" &&
               InstallJournal.Load(installJournalPath).Completed,
               "deduplicated archive + wrapped Stalker_GAMMA + special repo overlay");

        // 3. Mo2Launcher readiness check.
        string reason;
        Assert(Mo2Launcher.CanLaunch(dest, out reason), "Mo2Launcher recognizes valid portable install");
        Assert(!Mo2Launcher.CanLaunch(Path.Combine(dir, "nonexistent"), out reason), "Mo2Launcher blocks missing install");

        // 4. Updater diff (added, changed, instruction-changed, removed-managed, preserved-custom).
        var curMods = Catalog.Parse(maker);
        string nextMaker = "Group\n" + sharedUrl + "\tOptA_NEW\t- A\tOne\nhttps://github.com/o/r\t0\t- C\tThree\n";
        var nextMods = Catalog.Parse(nextMaker);
        var targetPlan = new Plan
        {
            Revision = new string('c', 40),
            MakerHash = HashText(nextMaker),
            ProfileHash = HashText(order),
            DefaultHash = HashText(defaults),
            Anomaly = plan.Anomaly,
            Organizer = plan.Organizer,
            Gamma = plan.Gamma
        };
        targetPlan.Mods["2"] = sharedMod; // same hash, different instruction!
        targetPlan.Mods["3"] = new Artifact { Source = "https://github.com/o/r", Hash = new string('1', 64) };
        var diff = UpdaterService.Compare(receipt, curMods, targetPlan, nextMods, new[] { "2- One - A", "3- Two - B", "MyCustomMod" });
        Assert(diff.InstructionChangedMods.Contains("2- One - A") &&
               diff.ChangedMods.Contains("3- Three - C") &&
               diff.PreservedCustomMods.Contains("MyCustomMod"),
               "update diff detects instruction change, archive change, and preserves custom mod");

        // 5. Cache pruning protects pinned/partial/user-supplied files & offline bundle export/import.
        string cacheDir = Path.Combine(dir, "cache_prune");
        var cache = new Cache(cacheDir, null);
        cache.Get(plan.Anomaly.Hash, plan.Anomaly.LocalPath, null, 100000, none).GetAwaiter().GetResult();
        cache.Get(sharedMod.Hash, sharedMod.LocalPath, null, 100000, none).GetAwaiter().GetResult();
        string userFile = Path.Combine(cacheDir, "my-notes.txt");
        File.WriteAllText(userFile, "keep-me");
        string unrefSha = new string('a', 64);
        File.WriteAllText(Path.Combine(cacheDir, unrefSha), "old-installer-blob");

        var prunePlan = cache.PreviewPrune(new HashSet<string> { plan.Anomaly.Hash, sharedMod.Hash });
        Assert(prunePlan.Candidates.Count == 1 && prunePlan.Candidates[0].Sha256 == unrefSha,
            "cache prune preview targets only unreferenced installer entries");
        Assert(cache.ApplyPrune(prunePlan, true) == 1 && File.Exists(userFile) && !File.Exists(Path.Combine(cacheDir, unrefSha)),
            "cache prune preserves user and pinned files");

        string bundleDir = Path.Combine(dir, "offline_bundle");
        UpdaterService.ExportOfflineBundle(bundleDir, plan, cacheDir, none);
        string importCache = Path.Combine(dir, "imported_cache");
        var importReport = UpdaterService.ImportOfflineBundle(bundleDir, importCache, none);
        Assert(importReport.ImportedCount == 2 && importReport.MissingArchives.Count >= 1 && !importReport.IsComplete,
            "offline bundle import reports imported and missing archives accurately");

        // 6. StoragePreflight overlap rejection.
        var overlap = StoragePreflight.Evaluate(
            Path.Combine(dir, "root"),
            Path.Combine(dir, "root", "Anomaly", "cache"),
            CacheMode.Standard, 100, 100, 100, 100, 100);
        Assert(!overlap.Passed && overlap.Errors.Any(e => e.Contains("overlap")), "StoragePreflight rejects overlapping cache path");

        // 7. ApiCatalog parsing & maker comparison.
        var api = ApiCatalog.Parse("{\"mods\":[{\"name\":\"One\",\"patch\":\"- A\",\"download_url\":\"" + sharedUrl + "\",\"md5\":\"0123456789abcdef0123456789abcdef\"}]}");
        var cmp = ApiCatalog.CompareWithMaker(api, curMods);
        Assert(api.Count == 1 && cmp.MatchedCount == 2 && cmp.DigestBackfilledCount == 2, "ApiCatalog parses envelope and compares with maker list");

        // 8. ModDbResolver anti-bot challenge detection & direct link extraction.
        var challenge = ModDbResolver.ParseDownloadPage("https://www.moddb.com/mods/test", "<title>Just a moment...</title>", "mod.7z");
        Assert(challenge.Status == SourceResolutionStatus.ManualFallbackRequired, "ModDbResolver flags challenge as manual fallback");
        var resolved = ModDbResolver.ParseDownloadPage("https://www.moddb.com/mods/test", "<a href=\"/downloads/mirror/123/456/abc\">Download</a>", "mod.7z");
        Assert(resolved.Status == SourceResolutionStatus.Resolved && resolved.DirectDownloadUrl.StartsWith("https://www.moddb.com/downloads/mirror/"),
            "ModDbResolver extracts valid mirror link");

        // 9. GitHubResolver pinned URL & rate-limit parsing.
        Assert(GitHubResolver.PinnedCommitArchiveUrl("Grokitach", "Stalker_GAMMA", Catalog.Revision).EndsWith(Catalog.Revision + ".zip"),
            "GitHubResolver builds pinned commit archive URL");
        var rlResp = new HttpResponseMessage((HttpStatusCode)403);
        rlResp.Headers.TryAddWithoutValidation("X-RateLimit-Remaining", "0");
        rlResp.Headers.TryAddWithoutValidation("X-RateLimit-Reset", (DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 60).ToString());
        var wait = GitHubResolver.ParseRateLimitWait(rlResp);
        Assert(wait.HasValue && wait.Value.TotalSeconds > 30, "GitHubResolver parses rate-limit reset");

        // 10. DiagnosticsLog secret & profile redaction.
        string redacted = DiagnosticsLog.Redact("Authorization: Bearer secret123 token=abc path=" + Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) + "\\x");
        Assert(!redacted.Contains("secret123") && !redacted.Contains("abc") && redacted.Contains("%USERPROFILE%"),
            "DiagnosticsLog redacts secrets and user profile path");

        // 11. Stalker_GAMMA consistency check & live TSV API parser.
        Assert(!SpecialRepos.StalkerGamma.Validated && SpecialRepos.GammaLargeFilesV2.DirectoriesOnly,
            "SpecialRepos flags match live verification status");
        var tsvApi = ApiCatalog.Parse("Audio\n" + sharedUrl + "\tOptA\t- A\tOne\thttps://www.moddb.com/page\tmod_a.zip\t0123456789abcdef0123456789abcdef\n");
        Assert(tsvApi.Count == 1 && tsvApi[0].ArchiveName == "mod_a.zip" && tsvApi[0].Md5 == "0123456789abcdef0123456789abcdef",
            "ApiCatalog parses live TSV format with archive name and MD5");

        // 12. Catalog.MatchProfile distinguishes case-only mismatches from missing entries.
        var pm = Catalog.MatchProfile(Catalog.Parse("Audio\n" + sharedUrl + "\t0\t- verdatim\tTooltips\n"), new[] { "2- Tooltips - Verdatim" });
        Assert(pm.CaseOnlyMismatches.Count == 1 && pm.UnmatchedMakerFolders.Count == 0,
            "MatchProfile separates case-only mismatches from missing entries");

        // 13. DirectoriesOnly overlay skips root LICENSE/README files.
        string glfSrc = Path.Combine(dir, "glf_src");
        string glfDst = Path.Combine(dir, "glf_dst");
        Directory.CreateDirectory(Path.Combine(glfSrc, "SomeMod", "gamedata"));
        File.WriteAllText(Path.Combine(glfSrc, "LICENSE"), "gpl");
        File.WriteAllText(Path.Combine(glfSrc, "README.md"), "readme");
        File.WriteAllText(Path.Combine(glfSrc, "SomeMod", "gamedata", "a.txt"), "ok");
        SpecialRepos.OverlayDirectory(glfSrc, glfDst, true, true, none);
        Assert(File.Exists(Path.Combine(glfDst, "SomeMod", "gamedata", "a.txt")) &&
               !File.Exists(Path.Combine(glfDst, "LICENSE")) && !File.Exists(Path.Combine(glfDst, "README.md")),
               "DirectoriesOnly overlay excludes root LICENSE and README");

        // 14. Cache.CollectProtectedHashes protects active receipt and journal hashes.
        var prot = Cache.CollectProtectedHashes(dest, cacheDir);
        Assert(prot.Contains(plan.Anomaly.Hash) && prot.Contains(sharedMod.Hash) && prot.Contains(plan.Gamma.Hash),
            "CollectProtectedHashes protects receipt and journal archive hashes");

        // 15. ManifestResolver flags .rar archives when full 7z.exe is missing.
        var rarModList = Catalog.Parse("Audio\n" + sharedUrl + "\t0\t- Dev\tRarMod\thttps://www.moddb.com/page\tmod.rar\t0123456789abcdef0123456789abcdef\n");
        var rNo7z = ManifestResolver.EvaluateLiveReadiness(rarModList, new[] { "2- RarMod - Dev" }, true, true, false);
        var rWith7z = ManifestResolver.EvaluateLiveReadiness(rarModList, new[] { "2- RarMod - Dev" }, true, true, true);
        Assert(rNo7z.Blockers.Any(b => b.Contains(".rar")) && !rWith7z.Blockers.Any(b => b.Contains(".rar")),
            "EvaluateLiveReadiness gates .rar mods on full 7z.exe");

        // 16. PlanBuilder end-to-end pipeline: Cache -> Journal -> InstallJob -> UserLtx merge.
        string pbDest = Path.Combine(dir, "pb_inst");
        string pbCacheDir = Path.Combine(dir, "pb_cache");
        string oldUserLtx = Path.Combine(dir, "old_user.ltx");
        File.WriteAllText(oldUserLtx, "renderer renderer_r3\r\ncustom_bind 1\r\n");
        var pbCache = new Cache(pbCacheDir, null);
        var pbReq = new ResolvedPipelineRequest
        {
            InstallRoot = pbDest,
            CacheDir = pbCacheDir,
            Revision = plan.Revision,
            MakerHash = plan.MakerHash,
            ProfileHash = plan.ProfileHash,
            DefaultHash = plan.DefaultHash,
            CacheMode = CacheMode.Standard,
            Anomaly = new TrustedSourceSpec { Id = "anomaly", Kind = "Anomaly", Label = "Anomaly", LocalPath = plan.Anomaly.LocalPath, ExpectedSha256 = plan.Anomaly.Hash, SizeLimit = 100000, ExpandedLimit = 100000 },
            Organizer = new TrustedSourceSpec { Id = "mo2", Kind = "MO2", Label = "MO2", LocalPath = plan.Organizer.LocalPath, ExpectedSha256 = plan.Organizer.Hash, SizeLimit = 100000, ExpandedLimit = 100000 },
            Gamma = new TrustedSourceSpec { Id = "gamma", Kind = "Repo", Label = "Stalker_GAMMA", LocalPath = plan.Gamma.LocalPath, ExpectedSha256 = plan.Gamma.Hash, SizeLimit = 100000, ExpandedLimit = 100000 },
            ExistingUserLtxPath = oldUserLtx
        };
        pbReq.ModSources["2"] = new TrustedSourceSpec { Id = "mod-2", Kind = "Mod", Label = "One", Url = sharedUrl, LocalPath = sharedMod.LocalPath, ExpectedSha256 = sharedMod.Hash, SizeLimit = 100000, ExpandedLimit = 100000 };
        pbReq.ModSources["3"] = new TrustedSourceSpec { Id = "mod-3", Kind = "Mod", Label = "Two", Url = sharedUrl, LocalPath = sharedMod.LocalPath, ExpectedSha256 = sharedMod.Hash, SizeLimit = 100000, ExpandedLimit = 100000 };
        var pbOut = PlanBuilder.AcquireAndInstallAsync(pbReq, pbCache, new SevenZip(sevenZipPath), none, _ => { }).GetAwaiter().GetResult();
        string mergedLtx = File.ReadAllText(Path.Combine(pbDest, "Anomaly", "appdata", "user.ltx"));
        Assert(pbOut.Journal.Completed && pbOut.DedupedSkipped == 1 && pbOut.UserLtxResult != null &&
               mergedLtx.Contains("renderer renderer_r3") && mergedLtx.Contains("custom_bind 1"),
               "PlanBuilder executes full Cache -> Journal -> InstallJob -> UserLtx merge pipeline");

        // 17. ArchiveOptions.ExpectedMd5 enforces compatibility check when provided.
        string md5BadOut = Path.Combine(dir, "md5_bad");
        bool md5Rejected = false;
        try
        {
            new SevenZip(sevenZipPath).Extract(plan.Anomaly.LocalPath, plan.Anomaly.Hash, md5BadOut,
                new ArchiveOptions { ExpandedBudget = 100000, ExpectedMd5 = new string('0', 32) }, none);
        }
        catch (InvalidDataException) { md5Rejected = true; }
        Assert(md5Rejected && !Directory.Exists(md5BadOut), "ArchiveOptions.ExpectedMd5 rejects mismatched MD5");

        // 18. Cache fast-path skips re-hash when metadata matches; forceRehash detects corruption.
        string fpCacheDir = Path.Combine(dir, "fp_cache");
        var fpCache = new Cache(fpCacheDir, null) { SkipRehashWhenMetadataMatches = true };
        fpCache.FetchVerified(dummySha, dummyFile, null, 100000, "dummy", none, null, true).GetAwaiter().GetResult();
        var fastHit = fpCache.FetchVerified(dummySha, null, null, 100000, "dummy", none, null, false).GetAwaiter().GetResult();
        Assert(fastHit.CacheHit, "Cache fast-path returns verified hit when metadata matches");
        File.WriteAllText(Path.Combine(fpCacheDir, dummySha), "CORRUPT!!!");
        bool caughtTamper = false;
        try { fpCache.FetchVerified(dummySha, null, null, 100000, "dummy", none, null, true).GetAwaiter().GetResult(); }
        catch (InvalidDataException) { caughtTamper = true; }
        Assert(caughtTamper, "Cache forceRehash detects tampered entry");

        // 19. PlanBuilder 4-tier recovery ladder: failing official URL falls back to verified mirror, then manual fallback report.
        byte[] mirrorPayload = Encoding.UTF8.GetBytes("mirror-verified-body");
        string mirrorSha = Guard.Hash(new MemoryStream(mirrorPayload), none);
        string mirrorCacheDir = Path.Combine(dir, "mirror_cache");
        var mirrorHandler = new RangeMockHandler
        {
            Responder = req => req.RequestUri.Host == "github.com"
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(mirrorPayload) }
                : new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
        };
        using (var mClient = new HttpClient(mirrorHandler))
        {
            var mCache = new Cache(mirrorCacheDir, mClient, new DownloadOptions { EnforceCatalogAllowlist = false, BackoffBaseMs = 5, MaxRetries = 0 });
            var failReq = new ResolvedPipelineRequest
            {
                InstallRoot = Path.Combine(dir, "mirror_inst_fail"),
                CacheDir = mirrorCacheDir,
                Revision = plan.Revision,
                MakerHash = plan.MakerHash,
                ProfileHash = plan.ProfileHash,
                DefaultHash = plan.DefaultHash,
                Anomaly = new TrustedSourceSpec { Id = "anomaly", Kind = "Anomaly", Label = "Anomaly", LocalPath = plan.Anomaly.LocalPath, ExpectedSha256 = plan.Anomaly.Hash, SizeLimit = 100000, ExpandedLimit = 100000 },
                Organizer = new TrustedSourceSpec { Id = "mo2", Kind = "MO2", Label = "MO2", LocalPath = plan.Organizer.LocalPath, ExpectedSha256 = plan.Organizer.Hash, SizeLimit = 100000, ExpandedLimit = 100000 },
                Gamma = new TrustedSourceSpec
                {
                    Id = "gamma",
                    Kind = "Repo",
                    Label = "GammaMissing",
                    Url = "https://www.moddb.com/unavailable",
                    VerifiedMirrorUrls = new List<string> { "https://raw.githubusercontent.com/Grokitach/missing" },
                    ExpectedSha256 = new string('d', 64),
                    SizeLimit = 100000,
                    ExpandedLimit = 100000
                }
            };
            var failOut = PlanBuilder.AcquireAndInstallAsync(failReq, mCache, new SevenZip(sevenZipPath), none, _ => { }).GetAwaiter().GetResult();
            Assert(!failOut.Succeeded && failOut.Failures.Count == 1 &&
                   failOut.Failures[0].AttemptedTiers.Contains(RecoveryTier.OfficialSource) &&
                   failOut.Failures[0].AttemptedTiers.Contains(RecoveryTier.VerifiedMirror) &&
                   failOut.Failures[0].AttemptedTiers.Contains(RecoveryTier.ManualFallback) &&
                   !Directory.Exists(failReq.InstallRoot),
                   "PlanBuilder recovery ladder tries Official -> Mirror -> ManualFallback without partial install");
        }

        // 20. InstallProfileRegistry overlap rejection & Mo2ModManager safe toggle with backup.
        string regPath = Path.Combine(dir, "profiles.json");
        var reg = new InstallProfileRegistry();
        reg.AddOrUpdate(new InstallProfileEntry { Name = "Stable", Channel = "Stable", InstallRoot = dest });
        bool overlapRejected = false;
        try { reg.AddOrUpdate(new InstallProfileEntry { Name = "Nested", Channel = "Custom", InstallRoot = Path.Combine(dest, "sub") }); }
        catch (InvalidDataException) { overlapRejected = true; }
        reg.Save(regPath);
        Assert(overlapRejected && InstallProfileRegistry.Load(regPath).Profiles.Count == 1,
            "InstallProfileRegistry persists profiles and rejects overlapping paths");

        string modlistFile = Mo2ModManager.ModListPath(dest);
        string mlBackupDir = Path.Combine(dir, "ml_backups");
        Mo2ModManager.SetEnabled(modlistFile, "2- One - A", false, mlBackupDir);
        var modsAfterToggle = Mo2ModManager.ReadMods(modlistFile);
        Assert(modsAfterToggle.First(m => m.Name == "2- One - A").Enabled == false &&
               Directory.GetFiles(mlBackupDir, "modlist-*.bak").Length == 1,
               "Mo2ModManager toggles mod enabled state safely with backup");

        // 21. ReShade cleanup preview targets only known ReShade files and leaves custom DLLs intact.
        string binDir = Path.Combine(dest, "Anomaly", "bin");
        File.WriteAllText(Path.Combine(binDir, "ReShade.ini"), "[GENERAL]");
        File.WriteAllText(Path.Combine(binDir, "custom_user_tool.dll"), "keep");
        var rsPreview = RepairService.PreviewReShadeCleanup(dest);
        Assert(rsPreview.Paths.Count == 1 && Path.GetFileName(rsPreview.Paths[0]) == "ReShade.ini" &&
               File.Exists(Path.Combine(binDir, "custom_user_tool.dll")),
               "PreviewReShadeCleanup flags only known ReShade files");
    }
}
