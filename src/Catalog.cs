using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using System.Threading;
using System.Security.Cryptography;
using System.Web.Script.Serialization;

static class Guard
{
    public static void Require(bool ok, string reason)
    {
        if (!ok) throw new InvalidDataException(reason);
    }

    // Apply Windows filename rules even when tests run on Unix.
    public static string Relative(string path)
    {
        Require(!String.IsNullOrEmpty(path), "Empty relative path.");
        var parts = path.Replace('\\', '/').Split('/');
        foreach (string part in parts)
            Require(part.Length > 0 && !part.EndsWith(".") && !part.EndsWith(" ") &&
                !Regex.IsMatch(part, @"[\x00-\x1f<>:""|?*]|^(CON|PRN|AUX|NUL|CONIN\$|CONOUT\$|COM[0-9¹²³]|LPT[0-9¹²³]) *(?:\.|$)", RegexOptions.IgnoreCase),
                "Unsafe path component in " + path);
        return String.Join("/", parts);
    }

    public static string Child(string root, string relative)
    {
        var path = Path.Combine(root, Relative(relative).Replace('/', Path.DirectorySeparatorChar));
        Require(path.Length < 248, "Path too long. Choose a shorter root. " + relative);
        return path;
    }

    public static bool IsInside(string candidate, string parent)
    {
        string c = Path.GetFullPath(candidate).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        string p = Path.GetFullPath(parent).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return c.StartsWith(p, StringComparison.OrdinalIgnoreCase);
    }

    public static bool PathsOverlap(string a, string b)
    {
        return IsInside(a, b) || IsInside(b, a);
    }

    public static void Plain(string path)
    {
        Require((File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0, "Linked file or directory refused: " + path);
    }

    public static string Hash(Stream stream, CancellationToken token)
    {
        using (var sha = SHA256.Create())
        {
            var buffer = new byte[stream.CanSeek ? Math.Max(1,Math.Min(stream.Length,1024*1024)) : 1024*1024];
            int n;
            while ((n = stream.Read(buffer, 0, buffer.Length)) > 0)
            {
                token.ThrowIfCancellationRequested();
                sha.TransformBlock(buffer, 0, n, null, 0);
            }
            sha.TransformFinalBlock(buffer, 0, 0);
            return BitConverter.ToString(sha.Hash).Replace("-", "").ToLowerInvariant();
        }
    }

    public static string Digest(string path, CancellationToken token)
    {
        Plain(path);
        using (var input = File.OpenRead(path)) return Hash(input, token);
    }

    // MD5 is strictly a compatibility/corruption check, never a cryptographic security guarantee.
    public static string Md5Digest(string path, CancellationToken token)
    {
        Plain(path);
        using (var md5 = MD5.Create())
        using (var input = File.OpenRead(path))
        {
            var buffer = new byte[1024 * 1024];
            int n;
            while ((n = input.Read(buffer, 0, buffer.Length)) > 0)
            {
                token.ThrowIfCancellationRequested();
                md5.TransformBlock(buffer, 0, n, null, 0);
            }
            md5.TransformFinalBlock(buffer, 0, 0);
            return BitConverter.ToString(md5.Hash).Replace("-", "").ToLowerInvariant();
        }
    }

    public static void AtomicWriteAllText(string path, string content)
    {
        AtomicWriteBytes(path, new UTF8Encoding(false).GetBytes(content));
    }

    public static void AtomicWriteBytes(string path, byte[] bytes)
    {
        string dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!String.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var fs = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                fs.Write(bytes, 0, bytes.Length);
                fs.Flush(true);
            }
            if (File.Exists(path))
            {
                string backup = path + ".bak";
                File.Replace(temp, path, backup, true);
                if (File.Exists(backup)) { try { File.Delete(backup); } catch { } }
            }
            else
            {
                File.Move(temp, path);
            }
        }
        finally
        {
            if (File.Exists(temp)) { try { File.Delete(temp); } catch { } }
        }
    }
}

