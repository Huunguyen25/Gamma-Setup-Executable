using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using System.Threading;

enum FileStatusKind
{
    StockValid,
    ExpectedGammaReplacement,
    UserOwned,
    GameGenerated,
    Missing,
    Corrupt,
    ExtraUnknown
}

sealed class FileCheckFinding
{
    public string RelativePath;
    public FileStatusKind Status;
    public string Detail;
}

sealed class IntegrityReport
{
    public List<FileCheckFinding> Findings = new List<FileCheckFinding>();
    public int StockValidCount { get { return Findings.Count(f => f.Status == FileStatusKind.StockValid); } }
    public int GammaReplacementCount { get { return Findings.Count(f => f.Status == FileStatusKind.ExpectedGammaReplacement); } }
    public int UserOwnedCount { get { return Findings.Count(f => f.Status == FileStatusKind.UserOwned); } }
    public int MissingCount { get { return Findings.Count(f => f.Status == FileStatusKind.Missing); } }
    public int CorruptCount { get { return Findings.Count(f => f.Status == FileStatusKind.Corrupt); } }
    public int ExtraUnknownCount { get { return Findings.Count(f => f.Status == FileStatusKind.ExtraUnknown); } }
    public bool IsClean { get { return MissingCount == 0 && CorruptCount == 0; } }
}

sealed class RepairPlan
{
    public List<string> FilesToRestore = new List<string>();
    public List<string> PreservedUserFiles = new List<string>();
    public List<string> MissingSourceProvenance = new List<string>();
    public bool CanApplyFully { get { return MissingSourceProvenance.Count == 0; } }
}

sealed class CleanupPreview
{
    public string Category;
    public List<string> Paths = new List<string>();
    public long TotalBytes;
}

