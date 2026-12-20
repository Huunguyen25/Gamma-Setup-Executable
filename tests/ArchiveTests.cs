using System;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Threading;
using System.Collections.Generic;

static class ArchiveTests
{
    static readonly CancellationToken none = CancellationToken.None;

    static void Assert(bool ok, string label)
    {
        if (!ok) throw new Exception("ArchiveTests FAILED: " + label);
        Console.WriteLine("PASS " + label);
    }

    static void Reject(Action action, string label)
    {
        try { action(); }
        catch (InvalidDataException) { Console.WriteLine("PASS rejected " + label); return; }
        catch (IOException) { Console.WriteLine("PASS rejected " + label); return; }
        throw new Exception("ArchiveTests did not reject: " + label);
    }

    static string MakeZip(string path, params Tuple<string, string, int>[] entries)
    {
        using (var fs = File.Create(path))
        using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
        {
            foreach (var item in entries)
            {
                var e = zip.CreateEntry(item.Item1);
                if (item.Item3 != 0) e.ExternalAttributes = item.Item3;
                if (item.Item2 != null)
                {
                    using (var sw = new StreamWriter(e.Open(), new UTF8Encoding(false)))
                        sw.Write(item.Item2);
                }
            }
        }
        return Guard.Digest(path, none);
    }

