using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Collections.Generic;

static class ConfigAndRepairTests
{
    static readonly CancellationToken none = CancellationToken.None;

    static void Assert(bool ok, string label)
    {
        if (!ok) throw new Exception("ConfigAndRepairTests FAILED: " + label);
        Console.WriteLine("PASS " + label);
    }

    public static void Run(string root)
    {
        string dir = Directory.CreateDirectory(Path.Combine(root, "config_repair")).FullName;
        string backupDir = Path.Combine(dir, "backups");

        // 1. UserLtx: missing -> restores official defaults.
        string official = "// Official GAMMA defaults\r\nrenderer renderer_r4\r\nrs_v_sync on\r\nsnd_volume_eff 0.8\r\nbind forward kW\r\n";
        string missingPath = Path.Combine(dir, "missing_user.ltx");
        var missingRes = UserLtx.MergeWithOfficialDefaults(missingPath, official, backupDir, false);
        Assert(missingRes.RestoredFromMissing && missingRes.MergedContent == official, "user.ltx missing restores defaults");

        // 2. UserLtx: existing valid -> backs up and preserves user settings + adds new default + preserves user-only key.
        string existingPath = Path.Combine(dir, "user.ltx");
        File.WriteAllText(existingPath, "rs_v_sync off\r\nbind forward kE\r\ncustom_user_opt 42\r\n");
        var mergeRes = UserLtx.MergeWithOfficialDefaults(existingPath, official, backupDir, false);
        Assert(File.Exists(mergeRes.BackupPath) &&
               mergeRes.PreservedCount == 2 &&
               mergeRes.AddedDefaultCount == 2 &&
               mergeRes.RemovedUnknownCount == 1 &&
               mergeRes.MergedContent.Contains("rs_v_sync off") &&
               mergeRes.MergedContent.Contains("snd_volume_eff 0.8") &&
               mergeRes.MergedContent.Contains("bind forward kE") &&
               mergeRes.MergedContent.Contains("custom_user_opt 42"),
               "user.ltx merge preserves prefs, adds defaults, keeps backup");

        // 3. UserLtx: corrupt file refuses silent overwrite unless reset confirmed.
        string corruptPath = Path.Combine(dir, "corrupt.ltx");
        File.WriteAllBytes(corruptPath, new byte[] { 0, 1, 2, 3, 255 });
        bool refused = false;
        try { UserLtx.MergeWithOfficialDefaults(corruptPath, official, backupDir, false); }
        catch (InvalidDataException) { refused = true; }
        Assert(refused, "corrupt user.ltx refuses silent reset");
        var resetRes = UserLtx.MergeWithOfficialDefaults(corruptPath, official, backupDir, true);
        Assert(resetRes.ResetFromCorrupt && File.Exists(resetRes.BackupPath), "corrupt user.ltx reset after confirmation keeps backup");

        // 4. McmBackup backup and restore.
        string fakeInstall = Path.Combine(dir, "inst");
        string axr = Guard.Child(fakeInstall, "Anomaly/appdata/axr_options.ltx");
        Directory.CreateDirectory(Path.GetDirectoryName(axr));
        File.WriteAllText(axr, "mcm_opt=1");
        var saved = McmBackup.BackupUserState(fakeInstall, backupDir, none);
        Assert(saved.Contains("Anomaly/appdata/axr_options.ltx"), "MCM backup captures axr_options.ltx");
        File.WriteAllText(axr, "changed");
        string latestStamp = Directory.GetDirectories(backupDir, "settings-*").First();
        McmBackup.RestoreUserState(latestStamp, fakeInstall, none);
        Assert(File.ReadAllText(axr) == "mcm_opt=1", "MCM restore recovers original settings");

        // 5. Patch-aware IntegrityReport using tools/checksums.md5.
        string repairRoot = Path.Combine(dir, "repair_inst");
        string stockFile = Guard.Child(repairRoot, "Anomaly/db/stock.txt");
        string patchedFile = Guard.Child(repairRoot, "Anomaly/db/patched.txt");
        string missingPatch = Guard.Child(repairRoot, "Anomaly/db/missing.txt");
        string corruptMod = Guard.Child(repairRoot, "GAMMA/mods/1- A/file.txt");
        string userSave = Guard.Child(repairRoot, "Anomaly/appdata/savedgames/s1.scop");
        string shaderFile = Guard.Child(repairRoot, "Anomaly/appdata/shaders_cache/c1.bin");
        string extraFile = Guard.Child(repairRoot, "Anomaly/extra_user_note.txt");
        string checksums = Guard.Child(repairRoot, "Anomaly/tools/checksums.md5");

        foreach (var p in new[] { stockFile, patchedFile, missingPatch, corruptMod, userSave, shaderFile, extraFile, checksums })
            Directory.CreateDirectory(Path.GetDirectoryName(p));

        File.WriteAllText(stockFile, "stock-content");
        File.WriteAllText(patchedFile, "gamma-replacement");
        File.WriteAllText(missingPatch, "needed-patch");
        File.WriteAllText(corruptMod, "good-mod");
        File.WriteAllText(userSave, "my-save");
        File.WriteAllText(shaderFile, "cached-shader");
        File.WriteAllText(extraFile, "custom-note");

        string stockMd5 = Guard.Md5Digest(stockFile, none);
        string wrongMd5ForPatched = new string('1', 32);
        File.WriteAllText(checksums, stockMd5 + " *db/stock.txt\r\n" + wrongMd5ForPatched + " *db/patched.txt\r\n");

        var receipt = new Receipt
        {
            Schema = 1,
            Destination = Path.GetFullPath(repairRoot),
            Inventory = new Dictionary<string, string>
            {
                { "Anomaly/db/stock.txt", Guard.Digest(stockFile, none) },
                { "Anomaly/db/patched.txt", Guard.Digest(patchedFile, none) },
                { "Anomaly/db/missing.txt", Guard.Digest(missingPatch, none) },
                { "GAMMA/mods/1- A/file.txt", Guard.Digest(corruptMod, none) }
            }
        };
        File.WriteAllText(Path.Combine(repairRoot, "install.json"), "{}");

        // Now simulate missing patch + corrupt mod.
        string goodPatchBackup = Path.Combine(dir, "good_missing_patch.txt");
        string goodModBackup = Path.Combine(dir, "good_mod.txt");
        File.Copy(missingPatch, goodPatchBackup);
        File.Copy(corruptMod, goodModBackup);
        File.Delete(missingPatch);
        File.WriteAllText(corruptMod, "CORRUPTED");

        var report = RepairService.InspectPatchAware(repairRoot, receipt, none);
        Assert(report.StockValidCount == 1 &&
               report.GammaReplacementCount == 1 &&
               report.MissingCount == 1 &&
               report.CorruptCount == 1 &&
               report.UserOwnedCount == 1 &&
               report.ExtraUnknownCount >= 1,
               "patch-aware integrity classifies stock/gamma/missing/corrupt/user/extra accurately");

        // 6. Targeted repair restores only missing/corrupt files and preserves user saves & extra files.
        var sources = new Dictionary<string, string>
        {
            { "Anomaly/db/missing.txt", goodPatchBackup },
            { "GAMMA/mods/1- A/file.txt", goodModBackup }
        };
        var rplan = RepairService.BuildRepairPlan(report, sources);
        Assert(rplan.CanApplyFully && rplan.FilesToRestore.Count == 2, "repair plan resolves sources");
        RepairService.ApplyRepair(repairRoot, rplan, sources, receipt.Inventory, backupDir, none);
        var after = RepairService.InspectPatchAware(repairRoot, receipt, none);
        Assert(after.IsClean && File.ReadAllText(userSave) == "my-save" && File.ReadAllText(extraFile) == "custom-note",
            "targeted repair restores cleanly without touching user data");

        // 7. Shader cache cleanup requires confirmation.
        var sp = RepairService.PreviewShaderCacheCleanup(repairRoot);
        Assert(sp.Paths.Count == 1, "shader cache preview finds cached shader");
        bool cleanupRefused = false;
        try { RepairService.ApplyCleanup(sp, false); } catch (InvalidDataException) { cleanupRefused = true; }
        Assert(cleanupRefused, "shader cleanup refuses unconfirmed deletion");
        Assert(RepairService.ApplyCleanup(sp, true) == 1 && !File.Exists(shaderFile) && File.Exists(userSave),
            "shader cleanup removes only shader cache after confirmation");
    }
}