static class RepairService
{
    public static Dictionary<string, string> ParseChecksumsMd5(string content)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (String.IsNullOrWhiteSpace(content)) return map;
        foreach (var raw in content.Split('\n'))
        {
            string line = raw.TrimEnd('\r').Trim();
            if (line.Length == 0 || line.StartsWith("#") || line.StartsWith(";")) continue;
            var m = Regex.Match(line, @"^([a-fA-F0-9]{32})\s+[\*\s]?(.+)$");
            if (!m.Success) continue;
            string rel = Guard.Relative(m.Groups[2].Value.Trim().TrimStart('.', '/'));
            map[rel] = m.Groups[1].Value.ToLowerInvariant();
        }
        return map;
    }

    public static bool IsUserOwnedPath(string key)
    {
        return new[] {
            "Anomaly/appdata/user.ltx",
            "Anomaly/appdata/axr_options.ltx",
            "Anomaly/appdata/savedgames/",
            "Anomaly/appdata/screenshots/",
            "GAMMA/profiles/",
            "GAMMA/ModOrganizer.ini",
            "GAMMA/overwrite/"
        }.Any(p => key.StartsWith(p, StringComparison.OrdinalIgnoreCase));
    }

    public static bool IsGameGeneratedPath(string key)
    {
        return new[] {
            "Anomaly/appdata/logs/",
            "Anomaly/appdata/shaders_cache/",
            "Anomaly/appdata/tmp/"
        }.Any(p => key.StartsWith(p, StringComparison.OrdinalIgnoreCase));
    }

    public static IntegrityReport InspectPatchAware(string root, Receipt receipt, CancellationToken token)
    {
        Guard.Plain(root);
        Guard.Require(receipt != null && receipt.Schema == 1 && receipt.Inventory != null, "Unknown installation state.");
        var report = new IntegrityReport();

        // Parse Anomaly/tools/checksums.md5 when present to distinguish stock vs expected GAMMA replacement.
        var stockMd5 = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string checksumsPath = Path.Combine(root, "Anomaly", "tools", "checksums.md5");
        if (File.Exists(checksumsPath))
        {
            Guard.Plain(checksumsPath);
            stockMd5 = ParseChecksumsMd5(File.ReadAllText(checksumsPath));
        }

        // Check every managed inventoried file first (missing or mismatched expected patches are ERRORS!).
        var knownFiles = new HashSet<string>(receipt.Inventory.Keys, StringComparer.OrdinalIgnoreCase);
        foreach (var item in receipt.Inventory)
        {
            token.ThrowIfCancellationRequested();
            string file = Guard.Child(root, item.Key);
            for (var d = Directory.GetParent(file); d != null && !String.Equals(d.FullName, Path.GetFullPath(root), StringComparison.OrdinalIgnoreCase); d = d.Parent)
                if (d.Exists) Guard.Plain(d.FullName);

            if (!File.Exists(file))
            {
                report.Findings.Add(new FileCheckFinding
                {
                    RelativePath = item.Key,
                    Status = FileStatusKind.Missing,
                    Detail = "Managed file or patch is missing."
                });
                continue;
            }

            string actualSha = Guard.Digest(file, token);
            if (!String.Equals(actualSha, item.Value, StringComparison.OrdinalIgnoreCase))
            {
                report.Findings.Add(new FileCheckFinding
                {
                    RelativePath = item.Key,
                    Status = FileStatusKind.Corrupt,
                    Detail = "Hash differs from recorded post-patch inventory."
                });
                continue;
            }

            if (item.Key.StartsWith("Anomaly/", StringComparison.OrdinalIgnoreCase))
            {
                string anomalyRel = item.Key.Substring("Anomaly/".Length);
                string expectedStockMd5;
                if (stockMd5.TryGetValue(anomalyRel, out expectedStockMd5))
                {
                    string actualMd5 = Guard.Md5Digest(file, token);
                    if (String.Equals(actualMd5, expectedStockMd5, StringComparison.OrdinalIgnoreCase))
                    {
                        report.Findings.Add(new FileCheckFinding { RelativePath = item.Key, Status = FileStatusKind.StockValid, Detail = "Matches stock Anomaly MD5 and receipt SHA-256." });
                    }
                    else
                    {
                        report.Findings.Add(new FileCheckFinding { RelativePath = item.Key, Status = FileStatusKind.ExpectedGammaReplacement, Detail = "Valid GAMMA replacement matching pinned post-patch receipt." });
                    }
                    continue;
                }
            }

            report.Findings.Add(new FileCheckFinding { RelativePath = item.Key, Status = FileStatusKind.ExpectedGammaReplacement, Detail = "Matches recorded receipt SHA-256." });
        }

        // Scan remaining files for user-owned, game-generated, and unknown/extra classifications (never delete automatically!).
        foreach (var file in SevenZip.Files(root))
        {
            token.ThrowIfCancellationRequested();
            string rel = file.Substring(Path.GetFullPath(root).Length + 1).Replace('\\', '/');
            if (rel.Equals("install.json", StringComparison.OrdinalIgnoreCase) || rel.StartsWith(".gamma-cache/", StringComparison.OrdinalIgnoreCase))
                continue;
            if (knownFiles.Contains(rel)) continue;

            if (IsUserOwnedPath(rel))
                report.Findings.Add(new FileCheckFinding { RelativePath = rel, Status = FileStatusKind.UserOwned, Detail = "User data/settings/profile (preserved)." });
            else if (IsGameGeneratedPath(rel))
                report.Findings.Add(new FileCheckFinding { RelativePath = rel, Status = FileStatusKind.GameGenerated, Detail = "Game-generated cache/log file." });
            else
                report.Findings.Add(new FileCheckFinding { RelativePath = rel, Status = FileStatusKind.ExtraUnknown, Detail = "Extra/untracked file (not managed by installer)." });
        }

        return report;
    }

    public static RepairPlan BuildRepairPlan(IntegrityReport report, Dictionary<string, string> availableRestoreSources)
    {
        var plan = new RepairPlan();
        foreach (var finding in report.Findings)
        {
            if (finding.Status == FileStatusKind.UserOwned)
            {
                plan.PreservedUserFiles.Add(finding.RelativePath);
                continue;
            }
            if (finding.Status != FileStatusKind.Missing && finding.Status != FileStatusKind.Corrupt) continue;

            if (availableRestoreSources != null && availableRestoreSources.ContainsKey(finding.RelativePath))
                plan.FilesToRestore.Add(finding.RelativePath);
            else
                plan.MissingSourceProvenance.Add(finding.RelativePath);
        }
        return plan;
    }

    // Targeted repair using staged copies + backup + rollback on failure. Never touches user-owned data.
    public static void ApplyRepair(
        string root,
        RepairPlan plan,
        Dictionary<string, string> verifiedRestoreSources,
        Dictionary<string, string> expectedHashes,
        string backupDir,
        CancellationToken token)
    {
        Guard.Require(plan != null && plan.CanApplyFully, "Repair plan is missing verified restore sources for one or more files.");
        var backups = new List<KeyValuePair<string, string>>();
        var created = new List<string>();
        string stampDir = Path.Combine(backupDir, "repair-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fff"));

        try
        {
            foreach (string rel in plan.FilesToRestore)
            {
                token.ThrowIfCancellationRequested();
                Guard.Require(!IsUserOwnedPath(rel), "Refused to overwrite user-owned file during repair: " + rel);
                string source = verifiedRestoreSources[rel];
                Guard.Plain(source);
                if (expectedHashes != null && expectedHashes.ContainsKey(rel))
                    Guard.Require(Guard.Digest(source, token).Equals(expectedHashes[rel], StringComparison.OrdinalIgnoreCase),
                        "Restore source hash mismatch for " + rel);

                string target = Guard.Child(root, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(target));
                if (File.Exists(target))
                {
                    Guard.Plain(target);
                    string bak = Guard.Child(stampDir, rel);
                    Directory.CreateDirectory(Path.GetDirectoryName(bak));
                    File.Copy(target, bak, true);
                    backups.Add(new KeyValuePair<string, string>(target, bak));
                }
                else
                {
                    created.Add(target);
                }

                string temp = target + ".repair.tmp";
                File.Copy(source, temp, true);
                if (File.Exists(target)) File.Replace(temp, target, null, true);
                else File.Move(temp, target);
            }
        }
        catch
        {
            // Rollback modified and newly created files on failure.
            foreach (var pair in backups)
            {
                try { if (File.Exists(pair.Value)) File.Copy(pair.Value, pair.Key, true); } catch { }
            }
            foreach (var path in created)
            {
                try { if (File.Exists(path)) File.Delete(path); } catch { }
            }
            throw;
        }
    }

    public static CleanupPreview PreviewShaderCacheCleanup(string installRoot)
    {
        var preview = new CleanupPreview { Category = "Shader cache" };
        string cacheDir = Path.Combine(installRoot, "Anomaly", "appdata", "shaders_cache");
        if (!Directory.Exists(cacheDir)) return preview;
        foreach (var file in SevenZip.Files(cacheDir))
        {
            preview.Paths.Add(file);
            preview.TotalBytes += new FileInfo(file).Length;
        }
        return preview;
    }

    // Flags only known standard ReShade binaries/config files under Anomaly/bin for optional previewed removal.
    // Never removes user-added presets or unrelated DLLs automatically.
    public static CleanupPreview PreviewReShadeCleanup(string installRoot, IEnumerable<string> knownInstallerOwnedNames = null)
    {
        var preview = new CleanupPreview { Category = "Obsolete ReShade files" };
        string binDir = Path.Combine(installRoot, "Anomaly", "bin");
        if (!Directory.Exists(binDir)) return preview;
        var targets = new HashSet<string>(knownInstallerOwnedNames ?? new[] { "ReShade.ini", "ReShade.log", "ReShadePreset.ini", "dxgi.log" }, StringComparer.OrdinalIgnoreCase);
        foreach (var file in Directory.EnumerateFiles(binDir))
        {
            string name = Path.GetFileName(file);
            if (!targets.Contains(name)) continue;
            Guard.Plain(file);
            preview.Paths.Add(file);
            preview.TotalBytes += new FileInfo(file).Length;
        }
        return preview;
    }

    public static int ApplyCleanup(CleanupPreview preview, bool userConfirmed)
    {
        Guard.Require(userConfirmed, "Cleanup requires explicit user confirmation.");
        if (preview == null) return 0;
        int removed = 0;
        foreach (var path in preview.Paths)
        {
            if (!File.Exists(path)) continue;
            Guard.Plain(path);
            File.Delete(path);
            removed++;
        }
        return removed;
    }
}