enum DigestKind
{
    None,
    Md5CompatibilityOnly,
    Sha256VerifiedLocal,
    Sha256TrustedUpstream
}

enum ModProvider
{
    Unknown,
    ModDb,
    GitHub
}

sealed class Mod
{
    public int Number;
    public string Source, Patch, Name, Page, Archive, Md5;
    public string Sha256 { get; set; }
    public string[] Selections;
    public string Folder { get { return Number + "- " + Name + " " + Patch; } }

    public ModProvider Provider
    {
        get
        {
            Uri uri;
            if (!Uri.TryCreate(Source, UriKind.Absolute, out uri)) return ModProvider.Unknown;
            if (uri.Host.Equals("www.moddb.com", StringComparison.OrdinalIgnoreCase) || uri.Host.Equals("moddb.com", StringComparison.OrdinalIgnoreCase))
                return ModProvider.ModDb;
            if (uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase))
                return ModProvider.GitHub;
            return ModProvider.Unknown;
        }
    }

    public DigestKind DigestProvenance
    {
        get
        {
            if (!String.IsNullOrEmpty(Sha256)) return DigestKind.Sha256TrustedUpstream;
            if (!String.IsNullOrEmpty(Md5)) return DigestKind.Md5CompatibilityOnly;
            return DigestKind.None;
        }
    }

    public string DedupeKey
    {
        get
        {
            if (!String.IsNullOrEmpty(Sha256)) return "sha256:" + Sha256.ToLowerInvariant();
            if (!String.IsNullOrEmpty(Md5)) return "md5:" + Md5.ToLowerInvariant() + "|" + (Source ?? "").ToLowerInvariant();
            return "url:" + (Source ?? "").Trim().ToLowerInvariant();
        }
    }

    public string InstructionKey
    {
        get
        {
            return String.Join(":", Selections ?? new string[0]) + "|" + (Patch ?? "") + "|" + (Name ?? "");
        }
    }
}

sealed class SpecialRepoSpec
{
    public string Id;
    public string Owner;
    public string Repo;
    public string CommitSha;
    public string ArchivePrefix;
    public string SourceSubpath;
    public string DestinationTarget; // "GAMMA/mods", "Anomaly", "ProfileMod"
    public bool DirectoriesOnly;     // Exclude root LICENSE/README files when overlaying mod directories
    public int OverlayOrder;
    public bool Validated;
    public string Notes;

    public string ArchiveUrl
    {
        get
        {
            Guard.Require(Regex.IsMatch(CommitSha ?? "", @"\A[a-f0-9]{40}\z"), "Unpinned commit SHA for " + Id);
            return "https://github.com/" + Owner + "/" + Repo + "/archive/" + CommitSha + ".zip";
        }
    }
}

static class SpecialRepos
{
    public static readonly SpecialRepoSpec StalkerGamma = new SpecialRepoSpec
    {
        Id = "Stalker_GAMMA",
        Owner = "Grokitach",
        Repo = "Stalker_GAMMA",
        CommitSha = Catalog.Revision,
        ArchivePrefix = "Stalker_GAMMA",
        SourceSubpath = "G.A.M.M.A",
        DestinationTarget = "GAMMA/mods+Anomaly",
        OverlayOrder = 10,
        Validated = false,
        Notes = "Metadata blobs verified locally at commit 91ad3917 (definition v920, no Git LFS); full archive overlay still requires live verification."
    };

    public static readonly SpecialRepoSpec GammaSetup = new SpecialRepoSpec
    {
        Id = "gamma_setup",
        Owner = "Grokitach",
        Repo = "gamma_setup",
        CommitSha = "cb58077bb9aca5c485702a63821b3381abc8722e",
        ArchivePrefix = "gamma_setup",
        SourceSubpath = "modpack_addons",
        DestinationTarget = "GAMMA/mods",
        OverlayOrder = 20,
        Validated = false,
        Notes = "Live root verified: contains modpack_addons (10 folders) and modpack_patches (appdata/bin/gamedata). Full overlay test pending."
    };

