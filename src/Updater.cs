using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Threading;
using System.Web.Script.Serialization;

sealed class UpdateDiff
{
    public string FromRevision;
    public string ToRevision;
    public bool PatchesChanged;
    public bool ProfileOrderChanged;
    public bool DefaultsChanged;
    public List<string> AddedMods = new List<string>();
    public List<string> ChangedMods = new List<string>();
    public List<string> InstructionChangedMods = new List<string>();
    public List<string> RemovedManagedMods = new List<string>();
    public List<string> PreservedCustomMods = new List<string>();
    public bool HasChanges
    {
        get
        {
            return PatchesChanged || ProfileOrderChanged || DefaultsChanged ||
                   AddedMods.Count > 0 || ChangedMods.Count > 0 ||
                   InstructionChangedMods.Count > 0 || RemovedManagedMods.Count > 0;
        }
    }
}

sealed class OfflineBundleManifest
{
    public int Schema { get; set; }
    public string Revision { get; set; }
    public string CreatedUtc { get; set; }
    public Dictionary<string, string> ArchiveHashes { get; set; } // logical name -> sha256
    public OfflineBundleManifest()
    {
        Schema = 1;
        ArchiveHashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        CreatedUtc = DateTime.UtcNow.ToString("o");
    }
}

sealed class OfflineImportReport
{
    public int ImportedCount;
    public int AlreadyCachedCount;
    public List<string> MissingArchives = new List<string>();
    public List<string> CorruptArchives = new List<string>();
    public bool IsComplete { get { return MissingArchives.Count == 0 && CorruptArchives.Count == 0; } }
}

static class UpdaterService
{
    public static UpdateDiff Compare(
        Receipt current,
        List<Mod> currentMods,
        Plan target,
        List<Mod> targetMods,
        IEnumerable<string> installedModFolders)
    {
        Guard.Require(current != null && current.Plan != null && target != null, "Missing install state or target plan.");
        var diff = new UpdateDiff
        {
            FromRevision = current.Plan.Revision,
            ToRevision = target.Revision,
            PatchesChanged = !String.Equals(current.Plan.Gamma.Hash, target.Gamma.Hash, StringComparison.OrdinalIgnoreCase),
            ProfileOrderChanged = !String.Equals(current.Plan.ProfileHash, target.ProfileHash, StringComparison.OrdinalIgnoreCase),
            DefaultsChanged = !String.Equals(current.Plan.DefaultHash, target.DefaultHash, StringComparison.OrdinalIgnoreCase)
        };

        var curByNum = (currentMods ?? new List<Mod>()).ToDictionary(m => m.Number.ToString(), m => m);
        var tgtByNum = (targetMods ?? new List<Mod>()).ToDictionary(m => m.Number.ToString(), m => m);
        var managedFolders = new HashSet<string>((currentMods ?? new List<Mod>()).Select(m => m.Folder), StringComparer.OrdinalIgnoreCase);
        var targetFolders = new HashSet<string>((targetMods ?? new List<Mod>()).Select(m => m.Folder), StringComparer.OrdinalIgnoreCase);

        foreach (var pair in tgtByNum)
        {
            Mod prev;
            if (!curByNum.TryGetValue(pair.Key, out prev))
            {
                diff.AddedMods.Add(pair.Value.Folder);
                continue;
            }
            string prevHash = current.Plan.Mods.ContainsKey(pair.Key) ? current.Plan.Mods[pair.Key].Hash : null;
            string nextHash = target.Mods.ContainsKey(pair.Key) ? target.Mods[pair.Key].Hash : null;
            bool archiveChanged = !String.Equals(prevHash, nextHash, StringComparison.OrdinalIgnoreCase) ||
                                  !String.Equals(prev.Source, pair.Value.Source, StringComparison.OrdinalIgnoreCase);
            bool instructionChanged = !String.Equals(prev.InstructionKey, pair.Value.InstructionKey, StringComparison.Ordinal);

            if (archiveChanged) diff.ChangedMods.Add(pair.Value.Folder);
            else if (instructionChanged) diff.InstructionChangedMods.Add(pair.Value.Folder);
        }

        foreach (var pair in curByNum)
        {
            if (!tgtByNum.ContainsKey(pair.Key))
                diff.RemovedManagedMods.Add(pair.Value.Folder);
        }

        foreach (var folder in installedModFolders ?? Enumerable.Empty<string>())
        {
            if (folder.EndsWith("_separator", StringComparison.OrdinalIgnoreCase)) continue;
            if (!managedFolders.Contains(folder) && !targetFolders.Contains(folder))
                diff.PreservedCustomMods.Add(folder);
        }

        return diff;
    }

