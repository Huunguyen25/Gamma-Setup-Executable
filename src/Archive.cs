using System;
using System.IO;
using System.IO.Compression;
using System.Diagnostics;
using System.Text;
using System.Linq;
using System.Collections.Generic;
using System.Threading;
using System.Text.RegularExpressions;

enum ArchiveKind
{
    SevenZip,
    Zip,
    Rar,
    Multipart,
    Unknown
}

sealed class ArchiveOptions
{
    public long ExpandedBudget;
    public bool StripSingleTopLevel;
    public string ExpectedTopLevel;
    public Func<string,string> ProjectPath { get; set; }
    public string ExpectedMd5 { get; set; }
    public int MaxEntries = 300000;
    public long MaxCompressionRatio = 250;
}

sealed class SevenZip
{
    readonly string tool;
    readonly string fullTool;
    public string ToolPath { get { return tool; } }
    public bool HasFullExtractor { get { return fullTool != null && File.Exists(fullTool); } }

    public SevenZip(string path) : this(path, FindFullSevenZip()) { }

    public SevenZip(string path, string fullSevenZipPath)
    {
        tool = Path.GetFullPath(path);
        fullTool = String.IsNullOrEmpty(fullSevenZipPath) ? null : Path.GetFullPath(fullSevenZipPath);
    }

    static string FindFullSevenZip()
    {
        foreach (var candidate in new[] {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "7-Zip", "7z.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "7-Zip", "7z.exe")
        })
        {
            if (File.Exists(candidate))
            {
                try { Guard.Plain(candidate); return candidate; }
                catch { }
            }
        }
        return null;
    }

    public static ArchiveKind DetectKind(string path)
    {
        string name = Path.GetFileName(path) ?? "";
        if (Regex.IsMatch(name, @"\.(7z|zip|tar)\.\d{3}$|\.z\d{2}$|\.r\d{2}$|\.part\d+\.rar$", RegexOptions.IgnoreCase))
            return ArchiveKind.Multipart;

        if (File.Exists(path))
        {
            byte[] header = new byte[8];
            int read = 0;
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                read = fs.Read(header, 0, header.Length);
            if (read >= 6 && header[0] == 0x37 && header[1] == 0x7A && header[2] == 0xBC && header[3] == 0xAF && header[4] == 0x27 && header[5] == 0x1C)
                return ArchiveKind.SevenZip;
            if (read >= 4 && header[0] == 0x50 && header[1] == 0x4B && (header[2] == 0x03 || header[2] == 0x05 || header[2] == 0x07))
                return ArchiveKind.Zip;
            if (read >= 7 && header[0] == 0x52 && header[1] == 0x61 && header[2] == 0x72 && header[3] == 0x21 && header[4] == 0x1A && header[5] == 0x07)
                return ArchiveKind.Rar;
        }

        string ext = Path.GetExtension(name).ToLowerInvariant();
        if (ext == ".7z") return ArchiveKind.SevenZip;
        if (ext == ".zip") return ArchiveKind.Zip;
        if (ext == ".rar") return ArchiveKind.Rar;
        return ArchiveKind.Unknown;
    }

    void Run(string exe, string args, string working, CancellationToken token, Action<string> output)
    {
        token.ThrowIfCancellationRequested();
        var start = new ProcessStartInfo(exe, args)
        {
            WorkingDirectory = working,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            StandardOutputEncoding = Encoding.UTF8
        };
        using (var p = Process.Start(start))
        {
            p.StandardInput.Close();
            Action stop = () => { try { if (!p.HasExited) p.Kill(); } catch (InvalidOperationException) { } };
            using (token.Register(stop))
            {
                try
                {
                    string line;
                    while ((line = p.StandardOutput.ReadLine()) != null) output(line);
                    p.WaitForExit();
                    token.ThrowIfCancellationRequested();
                    Guard.Require(p.ExitCode == 0, Path.GetFileName(exe) + " failed (" + p.ExitCode + "). Check archive integrity and available disk space.");
                }
                finally { stop(); p.WaitForExit(); }
            }
        }
    }