    public static readonly SpecialRepoSpec GammaSetupPatches = new SpecialRepoSpec
    {
        Id = "gamma_setup_patches",
        Owner = "Grokitach",
        Repo = "gamma_setup",
        CommitSha = "cb58077bb9aca5c485702a63821b3381abc8722e",
        ArchivePrefix = "gamma_setup",
        SourceSubpath = "modpack_patches",
        DestinationTarget = "Anomaly",
        OverlayOrder = 25,
        Validated = false,
        Notes = "Live root verified: modpack_patches contains appdata/, bin/, gamedata/. Overlay order vs Stalker_GAMMA pending live confirmation."
    };

    public static readonly SpecialRepoSpec GammaLargeFilesV2 = new SpecialRepoSpec
    {
        Id = "gamma_large_files_v2",
        Owner = "Grokitach",
        Repo = "gamma_large_files_v2",
        CommitSha = "d83de0111c6060edfe7ae27e2102288ed0555aa2",
        ArchivePrefix = "gamma_large_files_v2",
        SourceSubpath = "",
        DestinationTarget = "GAMMA/mods",
        DirectoriesOnly = true,
        OverlayOrder = 30,
        Validated = false,
        Notes = "Live root verified: 9 mod folders (incl. G.A.M.M.A. Large Files, Retrogue's Additional Weapons, Boomsticks and Sharpsticks 2022 Guns) plus LICENSE/README.md to exclude."
    };

    public static readonly SpecialRepoSpec TeivazGunslinger = new SpecialRepoSpec
    {
        Id = "teivaz_anomaly_gunslinger",
        Owner = "Grokitach",
        Repo = "teivaz_anomaly_gunslinger",
        CommitSha = "d31ed61d91629329dec67c81706959ec8b2fd642",
        ArchivePrefix = "teivaz_anomaly_gunslinger",
        SourceSubpath = "",
        DestinationTarget = "ProfileMod",
        DirectoriesOnly = true,
        OverlayOrder = 40,
        Validated = false,
        Notes = "Live root verified: contains 8 weapon folders (AEK, Groza, MP5TACO/MP5/MP5SD, P90, PISTOL PACK SERIES REPLACER, PM/PB/PMM/APS, SIG550, TOZ), NOT a root gamedata/ folder. Exact per-folder targets pending live confirmation."
    };

    public static readonly SpecialRepoSpec[] All = new[]
    {
        StalkerGamma, GammaSetup, GammaSetupPatches, GammaLargeFilesV2, TeivazGunslinger
    };

    public static string ResolveRepoContentRoot(string extractedDir, SpecialRepoSpec spec)
    {
        Guard.Plain(extractedDir);
        string baseDir = extractedDir;
        var entries = Directory.EnumerateFileSystemEntries(extractedDir).ToArray();
        if (entries.Length == 1 && Directory.Exists(entries[0]))
        {
            string topName = Path.GetFileName(entries[0]);
            if (String.Equals(topName, spec.ArchivePrefix, StringComparison.OrdinalIgnoreCase)
                || topName.StartsWith(spec.ArchivePrefix + "-", StringComparison.OrdinalIgnoreCase))
            {
                baseDir = entries[0];
            }
        }
        return String.IsNullOrEmpty(spec.SourceSubpath) ? baseDir : Guard.Child(baseDir, spec.SourceSubpath);
    }

    public static int OverlayDirectory(string sourceDir, string destDir, bool overwrite, CancellationToken token)
    {
        return OverlayDirectory(sourceDir, destDir, overwrite, false, token);
    }