    public static void Run(string root, string sevenZipPath)
    {
        string dir = Directory.CreateDirectory(Path.Combine(root, "archive_tests")).FullName;
        var extractor = new SevenZip(sevenZipPath, null);

        // 1. Valid ZIP extraction + top-level prefix stripping (GitHub commit archive style).
        string validZip = Path.Combine(dir, "repo.zip");
        string validSha = MakeZip(validZip,
            Tuple.Create("Stalker_GAMMA-91ad3917/G.A.M.M.A/modpack_data/info.txt", "hello-gamma", 0));
        string validOut = Path.Combine(dir, "out-valid");
        extractor.Extract(validZip, validSha, validOut, new ArchiveOptions
        {
            ExpandedBudget = 100000,
            StripSingleTopLevel = true,
            ExpectedTopLevel = "Stalker_GAMMA"
        }, none);
        Assert(File.ReadAllText(Path.Combine(validOut, "G.A.M.M.A", "modpack_data", "info.txt")) == "hello-gamma",
            "ZIP extract with GitHub top-level strip");

        // 2. Unexpected top-level prefix rejected.
        string badPrefixOut = Path.Combine(dir, "out-badprefix");
        Reject(() => extractor.Extract(validZip, validSha, badPrefixOut, new ArchiveOptions
        {
            ExpandedBudget = 100000,
            StripSingleTopLevel = true,
            ExpectedTopLevel = "WrongRepo"
        }, none), "ZIP unexpected top-level prefix");

        // 3. Zip-slip traversal rejected.
        string slipZip = Path.Combine(dir, "slip.zip");
        string slipSha = MakeZip(slipZip, Tuple.Create("../escape.txt", "evil", 0));
        Reject(() => extractor.Extract(slipZip, slipSha, Path.Combine(dir, "out-slip"), 10000, none), "ZIP traversal");

        // 4. Case-insensitive duplicate entry rejected.
        string dupZip = Path.Combine(dir, "dup.zip");
        string dupSha = MakeZip(dupZip,
            Tuple.Create("gamedata/A.txt", "one", 0),
            Tuple.Create("gamedata/a.txt", "two", 0));
        Reject(() => extractor.Extract(dupZip, dupSha, Path.Combine(dir, "out-dup"), 10000, none), "ZIP duplicate entry");

        // 5. Unix symlink entry rejected (0120000 << 16).
        string symZip = Path.Combine(dir, "sym.zip");
        string symSha = MakeZip(symZip, Tuple.Create("link.txt", "target", unchecked((int)(0xA000 << 16))));
        Reject(() => extractor.Extract(symZip, symSha, Path.Combine(dir, "out-sym"), 10000, none), "ZIP unix symlink");

        // 6. Windows reparse point bit rejected (0x0400).
        string rpZip = Path.Combine(dir, "reparse.zip");
        string rpSha = MakeZip(rpZip, Tuple.Create("junc/file.txt", "x", 0x0400));
        Reject(() => extractor.Extract(rpZip, rpSha, Path.Combine(dir, "out-rp"), 10000, none), "ZIP windows reparse point");

        // 7. Budget exceeded rejected.
        Reject(() => extractor.Extract(validZip, validSha, Path.Combine(dir, "out-budget"), 3, none), "ZIP size budget");

        // Highly compressible legitimate assets must fit the expanded budget, not a ratio threshold.
        string denseZip = Path.Combine(dir, "dense.zip");
        string denseName = "gamedata/textures/wpn/wpn_addon_crosshair_docter_dynamic.dds";
        string denseData = new string('\0', 2 * 1024 * 1024);
        string denseSha = MakeZip(denseZip, Tuple.Create(denseName, denseData, 0),
            Tuple.Create("gamedata/another.dds", denseData, 0));
        using (var fs = File.OpenRead(denseZip))
        using (var zip = new ZipArchive(fs, ZipArchiveMode.Read))
            Assert(zip.Entries[0].Length > 1048576 && zip.Entries[0].CompressedLength > 0 &&
                zip.Entries[0].Length / zip.Entries[0].CompressedLength > 250, "fixture exceeds old ZIP ratio threshold");
        string denseOut = Path.Combine(dir, "out-dense");
        extractor.Extract(denseZip, denseSha, denseOut, 4L * 1024 * 1024, none);
        Assert(File.ReadAllText(Guard.Child(denseOut, denseName)) == denseData, "high-ratio ZIP texture extracted intact");
        string denseRejected = Path.Combine(dir, "out-dense-budget");
        Reject(() => extractor.Extract(denseZip, denseSha, denseRejected, 3L * 1024 * 1024, none),
            "high-ratio ZIP cumulative expanded budget");
        Assert(!Directory.Exists(denseRejected), "over-budget ZIP produces no output");

        // 8. Wrong SHA-256 rejected.
        Reject(() => extractor.Extract(validZip, new string('f', 64), Path.Combine(dir, "out-sha"), 100000, none), "ZIP bad SHA-256");

        // 9. Multipart & RAR detection without full 7z.exe returns clean actionable error.
        string multi = Path.Combine(dir, "mod.7z.001");
        File.WriteAllBytes(multi, new byte[] { 0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C, 0, 0 });
        Assert(SevenZip.DetectKind(multi) == ArchiveKind.Multipart, "multipart archive detected");
        Reject(() => extractor.Extract(multi, Guard.Digest(multi, none), Path.Combine(dir, "out-multi"), 10000, none),
            "multipart without full 7z.exe");

        string rar = Path.Combine(dir, "mod.rar");
        File.WriteAllBytes(rar, new byte[] { 0x52, 0x61, 0x72, 0x21, 0x1A, 0x07, 0x01, 0x00 });
        Assert(SevenZip.DetectKind(rar) == ArchiveKind.Rar, "RAR magic bytes detected");
        Reject(() => extractor.Extract(rar, Guard.Digest(rar, none), Path.Combine(dir, "out-rar"), 10000, none),
            "RAR without full 7z.exe");

        // 10. 7zr listing compression-ratio bomb check.
        Reject(() => SevenZip.Inspect(new[] {
            "Path = bomb.bin", "Attributes = A", "Encrypted = -", "Size = 500000000", "Packed Size = 1000"
        }, 1000000000L, 100, 250), "7z compression ratio bomb");

        // 11. MD5 helper produces valid 32-char lowercase hex.
        Assert(Guard.Md5Digest(validZip, none).Length == 32, "MD5 compatibility digest format");

        // 12. Extracting .7z into a non-existent nested parent directory creates it automatically.
        string nestedSrcDir = Directory.CreateDirectory(Path.Combine(dir, "nested_src")).FullName;
        File.WriteAllText(Path.Combine(nestedSrcDir, "ok.txt"), "hello");
        File.WriteAllBytes(Path.Combine(nestedSrcDir, "empty.txt"), new byte[0]);
        Directory.CreateDirectory(Path.Combine(nestedSrcDir, "empty folder"));
        string nested7z = Path.Combine(dir, "nested.7z");
        using (var proc = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(sevenZipPath, "a -t7z -bd -bso0 \"" + nested7z + "\" .") { WorkingDirectory = nestedSrcDir, UseShellExecute = false }))
        {
            proc.WaitForExit();
            if (proc.ExitCode != 0) throw new Exception("nested 7z pack failed");
        }
        string nestedOut = Path.Combine(dir, "missing_parent", "deep", "out");
        string renamed=Path.Combine(dir,"nested.zip");
        File.Move(nested7z,renamed);
        extractor.Extract(renamed, Guard.Digest(renamed, none), nestedOut, 10000, none);
        Assert(File.ReadAllText(Path.Combine(nestedOut, "ok.txt")) == "hello", "7z extract creates missing parent working directory");
        Assert(File.Exists(Path.Combine(nestedOut,"empty.txt")) && Directory.Exists(Path.Combine(nestedOut,"empty folder")),
            "7z payload in ZIP-named cache preserves empty files and directories");
    }
}