    internal static Dictionary<string, long> Inspect(IEnumerable<string> lines, long budget)
    {
        return Inspect(lines, budget, 300000, 250);
    }

    internal static Dictionary<string, long> Inspect(IEnumerable<string> lines, long budget, int maxEntries, long maxRatio)
    {
        var entries = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        var row = new Dictionary<string, string>();
        foreach (var line in lines.Concat(new[] { "" }))
        {
            if (line != "")
            {
                int pos = line.IndexOf(" = ", StringComparison.Ordinal);
                Guard.Require(pos > 0, "Malformed archive listing.");
                var key = line.Substring(0, pos);
                Guard.Require(!row.ContainsKey(key) && !key.Contains("Link") && key != "Alternate Stream", "Unsupported archive metadata: " + key);
                row.Add(key, line.Substring(pos + 3));
                continue;
            }
            if (row.Count == 0) continue;
            string rawPath = null;
            string attr = null;
            string enc = null;
            string sizeStr = null;
            Guard.Require(row.TryGetValue("Path", out rawPath) &&
                row.TryGetValue("Attributes", out attr) &&
                row.TryGetValue("Encrypted", out enc) &&
                row.TryGetValue("Size", out sizeStr),
                "Incomplete archive listing entry.");
            string path = Guard.Relative(rawPath);
            long size = 0;
            Guard.Require(!entries.ContainsKey(path) && entries.Count < maxEntries &&
                !Regex.IsMatch(attr.Trim(), @"^[^ ]*L|^[lbcps][rwxstST-]{9}$| [^d-]") && enc == "-" &&
                long.TryParse(sizeStr, out size) && size >= 0 && size <= budget,
                "Unsafe, oversized or duplicate archive entry: " + path);
            string packedStr;
            long packed;
            if (size > 1048576 && row.TryGetValue("Packed Size", out packedStr) && long.TryParse(packedStr, out packed) && packed > 0)
            {
                Guard.Require(size / packed <= maxRatio, "Suspicious compression ratio in archive entry: " + path);
            }
            budget -= size;
            // Directory metadata differs between 7z/RAR writers (DOS flags, Unix mode,
            // or an explicit Folder flag). A zero-byte regular file is still a file.
            string folderFlag, antiFlag;
            row.TryGetValue("Folder", out folderFlag);
            row.TryGetValue("Anti", out antiFlag);
            string[] attributes = attr.Trim().Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            bool dir = folderFlag == "+" || (attributes.Length > 0 &&
                (attributes[0].Contains("D") || Regex.IsMatch(attributes[0], @"^d[rwxstST-]{9}$"))) ||
                attributes.Skip(1).Any(a => Regex.IsMatch(a, @"^d[rwxstST-]{9}$"));
            Guard.Require(!dir || size == 0, "Invalid directory size: " + path);
            Guard.Require(antiFlag != "+" || size == 0, "Invalid archive deletion marker: " + path);
            // Anti entries are 7z deletion markers, not files. Extraction is into an empty
            // private directory; still validate their names and reject collisions.
            entries.Add(path, antiFlag == "+" ? -2 : dir ? -1 : size);
            row.Clear();
        }
        Guard.Require(entries.Count > 0, "Empty archive.");
        return entries;
    }

    public static IEnumerable<string> Files(string dir)
    {
        Guard.Plain(dir);
        foreach (var path in Directory.EnumerateFileSystemEntries(dir))
        {
            Guard.Plain(path);
            if (Directory.Exists(path)) { foreach (var child in Files(path)) yield return child; }
            else yield return path;
        }
    }

    public void Extract(string source, string hash, string dest, long budget, CancellationToken token)
    {
        Extract(source, hash, dest, new ArchiveOptions { ExpandedBudget = budget }, token);
    }