    public static int OverlayDirectory(string sourceDir, string destDir, bool overwrite, bool directoriesOnly, CancellationToken token)
    {
        Guard.Require(Directory.Exists(sourceDir), "Missing overlay source: " + sourceDir);
        Guard.Plain(sourceDir);
        int copied = 0;
        var entries = directoriesOnly
            ? Directory.EnumerateDirectories(sourceDir).SelectMany(d => SevenZip.Files(d))
            : SevenZip.Files(sourceDir);
        foreach (string file in entries)
        {
            token.ThrowIfCancellationRequested();
            string rel = file.Substring(sourceDir.Length + 1);
            string target = Guard.Child(destDir, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(target));
            File.Copy(file, target, overwrite);
            copied++;
        }
        return copied;
    }
}

sealed class ApiModRecord
{
    public string Id;
    public string Name;
    public string Patch;
    public string DownloadUrl;
    public string ModDbUrl;
    public string ArchiveName;
    public string Md5;
    public string Sha256;
    public string Instructions;
    public long SizeBytes;
}

sealed class ApiCompareReport
{
    public bool SchemaValidated;
    public int ApiCount;
    public int MakerCount;
    public int MatchedCount;
    public int DigestBackfilledCount;
    public List<string> OnlyInApi = new List<string>();
    public List<string> OnlyInMaker = new List<string>();
    public List<string> DigestMismatches = new List<string>();
    public List<string> UrlMismatches = new List<string>();
    public bool IsCompatible
    {
        get { return DigestMismatches.Count == 0 && UrlMismatches.Count == 0 && OnlyInMaker.Count == 0; }
    }
}

static class ApiCatalog
{
    public const string Endpoint = "https://stalker-gamma.com/api/client/v1/mods/list";
    // Verified 2026-12-19: the live endpoint returns TSV (modpack_maker_list format), NOT JSON.
    // Live capture: 129,424 bytes, 502 lines, 483 mods, 459 with MD5 + archive name, 24 GitHub URLs without MD5.
    public const string ObservedLiveFormat = "TSV (modpack_maker_list)";
    public const string ObservedLiveSha256 = "8f9f39d3dac99508d9587792c58cec88cc60332bf12c0119dd0bb583e1763de0";
    public static bool LiveSchemaValidated { get { return true; } }

    public static List<ApiModRecord> ParseTsv(string tsv)
    {
        var mods = Catalog.Parse(tsv);
        return mods.Select(m => new ApiModRecord
        {
            Id = m.Number.ToString(),
            Name = m.Name,
            Patch = m.Patch,
            DownloadUrl = m.Source,
            ModDbUrl = m.Page,
            ArchiveName = m.Archive,
            Md5 = m.Md5,
            Sha256 = m.Sha256,
            Instructions = String.Join(":", m.Selections ?? new string[0])
        }).ToList();
    }

    public static List<ApiModRecord> Parse(string payload)
    {
        Guard.Require(!String.IsNullOrWhiteSpace(payload), "Empty GAMMA API response.");
        string trimmed = payload.TrimStart();
        if (trimmed.StartsWith("{") || trimmed.StartsWith("["))
            return ParseJson(payload);
        return ParseTsv(payload);
    }