    // Exports only authorized local cache entries and locked manifest metadata (never personal data/saves/credentials).
    public static OfflineBundleManifest ExportOfflineBundle(string bundleDir, Plan plan, string cacheDir, CancellationToken token)
    {
        Guard.Require(plan != null && !String.IsNullOrEmpty(plan.Revision), "Missing plan to export.");
        Directory.CreateDirectory(bundleDir);
        string archivesOut = Path.Combine(bundleDir, "archives");
        Directory.CreateDirectory(archivesOut);

        var manifest = new OfflineBundleManifest { Revision = plan.Revision };
        var required = new List<KeyValuePair<string, Artifact>>
        {
            new KeyValuePair<string, Artifact>("anomaly", plan.Anomaly),
            new KeyValuePair<string, Artifact>("mo2", plan.Organizer),
            new KeyValuePair<string, Artifact>("gamma", plan.Gamma)
        };
        foreach (var mod in plan.Mods)
            required.Add(new KeyValuePair<string, Artifact>("mod-" + mod.Key, mod.Value));

        var copied = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in required)
        {
            token.ThrowIfCancellationRequested();
            if (item.Value == null || String.IsNullOrEmpty(item.Value.Hash)) continue;
            manifest.ArchiveHashes[item.Key] = item.Value.Hash;
            if (copied.Contains(item.Value.Hash)) continue;

            string src = Path.Combine(cacheDir, item.Value.Hash);
            if (File.Exists(src))
            {
                Guard.Require(Guard.Digest(src, token).Equals(item.Value.Hash, StringComparison.OrdinalIgnoreCase),
                    "Refusing to export corrupted cache file: " + item.Value.Hash);
                string dst = Path.Combine(archivesOut, item.Value.Hash);
                File.Copy(src, dst, true);
                copied.Add(item.Value.Hash);
            }
        }

        Guard.AtomicWriteAllText(Path.Combine(bundleDir, "bundle.json"),
            new JavaScriptSerializer { MaxJsonLength = 16000000 }.Serialize(manifest));
        return manifest;
    }

    public static OfflineImportReport ImportOfflineBundle(string bundleDir, string targetCacheDir, CancellationToken token)
    {
        Guard.Plain(bundleDir);
        string manifestPath = Path.Combine(bundleDir, "bundle.json");
        Guard.Require(File.Exists(manifestPath), "Missing bundle.json in offline export.");
        var manifest = new JavaScriptSerializer { MaxJsonLength = 16000000 }
            .Deserialize<OfflineBundleManifest>(File.ReadAllText(manifestPath));
        Guard.Require(manifest != null && manifest.Schema == 1 && manifest.ArchiveHashes != null, "Invalid offline bundle manifest.");

        Directory.CreateDirectory(targetCacheDir);
        string archivesIn = Path.Combine(bundleDir, "archives");
        var report = new OfflineImportReport();
        var checkedHashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var entry in manifest.ArchiveHashes)
        {
            token.ThrowIfCancellationRequested();
            string sha = entry.Value;
            if (!checkedHashes.Add(sha)) continue;

            string dst = Path.Combine(targetCacheDir, sha);
            if (File.Exists(dst))
            {
                if (Guard.Digest(dst, token).Equals(sha, StringComparison.OrdinalIgnoreCase))
                    report.AlreadyCachedCount++;
                else
                    report.CorruptArchives.Add(entry.Key + " (existing cache corrupt)");
                continue;
            }

            string src = Path.Combine(archivesIn, sha);
            if (!File.Exists(src))
            {
                report.MissingArchives.Add(entry.Key + " (" + sha.Substring(0, 12) + ")");
                continue;
            }
            if (!Guard.Digest(src, token).Equals(sha, StringComparison.OrdinalIgnoreCase))
            {
                report.CorruptArchives.Add(entry.Key + " (bundle checksum mismatch)");
                continue;
            }
            string temp = dst + ".import.tmp";
            File.Copy(src, temp, true);
            File.Move(temp, dst);
            report.ImportedCount++;
        }
        return report;
    }

    // Applies a staged file update with full backup and rollback on failure; never touches user-owned data.
    public static void ApplyTransaction(
        string installRoot,
        Dictionary<string, string> stagedReplacements, // relativePath -> stagedSourceFile
        IEnumerable<string> managedRemovals,           // relativePaths positively owned by installer
        string backupDir,
        CancellationToken token)
    {
        var backups = new List<KeyValuePair<string, string>>();
        var created = new List<string>();
        string stampDir = Path.Combine(backupDir, "tx-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fff"));

        try
        {
            foreach (var rel in managedRemovals ?? Enumerable.Empty<string>())
            {
                token.ThrowIfCancellationRequested();
                Guard.Require(!RepairService.IsUserOwnedPath(rel), "Transaction refused to remove user-owned file: " + rel);
                string target = Guard.Child(installRoot, rel);
                if (!File.Exists(target)) continue;
                Guard.Plain(target);
                string bak = Guard.Child(stampDir, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(bak));
                File.Copy(target, bak, true);
                backups.Add(new KeyValuePair<string, string>(target, bak));
                File.Delete(target);
            }

            foreach (var pair in stagedReplacements ?? new Dictionary<string, string>())
            {
                token.ThrowIfCancellationRequested();
                Guard.Require(!RepairService.IsUserOwnedPath(pair.Key), "Transaction refused to overwrite user-owned file: " + pair.Key);
                string target = Guard.Child(installRoot, pair.Key);
                Directory.CreateDirectory(Path.GetDirectoryName(target));
                if (File.Exists(target))
                {
                    Guard.Plain(target);
                    string bak = Guard.Child(stampDir, pair.Key);
                    Directory.CreateDirectory(Path.GetDirectoryName(bak));
                    File.Copy(target, bak, true);
                    backups.Add(new KeyValuePair<string, string>(target, bak));
                }
                else
                {
                    created.Add(target);
                }
                string temp = target + ".tx.tmp";
                File.Copy(pair.Value, temp, true);
                if (File.Exists(target)) File.Replace(temp, target, null, true);
                else File.Move(temp, target);
            }
        }
        catch
        {
            foreach (var b in backups)
            {
                try { if (File.Exists(b.Value)) File.Copy(b.Value, b.Key, true); } catch { }
            }
            foreach (var c in created)
            {
                try { if (File.Exists(c)) File.Delete(c); } catch { }
            }
            throw;
        }
    }
}