    public void Extract(string source, string hash, string dest, ArchiveOptions options, CancellationToken token)
    {
        Guard.Require(options != null && options.ExpandedBudget > 0, "Invalid extraction options.");
        source = Path.GetFullPath(source);
        Guard.Plain(source);
        Guard.Require(!Directory.Exists(dest) && !source.Contains("\""), "Invalid archive or destination.");
        var kind = DetectKind(source);

        if (kind == ArchiveKind.Zip)
        {
            ExtractZip(source, hash, dest, options, token);
            return;
        }

        if (kind == ArchiveKind.Rar || kind == ArchiveKind.Multipart)
        {
            if (kind == ArchiveKind.Multipart)
            {
                Guard.Require(HasFullExtractor, "Multipart archive requires full 7-Zip (7z.exe) installed locally or manual extraction. Bundled 7zr.exe supports .7z only.");
                Guard.Require(String.IsNullOrEmpty(options.ExpectedTopLevel), "Multipart extraction requires validated archive map.");
            }
            else
            {
                Guard.Require(HasFullExtractor, "RAR archive requires full 7-Zip (7z.exe) installed locally or manual extraction. Bundled 7zr.exe supports .7z only.");
            }
            ExtractWithSevenZip(fullTool, kind == ArchiveKind.Rar ? "-trar" : "", source, hash, dest, options, token);
            return;
        }

        Guard.Require(kind == ArchiveKind.SevenZip, "Unsupported archive format: " + Path.GetFileName(source));
        ExtractWithSevenZip(tool, "-t7z", source, hash, dest, options, token);
    }

    void ExtractWithSevenZip(string exe, string typeArg, string source, string hash, string dest, ArchiveOptions options, CancellationToken token)
    {
        using (var input = File.Open(source, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Guard.Require(Guard.Hash(input, token) == hash, "SHA-256 mismatch: " + Path.GetFileName(source));
            if (!String.IsNullOrEmpty(options.ExpectedMd5))
                Guard.Require(Guard.Md5Digest(source, token).Equals(options.ExpectedMd5, StringComparison.OrdinalIgnoreCase),
                    "MD5 compatibility mismatch: " + Path.GetFileName(source));
            var listing = new List<string>();
            string workParent = Path.GetDirectoryName(Path.GetFullPath(dest));
            Guard.Require(!String.IsNullOrEmpty(workParent), "Invalid extraction destination.");
            Directory.CreateDirectory(workParent);
            string typePart = String.IsNullOrEmpty(typeArg) ? "" : " " + typeArg;
            string cmdArgs = typePart + " -sccUTF-8 -- \"" + source + "\"";
            Run(exe, "l -ba -slt" + cmdArgs, workParent, token, line =>
            {
                Guard.Require(listing.Count < 4000000 && line.Length < 4096, "Archive listing too large.");
                listing.Add(line);
            });
            var expected = Inspect(listing, options.ExpandedBudget, options.MaxEntries, options.MaxCompressionRatio);
            var listedParents = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var path in expected.Keys)
            {
                Guard.Child(dest, path);
                int slash=path.LastIndexOf('/');
                while(slash>0) { listedParents.Add(path.Substring(0,slash)); slash=path.LastIndexOf('/',slash-1); }
            }
            foreach(var entry in expected)
                Guard.Require(entry.Value != -2 || !listedParents.Contains(entry.Key),
                    "Archive deletion marker overlaps payload: " + entry.Key);
            string extractRoot = options.StripSingleTopLevel || !String.IsNullOrEmpty(options.ExpectedTopLevel)
                ? dest + ".raw-" + Guid.NewGuid().ToString("N")
                : dest;
            Directory.CreateDirectory(extractRoot);
            try
            {
                Run(exe, "x -aos -y -bb0" + cmdArgs, extractRoot, token, line => { });
                foreach (var file in Files(extractRoot))
                {
                    token.ThrowIfCancellationRequested();
                    var key = file.Substring(extractRoot.Length + 1).Replace('\\', '/');
                    long length;
                    Guard.Require(expected.TryGetValue(key, out length) && new FileInfo(file).Length == length, "Archive contents changed: " + key);
                    expected.Remove(key);
                }
                // Some writers omit directory attributes, but a listed zero-byte
                // parent with listed descendants is demonstrably a directory, not a missing file.
                var missing = expected.Where(e => e.Value >= 0 &&
                    !(e.Value == 0 && Directory.Exists(Guard.Child(extractRoot,e.Key)) &&
                      listedParents.Contains(e.Key))).Select(e => e.Key).ToArray();
                Guard.Require(missing.Length == 0, "Incomplete extraction (" + missing.Length +
                    " missing files): " + String.Join("; ", missing.Take(4)));
                if (extractRoot != dest)
                    PromoteStrippedTopLevel(extractRoot, dest, options.ExpectedTopLevel, token);
            }
            catch
            {
                if (extractRoot != dest && Directory.Exists(extractRoot))
                {
                    try { Directory.Delete(extractRoot, true); } catch { }
                }
                throw;
            }
        }
    }