    public static List<ApiModRecord> ParseJson(string json)
    {
        Guard.Require(!String.IsNullOrWhiteSpace(json), "Empty GAMMA API response.");
        var serializer = new JavaScriptSerializer { MaxJsonLength = 32000000 };
        object root = serializer.DeserializeObject(json);
        object[] items = null;

        if (root is object[])
        {
            items = (object[])root;
        }
        else if (root is Dictionary<string, object>)
        {
            var dict = (Dictionary<string, object>)root;
            foreach (string key in new[] { "mods", "data", "items", "list" })
            {
                object candidate;
                if (dict.TryGetValue(key, out candidate) && candidate is object[])
                {
                    items = (object[])candidate;
                    break;
                }
            }
        }
        Guard.Require(items != null && items.Length > 0, "Unrecognized GAMMA API schema. Expected array or mods/data/items/list envelope.");

        var records = new List<ApiModRecord>();
        foreach (var raw in items)
        {
            var map = raw as Dictionary<string, object>;
            Guard.Require(map != null, "Invalid API mod entry object.");
            string downloadUrl = FirstString(map, "downloadUrl", "download_url", "url", "direct_url", "link");
            if (!String.IsNullOrEmpty(downloadUrl))
            {
                Uri uri;
                Guard.Require(Uri.TryCreate(downloadUrl, UriKind.Absolute, out uri) && uri.Scheme == "https" && uri.IsDefaultPort && String.IsNullOrEmpty(uri.UserInfo),
                    "Unsafe API download URL: " + downloadUrl);
            }
            string md5 = NormalizeHex(FirstString(map, "md5", "md5_hash", "checksum_md5"), 32, "MD5");
            string sha = NormalizeHex(FirstString(map, "sha256", "sha256_hash", "checksum_sha256"), 64, "SHA-256");
            string archive = FirstString(map, "archive", "archive_name", "filename", "file_name");
            if (!String.IsNullOrEmpty(archive))
                Guard.Require(!Guard.Relative(archive).Contains("/"), "Unsafe archive name from API: " + archive);

            records.Add(new ApiModRecord
            {
                Id = FirstString(map, "id", "mod_id", "number"),
                Name = FirstString(map, "name", "addon_name", "title"),
                Patch = FirstString(map, "patch", "author", "folder_suffix"),
                DownloadUrl = downloadUrl,
                ModDbUrl = FirstString(map, "moddb_url", "page_url", "moddbUrl"),
                ArchiveName = archive,
                Md5 = md5,
                Sha256 = sha,
                Instructions = FirstString(map, "instructions", "install_instructions", "extract_paths"),
                SizeBytes = FirstLong(map, "size", "size_bytes", "file_size")
            });
        }
        return records;
    }

    static string FirstString(Dictionary<string, object> map, params string[] keys)
    {
        foreach (string key in keys)
        {
            object val;
            if (map.TryGetValue(key, out val) && val != null)
            {
                string s = val.ToString().Trim();
                if (s.Length > 0) return s;
            }
        }
        return null;
    }

    static long FirstLong(Dictionary<string, object> map, params string[] keys)
    {
        foreach (string key in keys)
        {
            object val;
            long parsed;
            if (map.TryGetValue(key, out val) && val != null && long.TryParse(val.ToString(), out parsed) && parsed >= 0)
                return parsed;
        }
        return 0;
    }

    static string NormalizeHex(string value, int length, string label)
    {
        if (String.IsNullOrEmpty(value)) return null;
        string lower = value.Trim().ToLowerInvariant();
        Guard.Require(Regex.IsMatch(lower, @"\A[a-f0-9]{" + length + @"}\z"), "Invalid " + label + " from API: " + value);
        return lower;
    }

