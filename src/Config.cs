using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Diagnostics;
using System.Collections.Generic;
using System.Text.RegularExpressions;

sealed class UserLtxMergeResult
{
    public string MergedContent;
    public string BackupPath;
    public int PreservedCount;
    public int AddedDefaultCount;
    public int RemovedUnknownCount;
    public bool ResetFromCorrupt;
    public bool RestoredFromMissing;
    public List<string> Notes = new List<string>();
}

static class UserLtx
{
    // Parses X-Ray user.ltx key-value lines and raw bind lines cleanly.
    public static List<KeyValuePair<string, string>> ParseLines(string content, out bool looksValid)
    {
        looksValid = false;
        var entries = new List<KeyValuePair<string, string>>();
        if (String.IsNullOrWhiteSpace(content)) return entries;
        if (content.IndexOf('\0') >= 0) return entries; // Binary/corrupted.

        int validSettingLines = 0;
        foreach (var raw in content.Split('\n'))
        {
            string line = raw.TrimEnd('\r').Trim();
            if (line.Length == 0) continue;
            if (line.StartsWith("//") || line.StartsWith(";"))
            {
                entries.Add(new KeyValuePair<string, string>("__comment__" + entries.Count, line));
                continue;
            }
            var m = Regex.Match(line, @"^([a-zA-Z0-9_]+)\s+(.+)$");
            if (!m.Success)
            {
                // Unrecognized line; keep as raw if rest looks valid.
                if (Regex.IsMatch(line, @"^unbindall$", RegexOptions.IgnoreCase))
                {
                    entries.Add(new KeyValuePair<string, string>("__raw__" + entries.Count, line));
                    validSettingLines++;
                    continue;
                }
                looksValid = false;
                return new List<KeyValuePair<string, string>>();
            }
            string key = m.Groups[1].Value;
            if (key.Equals("bind", StringComparison.OrdinalIgnoreCase) ||
                key.Equals("bind_sec", StringComparison.OrdinalIgnoreCase) ||
                key.Equals("bind_console", StringComparison.OrdinalIgnoreCase))
            {
                var bm = Regex.Match(m.Groups[2].Value, @"^([a-zA-Z0-9_]+)\s+(.+)$");
                if (bm.Success)
                    entries.Add(new KeyValuePair<string, string>(key + ":" + bm.Groups[1].Value, line));
                else
                    entries.Add(new KeyValuePair<string, string>("__raw__" + entries.Count, line));
            }
            else
            {
                entries.Add(new KeyValuePair<string, string>(key, line));
            }
            validSettingLines++;
        }
        looksValid = validSettingLines > 0;
        return entries;
    }

    public static string Backup(string userLtxPath, string backupDir)
    {
        if (!File.Exists(userLtxPath)) return null;
        Guard.Plain(userLtxPath);
        Directory.CreateDirectory(backupDir);
        string stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fff");
        string dest = Path.Combine(backupDir, "user-" + stamp + ".ltx.bak");
        if (File.Exists(dest))
            dest = Path.Combine(backupDir, "user-" + stamp + "-" + Guid.NewGuid().ToString("N").Substring(0, 6) + ".ltx.bak");
        File.Copy(userLtxPath, dest, false);
        return dest;
    }

    public static UserLtxMergeResult MergeWithOfficialDefaults(
        string existingPath,
        string officialDefaultContent,
        string backupDir,
        bool allowResetIfCorrupt)
    {
        var result = new UserLtxMergeResult();
        bool defaultsValid;
        var defaultEntries = ParseLines(officialDefaultContent, out defaultsValid);
        Guard.Require(defaultsValid, "Official default user.ltx is invalid.");

        if (!File.Exists(existingPath))
        {
            result.MergedContent = officialDefaultContent;
            result.RestoredFromMissing = true;
            result.AddedDefaultCount = defaultEntries.Count(e => !e.Key.StartsWith("__comment__"));
            result.Notes.Add("user.ltx was missing; applied matching official GAMMA defaults without launching Anomaly.");
            return result;
        }

        string existingContent = File.ReadAllText(existingPath);
        bool existingValid;
        var existingEntries = ParseLines(existingContent, out existingValid);
        result.BackupPath = Backup(existingPath, backupDir);

        if (!existingValid)
        {
            if (!allowResetIfCorrupt)
                throw new InvalidDataException("Existing user.ltx appears corrupted. Original backed up to " + result.BackupPath + ". Confirm reset to restore official defaults.");
            result.MergedContent = officialDefaultContent;
            result.ResetFromCorrupt = true;
            result.AddedDefaultCount = defaultEntries.Count(e => !e.Key.StartsWith("__comment__"));
            result.Notes.Add("Corrupted user.ltx was backed up and reset to matching official defaults.");
            return result;
        }

        var existingByKey = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in existingEntries)
        {
            if (kv.Key.StartsWith("__comment__") || kv.Key.StartsWith("__raw__")) continue;
            existingByKey[kv.Key] = kv.Value;
        }