    void ExtractZip(string source, string hash, string dest, ArchiveOptions options, CancellationToken token)
    {
        long budget = options.ExpandedBudget;
        using (var input = File.Open(source, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Guard.Require(Guard.Hash(input, token) == hash, "SHA-256 mismatch: " + Path.GetFileName(source));
            if (!String.IsNullOrEmpty(options.ExpectedMd5))
                Guard.Require(Guard.Md5Digest(source, token).Equals(options.ExpectedMd5, StringComparison.OrdinalIgnoreCase),
                    "MD5 compatibility mismatch: " + Path.GetFileName(source));
            input.Position = 0;
            using (var zip = new ZipArchive(input, ZipArchiveMode.Read, true))
            {
                Guard.Require(zip.Entries.Count > 0 && zip.Entries.Count <= options.MaxEntries, "Empty or oversized ZIP archive.");
                // Validate every original name before mapping. Never materialize GitHub's
                // repo-SHA wrapper or append a second GUID to the extraction directory.
                string wrapper = null;
                bool strip = options.StripSingleTopLevel || !String.IsNullOrEmpty(options.ExpectedTopLevel);
                var outputs = new Dictionary<ZipArchiveEntry,string>();
                long outputBytes = 0;
                var mapped = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var seen = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
                foreach (var entry in zip.Entries)
                {
                    token.ThrowIfCancellationRequested();
                    string raw = entry.FullName.Replace('\\', '/');
                    bool isDir = raw.EndsWith("/");
                    string trimmed = isDir ? raw.TrimEnd('/') : raw;
                    if (trimmed.Length == 0) continue;
                    string safe = Guard.Relative(trimmed);
                    Guard.Require(!seen.ContainsKey(safe), "Duplicate archive entry: " + safe);

                    // Check Windows reparse point bit (0x0400) and Unix file type bits (high 16 bits).
                    int extAttr = entry.ExternalAttributes;
                    Guard.Require((extAttr & 0x0400) == 0, "Windows reparse point entry refused: " + safe);
                    int unixMode = (extAttr >> 16) & 0xFFFF;
                    int unixType = unixMode & 0xF000;
                    if (unixType != 0)
                        Guard.Require(unixType == 0x8000 || unixType == 0x4000, "Unsupported special/symlink ZIP entry refused: " + safe);

                    Guard.Require(entry.Length >= 0 && entry.Length <= budget, "Oversized ZIP entry: " + safe);
                    // DDS textures and other valid game assets can compress well beyond 250:1.
                    // Managed ZIP extraction enforces the total expanded budget here and checks
                    // actual bytes before every write below; a ratio alone cannot identify a bomb.
                    budget -= entry.Length;
                    seen.Add(safe, isDir ? -1 : entry.Length);
                    if (strip)
                    {
                        int slash = safe.IndexOf('/');
                        var top = slash < 0 ? safe : safe.Substring(0, slash);
                        if (wrapper == null) wrapper = top;
                        var expected = options.ExpectedTopLevel;
                        Guard.Require(wrapper == top && (slash >= 0 || isDir) &&
                            (String.IsNullOrEmpty(expected) || top.Equals(expected, StringComparison.OrdinalIgnoreCase) ||
                             top.StartsWith(expected + "-", StringComparison.OrdinalIgnoreCase)),
                            "Unexpected ZIP root: " + top + ". Expected " + expected);
                        if (slash < 0) continue;
                        safe = safe.Substring(slash + 1);
                    }
                    if (options.ProjectPath != null) safe = options.ProjectPath(safe);
                    if (safe == null) continue;
                    var output = Guard.Child(dest, safe);
                    Guard.Require(mapped.Add(output), "Duplicate output: " + safe);
                    outputs.Add(entry, output);
                    if (!isDir) outputBytes += entry.Length;
                }
                Guard.Require(outputs.Count > 0, "No matching content in ZIP archive.");
                // Check the destination volume, not the archive's volume (the cache may be separate).
                var drive = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(dest)));
                Guard.Require(outputBytes <= drive.AvailableFreeSpace,
                    "Not enough free space on " + drive.Name + " to extract " + Path.GetFileName(source) +
                    ". Free up space on that drive and resume.");
                Directory.CreateDirectory(dest);
                try
                {
                    var buffer = new byte[131072];
                    foreach (var pair in outputs)
                    {
                        token.ThrowIfCancellationRequested();
                        var entry = pair.Key;
                        var target = pair.Value;
                        bool isDir = entry.FullName.EndsWith("/") || entry.FullName.EndsWith("\\");
                        if (isDir)
                        {
                            Directory.CreateDirectory(target);
                            continue;
                        }
                        Directory.CreateDirectory(Path.GetDirectoryName(target));
                        long written = 0;
                        using (var es = entry.Open())
                        using (var fs = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                        {
                            int n;
                            while ((n = es.Read(buffer, 0, buffer.Length)) > 0)
                            {
                                token.ThrowIfCancellationRequested();
                                written += n;
                                Guard.Require(written <= entry.Length, "ZIP entry exceeded declared size: " + entry.FullName);
                                fs.Write(buffer, 0, n);
                            }
                        }
                        Guard.Require(written == entry.Length, "ZIP entry shorter than declared size: " + entry.FullName);
                    }
                }
                catch
                {
                    try { Directory.Delete(dest, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                    throw;
                }
            }
        }
    }

    static void PromoteStrippedTopLevel(string rawRoot, string dest, string expectedTopLevel, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var topEntries = Directory.EnumerateFileSystemEntries(rawRoot).ToArray();
        if (topEntries.Length == 1 && Directory.Exists(topEntries[0]))
        {
            string topName = Path.GetFileName(topEntries[0]);
            if (!String.IsNullOrEmpty(expectedTopLevel))
            {
                bool matches = String.Equals(topName, expectedTopLevel, StringComparison.OrdinalIgnoreCase)
                    || topName.StartsWith(expectedTopLevel + "-", StringComparison.OrdinalIgnoreCase);
                Guard.Require(matches, "Unexpected archive root folder '" + topName + "'; expected '" + expectedTopLevel + "'.");
            }
            Directory.Move(topEntries[0], dest);
            Directory.Delete(rawRoot, false);
        }
        else if (String.IsNullOrEmpty(expectedTopLevel))
        {
            Directory.Move(rawRoot, dest);
        }
        else
        {
            // Direct root layout (already stripped, e.g. offline fixtures).
            Directory.Move(rawRoot, dest);
        }
    }
}