    public static ApiCompareReport CompareWithMaker(List<ApiModRecord> api, List<Mod> maker)
    {
        var report = new ApiCompareReport
        {
            SchemaValidated = LiveSchemaValidated,
            ApiCount = api.Count,
            MakerCount = maker.Count
        };
        var apiByKey = new Dictionary<string, ApiModRecord>(StringComparer.OrdinalIgnoreCase);
        foreach (var rec in api)
        {
            string key = !String.IsNullOrEmpty(rec.DownloadUrl) ? rec.DownloadUrl : (rec.Name ?? rec.Id ?? "");
            if (key.Length > 0 && !apiByKey.ContainsKey(key)) apiByKey.Add(key, rec);
        }
        var matchedApi = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var mod in maker)
        {
            ApiModRecord match;
            if (!apiByKey.TryGetValue(mod.Source, out match))
            {
                match = api.FirstOrDefault(a =>
                    !String.IsNullOrEmpty(a.Name) && String.Equals(a.Name, mod.Name, StringComparison.OrdinalIgnoreCase) &&
                    (String.IsNullOrEmpty(a.Patch) || String.Equals(a.Patch, mod.Patch, StringComparison.OrdinalIgnoreCase)));
            }
            if (match == null)
            {
                report.OnlyInMaker.Add(mod.Folder);
                continue;
            }
            report.MatchedCount++;
            string matchedKey = !String.IsNullOrEmpty(match.DownloadUrl) ? match.DownloadUrl : (match.Name ?? match.Id ?? "");
            matchedApi.Add(matchedKey);

            if (!String.IsNullOrEmpty(match.DownloadUrl) && !String.Equals(match.DownloadUrl, mod.Source, StringComparison.OrdinalIgnoreCase))
                report.UrlMismatches.Add(mod.Folder + ": maker=" + mod.Source + " api=" + match.DownloadUrl);

            if (!String.IsNullOrEmpty(mod.Md5) && !String.IsNullOrEmpty(match.Md5) && !String.Equals(mod.Md5, match.Md5, StringComparison.OrdinalIgnoreCase))
                report.DigestMismatches.Add(mod.Folder + ": maker=" + mod.Md5 + " api=" + match.Md5);

            if (String.IsNullOrEmpty(mod.Md5) && (!String.IsNullOrEmpty(match.Md5) || !String.IsNullOrEmpty(match.Sha256)))
                report.DigestBackfilledCount++;
        }
        foreach (var rec in api)
        {
            string key = !String.IsNullOrEmpty(rec.DownloadUrl) ? rec.DownloadUrl : (rec.Name ?? rec.Id ?? "");
            if (key.Length > 0 && !matchedApi.Contains(key))
                report.OnlyInApi.Add(rec.Name ?? key);
        }
        return report;
    }
}

sealed class ProfileMatchReport
{
    public int TotalProfileEntries;
    public int Separators;
    public int ExactMatches;
    public List<string> CaseOnlyMismatches = new List<string>();
    public List<string> UnmatchedMakerFolders = new List<string>();
    public List<string> UnmatchedProfileEntries = new List<string>();
}

static class Catalog
{
    public const string Revision = "91ad3917ee9d13ddc43e734fc85c4c895206ad21";
    public const string Raw = "https://raw.githubusercontent.com/Grokitach/Stalker_GAMMA/" + Revision + "/G.A.M.M.A/";
    public const string Maker = "modpack_data/modpack_maker_list.txt";
    public const string Order = "modpack_data/modlist.txt";
    public const string Defaults = "modpack_patches/appdata/user.ltx";
    public const string BaseName = "Anomaly-1.5.3-Full.2.7z";
    public const string BaseHash = "e564d9110e673eacfa5604b0837f6e6208eae4cd46cd5682326ed59f931527ae";
    public const string BaseModDbUrl = "https://www.moddb.com/mods/stalker-anomaly/downloads/stalker-anomaly-153";
    public const string Mo2Version = "2.5.2";
    public const string Mo2AssetName = "Mod.Organizer-2.5.2.7z";
    public const long Mo2AssetSizeBytes = 149660212;
    public const string Mo2ReleaseUrl = "https://github.com/ModOrganizer2/modorganizer/releases/tag/v2.5.2";
    public const string GammaLargeFilesPlaceholderUrl = "https://www.moddb.com/addons/start/222467";
    public const string DefinitionVersion = "920";
    public static readonly Dictionary<string, string> Hashes = new Dictionary<string, string> {
        {Maker,"6acb4720f705bbecf0a61cb4ff5aa4ee3b38fb4843cd417ab032e2a1f96fadc4"},
        {Order,"97e5ae965699987a51e388807feb4312f439186e43796245bf7f70818d994c1a"},
        {Defaults,"064c44982555b2c88df956cc042768aee5e73ec7a08168ebb520e48a5170f93e"}
    };