        var defaultKeys = new HashSet<string>(
            defaultEntries.Where(e => !e.Key.StartsWith("__comment__") && !e.Key.StartsWith("__raw__")).Select(e => e.Key),
            StringComparer.OrdinalIgnoreCase);

        var sb = new StringBuilder();
        var emitted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var def in defaultEntries)
        {
            if (def.Key.StartsWith("__comment__") || def.Key.StartsWith("__raw__"))
            {
                sb.AppendLine(def.Value);
                continue;
            }
            string userLine;
            if (existingByKey.TryGetValue(def.Key, out userLine))
            {
                sb.AppendLine(userLine);
                result.PreservedCount++;
            }
            else
            {
                sb.AppendLine(def.Value);
                result.AddedDefaultCount++;
            }
            emitted.Add(def.Key);
        }

        // Preserve user-only binds/settings that don't exist in default template, noting them for review.
        foreach (var kv in existingByKey)
        {
            if (!defaultKeys.Contains(kv.Key))
            {
                sb.AppendLine(kv.Value);
                result.RemovedUnknownCount++;
            }
        }

        result.MergedContent = sb.ToString();
        result.Notes.Add("Preserved " + result.PreservedCount + " user settings, added " + result.AddedDefaultCount +
            " new defaults, retained " + result.RemovedUnknownCount + " user-only/legacy entries (backup saved).");
        return result;
    }
}

static class McmBackup
{
    public static readonly string[] RelativePaths = new[]
    {
        "Anomaly/appdata/axr_options.ltx",
        "Anomaly/appdata/user.ltx",
        "GAMMA/overwrite/gamedata/configs/mod_settings_cache.ltx",
        "GAMMA/profiles/G.A.M.M.A/modlist.txt",
        "GAMMA/profiles/G.A.M.M.A/loadorder.txt",
        "GAMMA/profiles/G.A.M.M.A/plugins.txt"
    };

    public static List<string> BackupUserState(string installRoot, string backupDir, System.Threading.CancellationToken token)
    {
        var saved = new List<string>();
        string stampDir = Path.Combine(backupDir, "settings-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fff"));
        if (Directory.Exists(stampDir))
            stampDir += "-" + Guid.NewGuid().ToString("N").Substring(0, 6);
        foreach (var rel in RelativePaths)
        {
            token.ThrowIfCancellationRequested();
            string src = Guard.Child(installRoot, rel);
            if (!File.Exists(src)) continue;
            Guard.Plain(src);
            string dst = Guard.Child(stampDir, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(dst));
            File.Copy(src, dst, true);
            saved.Add(rel);
        }
        return saved;
    }

    public static int RestoreUserState(string backupStampDir, string installRoot, System.Threading.CancellationToken token)
    {
        Guard.Require(Directory.Exists(backupStampDir), "Backup folder not found: " + backupStampDir);
        int restored = 0;
        foreach (var file in SevenZip.Files(backupStampDir))
        {
            token.ThrowIfCancellationRequested();
            string rel = file.Substring(backupStampDir.Length + 1);
            string dst = Guard.Child(installRoot, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(dst));
            File.Copy(file, dst, true);
            restored++;
        }
        return restored;
    }
}

static class Mo2Launcher
{
    public static bool CanLaunch(string installRoot, out string reason)
    {
        reason = null;
        if (String.IsNullOrEmpty(installRoot) || !Directory.Exists(installRoot))
        {
            reason = "Installation folder does not exist.";
            return false;
        }
        string receiptPath = Path.Combine(installRoot, "install.json");
        string liveReceiptPath = Path.Combine(installRoot, "install-live.json");
        if (!File.Exists(receiptPath) && !File.Exists(liveReceiptPath))
        {
            reason = "No installation found yet.";
            return false;
        }
        string mo2 = Path.Combine(installRoot, "GAMMA", "ModOrganizer.exe");
        string ini = Path.Combine(installRoot, "GAMMA", "ModOrganizer.ini");
        string portable = Path.Combine(installRoot, "GAMMA", "portable.txt");
        string dx11 = Path.Combine(installRoot, "Anomaly", "bin", "AnomalyDX11.exe");
        if (!File.Exists(mo2) || !File.Exists(ini) || !File.Exists(portable))
        {
            reason = "Portable Mod Organizer 2 configuration is incomplete.";
            return false;
        }
        if (!File.Exists(dx11))
        {
            reason = "AnomalyDX11.exe is missing.";
            return false;
        }
        return true;
    }

    public static Process LaunchPortable(string installRoot)
    {
        string reason;
        Guard.Require(CanLaunch(installRoot, out reason), reason);
        string gammaDir = Path.Combine(installRoot, "GAMMA");
        string mo2 = Path.Combine(gammaDir, "ModOrganizer.exe");
        Guard.Plain(mo2);
        return Process.Start(new ProcessStartInfo(mo2)
        {
            WorkingDirectory = gammaDir,
            UseShellExecute = true
        });
    }
}
