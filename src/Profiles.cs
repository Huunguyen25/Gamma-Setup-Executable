using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Web.Script.Serialization;

sealed class InstallProfileEntry
{
    public string Name { get; set; }
    public string Channel { get; set; } // "Stable", "Experimental", "Custom"
    public string InstallRoot { get; set; }
    public string CacheDir { get; set; }
    public CacheMode CacheMode { get; set; }
    public string LastRevision { get; set; }
    public string AddedUtc { get; set; }
}

sealed class InstallProfileRegistry
{
    public int Schema { get; set; } = 1;
    public List<InstallProfileEntry> Profiles { get; set; } = new List<InstallProfileEntry>();

    public static InstallProfileRegistry Load(string registryPath)
    {
        if (!File.Exists(registryPath)) return new InstallProfileRegistry();
        Guard.Plain(registryPath);
        var reg = new JavaScriptSerializer { MaxJsonLength = 4000000 }
            .Deserialize<InstallProfileRegistry>(File.ReadAllText(registryPath));
        return reg != null && reg.Profiles != null ? reg : new InstallProfileRegistry();
    }

    public void Save(string registryPath)
    {
        Guard.AtomicWriteAllText(registryPath,
            new JavaScriptSerializer { MaxJsonLength = 4000000 }.Serialize(this));
    }

    public void AddOrUpdate(InstallProfileEntry entry)
    {
        Guard.Require(entry != null && !String.IsNullOrWhiteSpace(entry.Name) && !String.IsNullOrWhiteSpace(entry.InstallRoot),
            "Profile name and install folder are required.");
        string normalizedRoot = Path.GetFullPath(entry.InstallRoot);
        Guard.Require(!Profiles.Any(p => !String.Equals(p.Name, entry.Name, StringComparison.OrdinalIgnoreCase) &&
            Guard.PathsOverlap(p.InstallRoot, normalizedRoot)),
            "Install folder overlaps with another registered profile.");
        entry.InstallRoot = normalizedRoot;
        if (String.IsNullOrEmpty(entry.AddedUtc)) entry.AddedUtc = DateTime.UtcNow.ToString("o");
        if (String.IsNullOrEmpty(entry.Channel)) entry.Channel = "Custom";
        Profiles.RemoveAll(p => String.Equals(p.Name, entry.Name, StringComparison.OrdinalIgnoreCase));
        Profiles.Add(entry);
    }

    public bool Remove(string name)
    {
        // Removes registry entry only; never deletes game files on disk.
        return Profiles.RemoveAll(p => String.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)) > 0;
    }

    public static List<string> ListMo2Profiles(string installRoot)
    {
        string dir = Path.Combine(installRoot, "GAMMA", "profiles");
        if (!Directory.Exists(dir)) return new List<string>();
        Guard.Plain(dir);
        return Directory.EnumerateDirectories(dir)
            .Select(d => Path.GetFileName(d))
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }
}

sealed class Mo2ModEntry
{
    public string Name { get; set; }
    public bool Enabled { get; set; }
    public bool IsSeparator { get { return Name != null && Name.EndsWith("_separator", StringComparison.OrdinalIgnoreCase); } }
    public int LineIndex { get; set; }
}

static class Mo2ModManager
{
    public static string ModListPath(string installRoot, string mo2Profile = "G.A.M.M.A")
    {
        Guard.Require(!Guard.Relative(mo2Profile).Contains("/"), "Invalid MO2 profile name.");
        return Guard.Child(installRoot, "GAMMA/profiles/" + mo2Profile + "/modlist.txt");
    }

    public static List<Mo2ModEntry> ReadMods(string modlistPath)
    {
        Guard.Plain(modlistPath);
        var list = new List<Mo2ModEntry>();
        var lines = File.ReadAllLines(modlistPath);
        for (int i = 0; i < lines.Length; i++)
        {
            string line = lines[i].TrimEnd();
            if (line.Length == 0 || line.StartsWith("#")) continue;
            if (line[0] != '+' && line[0] != '-') continue;
            list.Add(new Mo2ModEntry { Name = line.Substring(1), Enabled = line[0] == '+', LineIndex = i });
        }
        return list;
    }

    public static void SetEnabled(string modlistPath, string modName, bool enabled, string backupDir)
    {
        Guard.Plain(modlistPath);
        Guard.Require(!String.IsNullOrEmpty(modName), "Missing mod name.");
        var lines = File.ReadAllLines(modlistPath).ToList();
        int idx = -1;
        for (int i = 0; i < lines.Count; i++)
        {
            string t = lines[i].TrimEnd();
            if (t.Length > 1 && (t[0] == '+' || t[0] == '-') &&
                String.Equals(t.Substring(1), modName, StringComparison.OrdinalIgnoreCase))
            {
                idx = i;
                break;
            }
        }
        Guard.Require(idx >= 0, "Mod entry not found in modlist.txt: " + modName);

        if (!String.IsNullOrEmpty(backupDir))
        {
            Directory.CreateDirectory(backupDir);
            string bak = Path.Combine(backupDir, "modlist-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fff") + "-" + Guid.NewGuid().ToString("N").Substring(0, 6) + ".txt.bak");
            File.Copy(modlistPath, bak, false);
        }

        lines[idx] = (enabled ? "+" : "-") + lines[idx].TrimEnd().Substring(1);
        Guard.AtomicWriteAllText(modlistPath, String.Join("\r\n", lines) + "\r\n");
    }
}