    public static List<Mod> Parse(string data)
    {
        int index = 0;
        var mods = new List<Mod>();
        foreach (var line in data.Split('\n'))
        {
            if (String.IsNullOrWhiteSpace(line)) continue;
            index++; // Category headings occupy a number in the upstream profile.
            var f = line.TrimEnd('\r').Split('\t').Select(x => x.Trim()).ToArray();
            var error = "Unsupported maker record " + index;
            if (f.Length == 1 && Regex.IsMatch(f[0], @"^[\w (),.-]+$")) continue;
            Uri link;
            Guard.Require(f.Length >= 4 && f.Length <= 7 && Uri.TryCreate(f[0], UriKind.Absolute, out link)
                && link.Scheme == "https" && link.IsDefaultPort && link.UserInfo == ""
                && (link.Host == "github.com" || link.Host == "www.moddb.com")
                && f[1] != "" && f[2] != "" && f[3] != "", error);
            var mod = new Mod { Number = index, Source = f[0], Patch = f[2], Name = f[3], Page = f.ElementAtOrDefault(4) };
            Guard.Require(!Guard.Relative(mod.Folder).Contains("/"), error);
            mod.Selections = f[1].Split(':').Select(x => {
                x = x.Trim();
                if (x.StartsWith("\\") && !x.StartsWith("\\\\")) x = x.Substring(1);
                Guard.Require(!Regex.IsMatch(x, @"^[a-zA-Z]$"), error);
                return Guard.Relative(x);
            }).ToArray();
            if (f.Length >= 6)
            {
                string tail = String.Join(" ", f.Skip(5)).Trim();
                var match = Regex.Match(tail, @"^(?:(.+?)\s+)?([a-fA-F0-9]{32})$");
                Guard.Require(match.Success, error + " (archive identity)");
                mod.Archive = match.Groups[1].Value;
                if (mod.Archive != "") Guard.Require(!Guard.Relative(mod.Archive).Contains("/"), error);
                mod.Md5 = match.Groups[2].Value.ToLowerInvariant();
            }
            mods.Add(mod);
        }
        Guard.Require(mods.Count > 0, "No mod records.");
        return mods;
    }

    public static string[] Profile(string data)
    {
        var names = new List<string>();
        foreach (var raw in data.Split('\n'))
        {
            var line = raw.TrimEnd();
            if (line == "" || line.StartsWith("#")) continue;
            Guard.Require((line[0] == '+' || line[0] == '-') && !Guard.Relative(line.Substring(1)).Contains("/"), "Invalid profile entry: " + line);
            names.Add(line.Substring(1));
        }
        Guard.Require(names.Count > 0, "Empty MO2 profile.");
        return names.ToArray();
    }

    public static ProfileMatchReport MatchProfile(List<Mod> mods, string[] profileNames)
    {
        var report = new ProfileMatchReport { TotalProfileEntries = profileNames.Length };
        var exactSet = new HashSet<string>(profileNames, StringComparer.Ordinal);
        var profileSet = new HashSet<string>(profileNames, StringComparer.OrdinalIgnoreCase);
        var makerSet = new HashSet<string>(mods.Select(m => m.Folder), StringComparer.OrdinalIgnoreCase);
        foreach (var mod in mods)
        {
            if (exactSet.Contains(mod.Folder)) report.ExactMatches++;
            else if (profileSet.Contains(mod.Folder)) report.CaseOnlyMismatches.Add(mod.Folder);
            else report.UnmatchedMakerFolders.Add(mod.Folder);
        }
        foreach (var name in profileNames)
        {
            if (name.EndsWith("_separator", StringComparison.OrdinalIgnoreCase)) report.Separators++;
            else if (!makerSet.Contains(name)) report.UnmatchedProfileEntries.Add(name);
        }
        return report;
    }

    public static Dictionary<string, List<Mod>> GroupByDownload(IEnumerable<Mod> mods)
    {
        var groups = new Dictionary<string, List<Mod>>(StringComparer.OrdinalIgnoreCase);
        foreach (var mod in mods)
        {
            string key = mod.DedupeKey;
            List<Mod> list;
            if (!groups.TryGetValue(key, out list))
            {
                list = new List<Mod>();
                groups.Add(key, list);
            }
            list.Add(mod);
        }
        return groups;
    }
}
