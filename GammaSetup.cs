using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Drawing;
using System.Windows.Forms;
using System.Reflection;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

static class Install
{
    public static List<string> Missing()
    {
        var list = new List<string>();
        if (!Equals(Microsoft.Win32.Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\NET Framework Setup\NDP\v3.5", "Install", 0), 1))
            list.Add(".NET Framework 3.5");
        if (!File.Exists(Path.Combine(Environment.SystemDirectory, "d3dx9_43.dll")) || !File.Exists(Path.Combine(Environment.SystemDirectory, "d3dx11_43.dll")))
            list.Add("DirectX legacy runtime");
        if (!Equals(Microsoft.Win32.Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\VisualStudio\14.0\VC\Runtimes\x64", "Installed", 0), 1))
            list.Add("Visual C++ x64");
        return list;
    }
    public static void CheckDrive(string path)
    {
        try
        {
            using (var query = new System.Management.ManagementObjectSearcher(@"root\Microsoft\Windows\Storage", "SELECT BusType FROM MSFT_Disk WHERE Number = " + DiskNumber(path)))
            using (var rows = query.Get())
                foreach (System.Management.ManagementBaseObject device in rows)
                    if (Convert.ToInt32(device["BusType"]) == 7)
                        throw new IOException("Choose an internal drive instead of USB storage.");
        }
        catch (System.Management.ManagementException) { }
        catch (UnauthorizedAccessException) { }
        catch (System.Runtime.InteropServices.COMException) { }
    }
    static int DiskNumber(string path)
    {
        using (var q = new System.Management.ManagementObjectSearcher(@"root\Microsoft\Windows\Storage", "SELECT DiskNumber FROM MSFT_Partition WHERE DriveLetter = " + (int)Char.ToUpperInvariant(path[0])))
        using (var rows = q.Get())
            foreach (System.Management.ManagementBaseObject row in rows)
                return Convert.ToInt32(row["DiskNumber"]);
        return -1;
    }
    public static string Validate(string path)
    {
        path = path.Trim();
        if (!Regex.IsMatch(path, @"^[a-zA-Z]:\\") || path.Substring(2).Contains(":"))
            throw new Exception("Choose a local drive and folder.");
        string root = Path.GetFullPath(path);
        var disk = new DriveInfo(Path.GetPathRoot(root));
        if (!disk.IsReady || disk.DriveType != DriveType.Fixed)
            throw new Exception("Use a fixed internal drive.");
        var tail = root.Substring(3);
        Guard.Require(tail.TrimEnd((char)92).Length > 0, "Select a subfolder instead of a drive root.");
        Guard.Relative(tail.TrimEnd((char)92));
        if (Regex.IsMatch(tail, @"^(Users|Documents and Settings|Windows|Program Files( \(x86\))?|ProgramData|OneDrive)(\\|$)", RegexOptions.IgnoreCase) ||
           Regex.IsMatch(tail, @"(^|\\)OneDrive[^\\]*(\\|$)", RegexOptions.IgnoreCase))
            throw new Exception("Choose a folder outside user, system and OneDrive directories.");
        if (root.Length > 120)
            throw new Exception("Use a shorter path for deeply nested mods.");
        for (var d = new DirectoryInfo(root); d != null; d = d.Parent)
            if (d.Exists && d.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new Exception("Choose a folder without junctions or symbolic links.");
        return root;
    }
}

static class Boot
{
    [STAThread]
    static void Main()
    {
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
        Application.Run(new Wizard());
    }
}

class Wizard : Form
{
    public static readonly Color Bg = Color.FromArgb(20, 25, 26), Gold = Color.FromArgb(245, 191, 77), Card = Color.FromArgb(33, 40, 41), Muted = Color.FromArgb(171, 186, 184), Mint = Color.FromArgb(136, 214, 173);
    readonly Panel body = new Panel { Location = new Point(38, 122), Size = new Size(694, 355) };
    readonly TextBox path = new TextBox { Text = @"C:\Games", BackColor = Card, ForeColor = Color.White, BorderStyle = BorderStyle.None, Font = new Font("Segoe UI", 12) };
    readonly Button back, next;
    readonly Label step;
    readonly List<string> recentLogs = new List<string>();
    string root, customCacheDir, archive;
    int page;
    CacheMode cacheMode = CacheMode.Standard;
    CancellationTokenSource stop;
    readonly CheckBox offline = new CheckBox { Text = "Offline • Cached/local only", ForeColor = Color.White };

    public Wizard()
    {
        Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        Text = "GAMMA Setup";
        AutoScaleMode = AutoScaleMode.None;
        ClientSize = new Size(770, 565);
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Bg;
        ForeColor = Color.White;
        Font = new Font("Segoe UI", 10);
        DoubleBuffered = true;
        LabelAt(this, "G A M M A", 85, 24, 250, 31, 17, Color.White, true);
        LabelAt(this, "UNOFFICIAL  /  INDEPENDENT SETUP", 87, 56, 330, 19, 8, Muted, true);
        step = LabelAt(this, "", 414, 33, 316, 32, 10, Gold, true);
        step.TextAlign = ContentAlignment.MiddleRight;
        Controls.Add(body);
        LabelAt(this, "Experimental   •   Live install pending validation", 38, 499, 340, 40, 9, Muted);
        back = ButtonAt(this, "Cancel", 386, 496, 112, 46, () =>
        {
            if (stop != null) { stop.Cancel(); back.Enabled = false; }
            else if (page == 1 || page == 3) LocationPage();
            else Close();
        });
        next = ButtonAt(this, "Continue", 512, 496, 220, 46, async () =>
        {
            try { await Advance(); }
            catch (Exception ex) { Log("ERROR: " + ex.Message); Info(ex.Message); }
        }, true);

        path.TextChanged += (o, e) => UpdatePath();
        FormClosing += (o, e) => { if (stop != null) { e.Cancel = true; stop.Cancel(); } };
        LocationPage();
    }

    void Log(string message)
    {
        lock (recentLogs)
        {
            if (recentLogs.Count >= 500) recentLogs.RemoveAt(0);
            recentLogs.Add(DateTime.UtcNow.ToString("HH:mm:ss") + " " + message);
        }
    }

    string ActiveCacheDir(string installRoot)
    {
        return String.IsNullOrEmpty(customCacheDir) ? Path.Combine(installRoot, ".gamma-cache") : customCacheDir;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var g = e.Graphics;
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        using (var brush = new SolidBrush(Gold))
        {
            for (int i = 0; i < 3; i++)
                g.FillPie(brush, 36, 29, 38, 38, 30 + i * 120, 60);
            using (var hole = new SolidBrush(Bg))
                g.FillEllipse(hole, 48, 41, 14, 14);
            g.FillEllipse(brush, 51, 44, 8, 8);
            g.FillRectangle(brush, 38, 95, Math.Min(3, page == 3 ? 2 : page + 1) * 231, 3);
        }
        using (var pen = new Pen(Card, 2))
        {
            g.DrawLine(pen, 38 + Math.Min(3, page == 3 ? 2 : page + 1) * 231, 96, 732, 96);
            g.DrawLine(pen, 38, 478, 732, 478);
        }
    }

    static T Put<T>(Control parent, T c, int x, int y, int w, int h) where T : Control
    {
        parent.Controls.Add(c);
        c.SetBounds(x, y, w, h);
        return c;
    }

    static Label LabelAt(Control parent, string text, int x, int y, int w, int h, int size, Color color, bool bold = false) =>
      Put(parent, new Label { Text = text, ForeColor = color, BackColor = Color.Transparent, UseMnemonic = false, Font = new Font("Segoe UI", size, bold ? FontStyle.Bold : FontStyle.Regular), AutoEllipsis = true }, x, y, w, h);

    static Button ButtonAt(Control parent, string title, int x, int y, int w, int h, Action click, bool gold = false)
    {
        var b = Put(parent, new Button
        {
            Text = title,
            BackColor = gold ? Gold : Color.FromArgb(51, 61, 62),
            ForeColor = gold ? Bg : Color.White,
            FlatStyle = FlatStyle.Flat,
            Cursor = Cursors.Hand,
            Font = new Font("Segoe UI", 10, FontStyle.Bold),
            UseVisualStyleBackColor = false
        }, x, y, w, h);
        b.FlatAppearance.BorderSize = 0;
        b.Click += (o, e) => { try { click(); } catch (Exception ex) { MessageBox.Show(ex.Message, "GAMMA Setup"); } };
        return b;
    }

    void Info(string s) => MessageBox.Show(this, s, "GAMMA Setup", MessageBoxButtons.OK, MessageBoxIcon.Information);

    void StartPage(int n, string name, string title, string action)
    {
        body.Controls.Clear();
        page = n;
        step.Text = "0" + (n == 3 ? 2 : n + 1) + "    /    " + name;
        next.Text = action;
        back.Text = (n == 1 || n == 3) ? "Back" : n == 2 ? "Stop" : "Close";
        back.Enabled = true;
        next.Enabled = true;
        Invalidate();
        LabelAt(body, title, 0, 0, 690, 44, 21, Color.White, true);
    }

    Label preview;
    void LocationPage()
    {
        StartPage(0, "LOCATION", "Choose an install folder", "Check sources   →");
        LabelAt(body, "Independent installer pipeline. Review sources, verify integrity, or manage maintenance.", 1, 48, 690, 34, 10, Muted);
        var box = Put(body, new Panel { BackColor = Card }, 2, 86, 555, 46);
        Put(box, path, 14, 11, 526, 26);
        ButtonAt(body, "Browse…", 568, 86, 124, 46, () =>
        {
            using (var dialog = new FolderBrowserDialog { Description = "Choose a parent folder for Anomaly and GAMMA", SelectedPath = path.Text })
                if (dialog.ShowDialog(this) == DialogResult.OK)
                    path.Text = dialog.SelectedPath;
        });
        preview = LabelAt(body, "", 3, 142, 688, 72, 10, Mint);
        UpdatePath();

        ButtonAt(body, "Local Anomaly…", 3, 218, 152, 36, () =>
        {
            using (var dialog = new OpenFileDialog { Filter = "Anomaly archive|*.7z" })
                if (dialog.ShowDialog(this) == DialogResult.OK) { archive = dialog.FileName; LocationPage(); }
        });
        LabelAt(body, archive == null ? "Optional • Select 1.5.3 .7z" : Path.GetFileName(archive), 165, 226, 230, 26, 9, Muted);

        ButtonAt(body, "Cache folder…", 405, 218, 134, 36, () =>
        {
            using (var dialog = new FolderBrowserDialog { Description = "Optional separate download cache folder" })
                if (dialog.ShowDialog(this) == DialogResult.OK) { customCacheDir = dialog.SelectedPath; UpdatePath(); }
        });
        ButtonAt(body, cacheMode == CacheMode.Standard ? "Mode: Standard" : "Mode: Minimal", 548, 218, 144, 36, () =>
        {
            cacheMode = cacheMode == CacheMode.Standard ? CacheMode.Minimal : CacheMode.Standard;
            LocationPage();
        });

        Put(body, offline, 4, 268, 250, 32);

        ButtonAt(body, "Verify", 3, 308, 165, 38, async () =>
        {
            try { await Run(true); } catch (Exception e) { Info(e.Message); }
        });
        ButtonAt(body, "Maintenance…", 180, 308, 165, 38, () => MaintenancePage());
        ButtonAt(body, "Export logs", 357, 308, 155, 38, () => ExportLogs());

        string playReason;
        bool canPlay = Mo2Launcher.CanLaunch(TryValidatePath(), out playReason);
        var playBtn = ButtonAt(body, "Play (MO2)", 524, 308, 168, 38, () =>
        {
            string target = Install.Validate(path.Text);
            Mo2Launcher.LaunchPortable(target);
        }, canPlay);
        playBtn.Enabled = canPlay;
    }

    string TryValidatePath()
    {
        try { return Install.Validate(path.Text); }
        catch { return null; }
    }

    void UpdatePath()
    {
        try
        {
            var dir = Install.Validate(path.Text);
            string cacheDir = ActiveCacheDir(dir);
            var est = StoragePreflight.Evaluate(
                dir, cacheDir, cacheMode,
                StoragePreflight.EstimatedAnomalyDownloadBytes,
                StoragePreflight.EstimatedAnomalyExpandedBytes,
                StoragePreflight.EstimatedGammaModsDownloadBytes,
                StoragePreflight.EstimatedGammaModsExpandedBytes,
                StoragePreflight.EstimatedPeakStagingBufferBytes);
            preview.ForeColor = est.Passed ? Mint : Gold;
            string volText = String.Join("  |  ", est.Volumes.Select(v => v.VolumeRoot + " " + StoragePreflight.FormatBytes(v.AvailableBytes) + " free / " + StoragePreflight.FormatBytes(v.RequiredPeakBytes) + " peak"));
            preview.Text = Path.Combine(dir, "Anomaly") + "\r\n" + Path.Combine(dir, "GAMMA") + "\r\n" +
                volText + "   •   Cache: " + (String.IsNullOrEmpty(customCacheDir) ? ".gamma-cache" : customCacheDir);
        }
        catch (Exception e) { preview.ForeColor = Gold; preview.Text = e.Message; }
    }

    void MaintenancePage()
    {
        string target = TryValidatePath();
        StartPage(3, "MAINTENANCE", "Maintenance & troubleshooting", "Back to home");
        LabelAt(body, "Safe diagnostics, cache pruning, shader cleanup, and settings backups. No automatic deletions occur without confirmation.", 2, 48, 686, 40, 10, Muted);

        ButtonAt(body, "Shader cache cleanup", 2, 102, 220, 42, () =>
        {
            string dir = Install.Validate(path.Text);
            var previewInfo = RepairService.PreviewShaderCacheCleanup(dir);
            if (previewInfo.Paths.Count == 0) { Info("No shader cache files found under Anomaly/appdata/shaders_cache."); return; }
            var ans = MessageBox.Show(this,
                "Remove " + previewInfo.Paths.Count + " shader cache files (" + StoragePreflight.FormatBytes(previewInfo.TotalBytes) + ")?\r\nSaves, settings, and custom ReShade files are untouched.",
                "Confirm shader cache cleanup", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
            if (ans == DialogResult.Yes)
            {
                int n = RepairService.ApplyCleanup(previewInfo, true);
                Log("Removed " + n + " shader cache files.");
                Info("Removed " + n + " shader cache files.");
            }
        });

        ButtonAt(body, "Prune unused cache", 236, 102, 220, 42, () =>
        {
            string dir = Install.Validate(path.Text);
            string cdir = ActiveCacheDir(dir);
            if (!Directory.Exists(cdir)) { Info("No cache folder found at " + cdir); return; }
            var cache = new Cache(cdir, null);
            var pinned = Cache.CollectProtectedHashes(dir, cdir);
            var plan = cache.PreviewPrune(pinned);
            if (plan.Candidates.Count == 0) { Info("No unreferenced installer cache files can be pruned.\r\nProtected/skipped: " + plan.SkippedProtected.Count); return; }
            var ans = MessageBox.Show(this,
                "Prune " + plan.Candidates.Count + " unreferenced installer cache entries (" + StoragePreflight.FormatBytes(plan.ReclaimableBytes) + ")?\r\nActive receipts, journals, offline bundles, user-supplied, and partial files are preserved.",
                "Confirm cache prune", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
            if (ans == DialogResult.Yes)
            {
                int n = cache.ApplyPrune(plan, true);
                Log("Pruned " + n + " cache entries.");
                Info("Pruned " + n + " unreferenced cache entries.");
            }
        });

        ButtonAt(body, "Backup user settings", 470, 102, 220, 42, () =>
        {
            string dir = Install.Validate(path.Text);
            string backupDir = Path.Combine(ActiveCacheDir(dir), "backups");
            var saved = McmBackup.BackupUserState(dir, backupDir, CancellationToken.None);
            Log("Backed up " + saved.Count + " user settings files.");
            Info(saved.Count == 0 ? "No user settings files found to back up." : "Backed up " + saved.Count + " files to:\r\n" + backupDir);
        });

        ButtonAt(body, "Check journal state", 2, 162, 220, 42, () =>
        {
            string dir = Install.Validate(path.Text);
            string jp = Path.Combine(ActiveCacheDir(dir), "install-journal.json");
            if (!File.Exists(jp)) jp = InstallJournal.DefaultPath(dir);
            if (!File.Exists(jp)) { Info("No interrupted installation journal found."); return; }
            var j = InstallJournal.Load(jp);
            int downgraded = j.ReconcileWithDisk(CancellationToken.None);
            j.Save(jp);
            Info("Journal revision: " + j.Revision + "\r\nItems: " + j.Items.Count + "\r\nPending/incomplete: " + j.PendingOrFailed().Count + "\r\nReconciled entries: " + downgraded);
        });

        ButtonAt(body, "Export diagnostics", 236, 162, 220, 42, () => ExportLogs());

        ButtonAt(body, "Check live readiness", 470, 162, 220, 42, () =>
        {
            bool hasFull7z = new SevenZip(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "7zr.exe")).HasFullExtractor;
            var r = ManifestResolver.EvaluateLiveReadiness(null, null, ApiCatalog.LiveSchemaValidated, false, hasFull7z);
            Info("Live one-click install status: " + (r.CanRunLiveInstall ? "Ready" : "Blocked") +
                "\r\nAPI format: " + ApiCatalog.ObservedLiveFormat +
                "\r\nFull 7z.exe (RAR support): " + (hasFull7z ? "detected" : "missing") +
                "\r\n\r\n- " + String.Join("\r\n- ", r.Blockers));
        });

        ButtonAt(body, "Preview / Repair", 2, 218, 220, 40, () => PreviewAndRepair());

        ButtonAt(body, "ReShade cleanup", 236, 218, 220, 40, () =>
        {
            string dir = Install.Validate(path.Text);
            var previewInfo = RepairService.PreviewReShadeCleanup(dir);
            if (previewInfo.Paths.Count == 0) { Info("No known obsolete ReShade files found in Anomaly/bin."); return; }
            var ans = MessageBox.Show(this,
                "Remove " + previewInfo.Paths.Count + " standard ReShade file(s) (" + StoragePreflight.FormatBytes(previewInfo.TotalBytes) + ")?\r\n" +
                String.Join("\r\n", previewInfo.Paths.Select(p => Path.GetFileName(p))) + "\r\nCustom shaders/presets are untouched.",
                "Confirm ReShade cleanup", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
            if (ans == DialogResult.Yes)
            {
                int n = RepairService.ApplyCleanup(previewInfo, true);
                Log("Removed " + n + " ReShade file(s).");
                Info("Removed " + n + " ReShade file(s).");
            }
        });

        ButtonAt(body, "Import offline bundle", 470, 218, 220, 40, () =>
        {
            string dir = Install.Validate(path.Text);
            using (var dialog = new FolderBrowserDialog { Description = "Select exported offline bundle folder (contains bundle.json)" })
            {
                if (dialog.ShowDialog(this) != DialogResult.OK) return;
                var report = UpdaterService.ImportOfflineBundle(dialog.SelectedPath, ActiveCacheDir(dir), CancellationToken.None);
                Log("Offline bundle import: " + report.ImportedCount + " imported, " + report.MissingArchives.Count + " missing.");
                Info("Imported: " + report.ImportedCount + "\r\nAlready cached: " + report.AlreadyCachedCount +
                    "\r\nMissing: " + report.MissingArchives.Count + "\r\nCorrupt: " + report.CorruptArchives.Count +
                    (report.MissingArchives.Count == 0 ? "" : "\r\n\r\nMissing:\r\n- " + String.Join("\r\n- ", report.MissingArchives.Take(6))));
            }
        });

        ButtonAt(body, "Saved profiles", 2, 266, 220, 38, () =>
        {
            string dir = TryValidatePath();
            string regPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GammaSetup", "profiles.json");
            var reg = InstallProfileRegistry.Load(regPath);
            if (reg.Profiles.Count == 0)
            {
                if (dir != null)
                {
                    var ans = MessageBox.Show(this, "No saved install profiles yet. Register this folder as 'Default'?\r\n" + dir,
                        "Register install profile", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
                    if (ans == DialogResult.Yes)
                    {
                        reg.AddOrUpdate(new InstallProfileEntry { Name = "Default", Channel = "Custom", InstallRoot = dir, CacheDir = ActiveCacheDir(dir), CacheMode = cacheMode, LastRevision = Catalog.Revision });
                        reg.Save(regPath);
                        Info("Saved profile 'Default' -> " + dir);
                    }
                }
                else Info("No saved install profiles yet.");
                return;
            }
            var summary = String.Join("\r\n", reg.Profiles.Select(p => "- " + p.Name + " [" + p.Channel + "]: " + p.InstallRoot));
            var mo2 = dir != null ? InstallProfileRegistry.ListMo2Profiles(dir) : new List<string>();
            Info("Saved profiles:\r\n" + summary + (mo2.Count == 0 ? "" : "\r\n\r\nMO2 profiles here: " + String.Join(", ", mo2)));
        });

        ButtonAt(body, "Restore backup", 236, 266, 220, 38, () =>
        {
            string dir = Install.Validate(path.Text);
            string backupRoot = Path.Combine(ActiveCacheDir(dir), "backups");
            if (!Directory.Exists(backupRoot)) { Info("No backups folder found yet."); return; }
            var stamps = Directory.GetDirectories(backupRoot, "settings-*").OrderByDescending(d => d).ToArray();
            if (stamps.Length == 0) { Info("No settings backups found in " + backupRoot); return; }
            string latest = stamps[0];
            var ans = MessageBox.Show(this, "Restore latest settings backup?\r\n" + Path.GetFileName(latest),
                "Confirm settings restore", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
            if (ans == DialogResult.Yes)
            {
                int n = McmBackup.RestoreUserState(latest, dir, CancellationToken.None);
                Log("Restored " + n + " settings file(s) from " + Path.GetFileName(latest));
                Info("Restored " + n + " settings file(s).");
            }
        });

        LabelAt(body, "Live install remains gated until MO2 v2.5.2 SHA-256, special repo overlays, 24 GitHub digests, unmatched profile entries, and .rar extraction support are verified on Windows.",
            470, 266, 220, 74, 8, Gold);
        if (target != null)
            LabelAt(body, "Active path: " + target + "\r\nCache: " + ActiveCacheDir(target), 2, 314, 456, 36, 9, Muted);
    }

    void PreviewAndRepair()
    {
        string dir = Install.Validate(path.Text);
        if (!File.Exists(Path.Combine(dir, "install.json")))
        {
            Info("No independent installer receipt (install.json) found. Existing folders are left untouched.");
            return;
        }
        var receipt = InstallJob.LoadReceipt(dir);
        var report = RepairService.InspectPatchAware(dir, receipt, CancellationToken.None);
        if (report.IsClean)
        {
            Info("Installation is clean.\r\nStock valid: " + report.StockValidCount + " | GAMMA replacements: " + report.GammaReplacementCount + "\r\nUser-owned (preserved): " + report.UserOwnedCount);
            return;
        }
        // Build restore source map only from verified files already present in a local repair folder if supplied.
        var restoreSources = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var rplan = RepairService.BuildRepairPlan(report, restoreSources);
        if (!rplan.CanApplyFully)
        {
            Info("Discrepancies detected: " + report.MissingCount + " missing, " + report.CorruptCount + " corrupt.\r\n" +
                "Targeted repair needs verified source files for " + rplan.MissingSourceProvenance.Count + " item(s):\r\n- " +
                String.Join("\r\n- ", rplan.MissingSourceProvenance.Take(6)) +
                "\r\n\r\nUser saves, settings, and extra files remain untouched.");
            return;
        }
        var confirm = MessageBox.Show(this,
            "Restore " + rplan.FilesToRestore.Count + " verified file(s)?\r\nBackups are created automatically and " + rplan.PreservedUserFiles.Count + " user-owned file(s) are preserved.",
            "Confirm targeted repair", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
        if (confirm == DialogResult.Yes)
        {
            RepairService.ApplyRepair(dir, rplan, restoreSources, receipt.Inventory, Path.Combine(ActiveCacheDir(dir), "backups"), CancellationToken.None);
            Log("Applied targeted repair for " + rplan.FilesToRestore.Count + " file(s).");
            Info("Targeted repair completed.");
        }
    }

    void ExportLogs()
    {
        string dir = TryValidatePath() ?? Path.GetTempPath();
        string outDir = Path.Combine(ActiveCacheDir(dir), "logs");
        string[] snapshot;
        lock (recentLogs) snapshot = recentLogs.ToArray();
        string file = DiagnosticsLog.ExportBundle(outDir, dir, snapshot);
        Info("Redacted diagnostics saved to:\r\n" + file);
    }

    Task Advance()
    {
        if (page == 1 || page == 3) { LocationPage(); return Task.CompletedTask; }
        return Run(false);
    }

    async Task Run(bool verify)
    {
        if (stop != null) return;
        root = Install.Validate(path.Text);
        string cacheDir = ActiveCacheDir(root);
        bool localOnly = offline.Checked;
        StartPage(2, "CHECKS", verify ? "Verifying managed files" : "Reviewing pinned sources", "Checking…");
        next.Enabled = false;
        var status = LabelAt(body, "Checking the destination…", 3, 76, 680, 160, 11, Mint);
        var bar = Put(body, new ProgressBar { Style = ProgressBarStyle.Marquee, MarqueeAnimationSpeed = 25 }, 3, 252, 680, 16);
        stop = new CancellationTokenSource();
        var token = stop.Token;
        IProgress<string> progress = new Progress<string>(s => { Log(s); if (body.Controls.Contains(status)) status.Text = s; });
        try
        {
            string result = await Task.Run(async () =>
            {
                Install.CheckDrive(root);
                if (verify)
                {
                    if (!File.Exists(Path.Combine(root, "install.json")))
                        throw new Exception("No independent installer receipt here. Existing folders have been left alone.");
                    var report = InstallJob.VerifyDetailed(root, token);
                    return report.IsClean
                        ? "All inventoried files match.\r\nStock valid: " + report.StockValidCount + "  |  GAMMA replacements: " + report.GammaReplacementCount +
                          "\r\nUser-owned (preserved): " + report.UserOwnedCount + "  |  Extra/unknown: " + report.ExtraUnknownCount
                        : "Discrepancies found: " + report.MissingCount + " missing, " + report.CorruptCount + " corrupt\r\n" +
                          String.Join("\r\n", report.Findings.Where(f => f.Status == FileStatusKind.Missing || f.Status == FileStatusKind.Corrupt)
                              .Take(6).Select(f => f.Status + ": " + f.RelativePath));
                }
                foreach (string name in new[] { "Anomaly", "GAMMA", "install.json" })
                    if (Directory.Exists(Path.Combine(root, name)) || File.Exists(Path.Combine(root, name)))
                        throw new Exception("Existing data found. Choose a new folder or verify a managed installation.");
                Directory.CreateDirectory(root);
                var candidate = archive ?? Path.Combine(root, Catalog.BaseName);
                var missing = Install.Missing();
                var audit = await Review.Run(root, cacheDir, cacheMode, archive != null || File.Exists(candidate) ? candidate : null, localOnly, token, progress.Report);
                return audit + (missing.Count == 0 ? "" : "\r\nUnconfirmed runtimes: " + String.Join(", ", missing));
            });
            StartPage(1, "RESULTS", verify ? "Verification report" : "Installation blocked pending validation", "Choose folder");
            LabelAt(body, result, 3, 62, 685, 222, 11, Color.White);
            ButtonAt(body, "Open folder", 4, 294, 174, 41, () => Process.Start(new ProcessStartInfo(root) { UseShellExecute = true }));
            ButtonAt(body, "Export logs", 190, 294, 174, 41, () => ExportLogs());
            if (verify)
                ButtonAt(body, "Preview repair", 376, 294, 174, 41, () => PreviewAndRepair());
            string playReason;
            if (!verify && Mo2Launcher.CanLaunch(root, out playReason))
                ButtonAt(body, "Play (MO2)", 376, 294, 174, 41, () => Mo2Launcher.LaunchPortable(root), true);
        }
        catch (OperationCanceledException) { LocationPage(); if (!token.IsCancellationRequested) Info("Source timed out. Retry or use local metadata."); }
        catch { LocationPage(); throw; }
        finally { stop.Dispose(); stop = null; }
    }
}
