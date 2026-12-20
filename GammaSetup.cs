using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Drawing;
using System.Windows.Forms;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using System.Collections.Generic;
using System.Text.RegularExpressions;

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
    public static string ResolveLocation(string input)
    {
        string raw=(input??"").Trim().Replace('/','\\');
        if(Regex.IsMatch(raw,@"^[a-zA-Z]:$")) raw+="\\";
        if(!Regex.IsMatch(raw,@"^[a-zA-Z]:\\") || raw.Substring(2).Contains(":"))
            throw new IOException("Choose a local drive or folder.");
        return Validate(LiveSupport.ChooseRoot(raw));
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
        Standard.Boot.Run();
    }
}

class Wizard : Form
{
    public static readonly Color Bg = Color.FromArgb(20, 25, 26), Gold = Color.FromArgb(245, 191, 77), Card = Color.FromArgb(33, 40, 41), Muted = Color.FromArgb(171, 186, 184), Mint = Color.FromArgb(136, 214, 173);
    readonly Panel body = new Panel { Location = new Point(38, 122), Size = new Size(694, 355) };
    readonly TextBox path = new TextBox { Text = Path.Combine(@"C:\Games",LiveSupport.ParentFolder), BackColor = Card, ForeColor = Color.White, BorderStyle = BorderStyle.None, Font = new Font("Segoe UI", 12) };
    readonly Button back, next;
    readonly Label step;
    readonly List<string> recentLogs = new List<string>();
    public string SelectedLocation { get { return TryValidatePath(); } }
    string root, archive;
    readonly Dictionary<string,string> selectedFiles=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
    int page; // 0=Home, 1=Results, 2=Progress, 3=Maintenance
    bool showAdvanced;
    CacheMode cacheMode = CacheMode.Standard;
    CancellationTokenSource stop;
    readonly CheckBox offline = new CheckBox { Text = "Offline source check only", ForeColor = Color.White };

    public Wizard(string initialPath=null)
    {
        if(!String.IsNullOrWhiteSpace(initialPath))
            try {path.Text=Install.ResolveLocation(initialPath);} catch {}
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
        LabelAt(this, "UNOFFICIAL  /  PLUG & PLAY SETUP", 87, 56, 330, 19, 8, Muted, true);
        step = LabelAt(this, "", 414, 33, 316, 32, 10, Gold, true);
        step.TextAlign = ContentAlignment.MiddleRight;
        Controls.Add(body);
        LabelAt(this, "Advanced independent installer  •  Beta", 38, 499, 340, 40, 9, Muted);
        back = ButtonAt(this, "← Standard", 386, 496, 112, 46, () =>
        {
            if (stop != null) { stop.Cancel(); back.Enabled = false; }
            else if (page == 1 || page == 3) LocationPage();
            else Close();
        });
        next = ButtonAt(this, "Install G.A.M.M.A.   →", 512, 496, 220, 46, async () =>
        {
            try { await Advance(); }
            catch (Exception ex) { Log("ERROR: " + ex.Message); Info(ex.Message); }
        }, true);

        path.TextChanged += (o, e) => { selectedFiles.Clear(); UpdatePath(); };
        path.Validated += (o,e) => { try { path.Text=Install.ResolveLocation(path.Text); } catch { } };
        FormClosing += (o, e) => { if (stop != null) { e.Cancel = true; stop.Cancel(); } };
        LocationPage();
    }

    void Log(string message)
    {
        lock (recentLogs)
        {
            if (recentLogs.Count >= DiagnosticsLog.MaxEvents) recentLogs.RemoveAt(0);
            recentLogs.Add(DateTime.UtcNow.ToString("HH:mm:ss") + " " + message);
        }
    }

    string ActiveCacheDir(string installRoot)
    {
        return LiveSupport.CacheDir(installRoot);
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
            int barStage = page == 0 ? 1 : (page == 2 ? 2 : 3);
            g.FillRectangle(brush, 38, 95, barStage * 231, 3);
        }
        using (var pen = new Pen(Card, 2))
        {
            int barStage = page == 0 ? 1 : (page == 2 ? 2 : 3);
            g.DrawLine(pen, 38 + barStage * 231, 96, 732, 96);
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
        step.Text = "0" + (n == 3 ? 2 : n == 1 ? 3 : n == 2 ? 2 : 1) + "    /    " + name;
        next.Text = action;
        back.Text = (n == 1 || n == 3) ? "Back" : n == 2 ? "Stop" : "← Standard";
        back.Enabled = true;
        next.Enabled = true;
        Invalidate();
        LabelAt(body, title, 0, 0, 690, 44, 21, Color.White, true);
    }

    Label preview;
    Label detectedHint;
    void LocationPage()
    {
        StartPage(0, "ADVANCED", "Advanced independent installation", "Install G.A.M.M.A.   →");
        LabelAt(body, "Choose a drive or folder. Setup creates STALKER with Anomaly, GAMMA and its cache.", 1, 48, 690, 40, 11, Muted);

        var box = Put(body, new Panel { BackColor = Card }, 2, 98, 555, 48);
        Put(box, path, 14, 12, 526, 26);
        ButtonAt(body, "Browse…", 568, 98, 124, 48, () =>
        {
            using (var dialog = new FolderBrowserDialog { Description = "Choose a parent for STALKER or select your previous install folder to resume", SelectedPath = path.Text })
                if (dialog.ShowDialog(this) == DialogResult.OK)
                    path.Text = LiveSupport.ChooseRoot(dialog.SelectedPath);
        });

        preview = LabelAt(body, "", 3, 153, 688, 64, 10, Mint);
        detectedHint = LabelAt(body, "", 3, 217, 688, 28, 9, Muted);
        UpdatePath();

        // Single clean toggle button for everything advanced!
        ButtonAt(body, showAdvanced ? "Advanced ▴" : "Advanced ▾", 3, 246, 138, 36, () =>
        {
            showAdvanced = !showAdvanced;
            LocationPage();
        });

        string playReason;
        bool canPlay = Mo2Launcher.CanLaunch(TryValidatePath(), out playReason);
        if (canPlay)
        {
            ButtonAt(body, "Play G.A.M.M.A.", 152, 246, 180, 36, () =>
            {
                Mo2Launcher.LaunchPortable(Install.ResolveLocation(path.Text));
            }, true);
        }

        if (showAdvanced)
        {
            var adv = Put(body, new Panel { BackColor = Color.FromArgb(26, 32, 33) }, 2, 290, 690, 62);
            ButtonAt(adv, "Anomaly .7z…", 6, 12, 114, 36, () =>
            {
                using (var dialog = new OpenFileDialog { Filter = "Anomaly archive|*.7z" })
                    if (dialog.ShowDialog(this) == DialogResult.OK) { archive = dialog.FileName; LocationPage(); }
            });
            ButtonAt(adv, "Open cache", 126, 12, 198, 36, () =>
            {
                string folder=ActiveCacheDir(Install.ResolveLocation(path.Text));
                if(Directory.Exists(folder)) Process.Start(new ProcessStartInfo(folder){UseShellExecute=true});
                else Info("The cache is created when setup starts. It stores downloaded files for retries.");
            });
            ButtonAt(adv, "Sources", 330, 12, 112, 36, async () =>
            {
                try { await RunReview(false); } catch (Exception e) { Info(e.Message); }
            });
            ButtonAt(adv, "Verify", 448, 12, 86, 36, async () =>
            {
                try { await RunReview(true); } catch (Exception e) { Info(e.Message); }
            });
            ButtonAt(adv, "Maintenance…", 540, 12, 144, 36, () => MaintenancePage());
        }
    }

    string TryValidatePath()
    {
        try { return Install.ResolveLocation(path.Text); }
        catch { return null; }
    }

    void UpdatePath()
    {
        if (preview == null) return;
        try
        {
            var dir = Install.ResolveLocation(path.Text);
            var disk = new DriveInfo(Path.GetPathRoot(dir));
            string free = StoragePreflight.FormatBytes(disk.AvailableFreeSpace);
            preview.ForeColor = disk.AvailableFreeSpace >= 120L * 1024 * 1024 * 1024 ? Mint : Gold;
            bool resume=LiveSupport.InProgress(dir);
            bool complete=LiveSupport.Complete(dir);
            next.Text=complete ? "Open MO2" : resume ? "Resume setup   →" : "Install G.A.M.M.A.   →";
            preview.Text = "Install root: " + dir + "   •   " + free + " free" +
                "\r\nAnomaly  +  GAMMA  +  .gamma-cache\r\nCache: " + ActiveCacheDir(dir);
            next.Enabled=true;
            try { StandardSetup.RequireIndependentRoot(dir); }
            catch(Exception ex) { preview.ForeColor=Gold;preview.Text="Install root: "+dir+"\r\n"+ex.Message;next.Enabled=false; }
            if (detectedHint != null)
            {
                string foundAnomaly = LiveInstaller.TryFindLocalAnomaly(dir, ActiveCacheDir(dir), archive);
                bool has7z = new SevenZip(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "7zr.exe")).HasFullExtractor;
                var notes = new List<string>();
                if (resume) notes.Add("Existing files detected. Keep this location to resume.");
                if(!String.Equals(Path.GetFileName(dir),LiveSupport.ParentFolder,StringComparison.OrdinalIgnoreCase))
                    notes.Add("Existing legacy root (not renamed).");
                else if (foundAnomaly != null) notes.Add("✓ Found " + Path.GetFileName(foundAnomaly) + " (will reuse it)");
                if (!has7z) notes.Add("RAR files may need 7-Zip.");
                detectedHint.ForeColor = foundAnomaly != null ? Mint : Muted;
                detectedHint.Text = String.Join("   •   ", notes);
            }
        }
        catch (Exception e)
        {
            preview.ForeColor = Gold;
            preview.Text = e.Message;
            next.Enabled=false;
            if (detectedHint != null) detectedHint.Text = "";
        }
    }

    void MaintenancePage()
    {
        string target = TryValidatePath();
        StartPage(3, "ADVANCED", "Maintenance & troubleshooting", "Back to setup");
        LabelAt(body, "Optional tools for repairs, backups, offline bundles, and diagnostics. Nothing is deleted without confirmation.", 2, 46, 686, 36, 10, Muted);

        ButtonAt(body, "Preview / Repair", 2, 92, 220, 40, () => PreviewAndRepair());
        ButtonAt(body, "Shader cache cleanup", 236, 92, 220, 40, () =>
        {
            string dir = Install.ResolveLocation(path.Text);
            var previewInfo = RepairService.PreviewShaderCacheCleanup(dir);
            if (previewInfo.Paths.Count == 0) { Info("No shader cache files found."); return; }
            if (MessageBox.Show(this, "Remove " + previewInfo.Paths.Count + " shader cache files (" + StoragePreflight.FormatBytes(previewInfo.TotalBytes) + ")?",
                "Confirm shader cleanup", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
                Info("Removed " + RepairService.ApplyCleanup(previewInfo, true) + " shader cache file(s).");
        });
        ButtonAt(body, "ReShade cleanup", 470, 92, 220, 40, () =>
        {
            string dir = Install.ResolveLocation(path.Text);
            var previewInfo = RepairService.PreviewReShadeCleanup(dir);
            if (previewInfo.Paths.Count == 0) { Info("No known obsolete ReShade files found in Anomaly/bin."); return; }
            if (MessageBox.Show(this, "Remove " + previewInfo.Paths.Count + " standard ReShade file(s)? Custom presets stay untouched.",
                "Confirm ReShade cleanup", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
                Info("Removed " + RepairService.ApplyCleanup(previewInfo, true) + " ReShade file(s).");
        });

        ButtonAt(body, "Backup settings", 2, 144, 220, 40, () =>
        {
            string dir = Install.ResolveLocation(path.Text);
            string backupDir = Path.Combine(ActiveCacheDir(dir), "backups");
            var saved = McmBackup.BackupUserState(dir, backupDir, CancellationToken.None);
            Info(saved.Count == 0 ? "No user settings files found to back up." : "Backed up " + saved.Count + " file(s) to:\r\n" + backupDir);
        });
        ButtonAt(body, "Restore backup", 236, 144, 220, 40, () =>
        {
            string dir = Install.ResolveLocation(path.Text);
            string backupRoot = Path.Combine(ActiveCacheDir(dir), "backups");
            if (!Directory.Exists(backupRoot)) { Info("No backups found yet."); return; }
            var stamps = Directory.GetDirectories(backupRoot, "settings-*").OrderByDescending(d => d).ToArray();
            if (stamps.Length == 0) { Info("No settings backups found."); return; }
            if (MessageBox.Show(this, "Restore latest backup (" + Path.GetFileName(stamps[0]) + ")?",
                "Confirm restore", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
                Info("Restored " + McmBackup.RestoreUserState(stamps[0], dir, CancellationToken.None) + " file(s).");
        });
        ButtonAt(body, "Prune unused cache", 470, 144, 220, 40, () =>
        {
            string dir = Install.ResolveLocation(path.Text);
            string cdir = ActiveCacheDir(dir);
            if (!Directory.Exists(cdir)) { Info("No cache folder found."); return; }
            var cache = new Cache(cdir, null);
            var plan = cache.PreviewPrune(Cache.CollectProtectedHashes(dir, cdir));
            if (plan.Candidates.Count == 0) { Info("Nothing unused to prune."); return; }
            if (MessageBox.Show(this, "Remove " + plan.Candidates.Count + " unused cache files (" + StoragePreflight.FormatBytes(plan.ReclaimableBytes) + ")?",
                "Confirm prune", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
                Info("Pruned " + cache.ApplyPrune(plan, true) + " unused file(s).");
        });

        ButtonAt(body, "Import offline bundle", 2, 196, 220, 40, () =>
        {
            string dir = Install.ResolveLocation(path.Text);
            using (var dialog = new FolderBrowserDialog { Description = "Select offline bundle folder (contains bundle.json)" })
            {
                if (dialog.ShowDialog(this) != DialogResult.OK) return;
                var report = UpdaterService.ImportOfflineBundle(dialog.SelectedPath, ActiveCacheDir(dir), CancellationToken.None);
                Info("Imported: " + report.ImportedCount + "\r\nAlready cached: " + report.AlreadyCachedCount + "\r\nMissing: " + report.MissingArchives.Count);
            }
        });
        ButtonAt(body, "Saved profiles", 236, 196, 220, 40, () =>
        {
            string dir = TryValidatePath();
            string regPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GammaSetup", "profiles.json");
            var reg = InstallProfileRegistry.Load(regPath);
            if (reg.Profiles.Count == 0 && dir != null)
            {
                if (MessageBox.Show(this, "Save this folder as your 'Default' profile?\r\n" + dir, "Save profile", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
                {
                    reg.AddOrUpdate(new InstallProfileEntry { Name = "Default", Channel = "Custom", InstallRoot = dir, CacheDir = ActiveCacheDir(dir), CacheMode = cacheMode, LastRevision = Catalog.Revision });
                    reg.Save(regPath);
                    Info("Saved profile 'Default'.");
                }
                return;
            }
            Info(reg.Profiles.Count == 0 ? "No saved profiles." : String.Join("\r\n", reg.Profiles.Select(p => "- " + p.Name + ": " + p.InstallRoot)));
        });
        ButtonAt(body, "Export logs", 470, 196, 220, 40, () => ExportLogs());

        Put(body, offline, 4, 252, 260, 30);
        ButtonAt(body, "Open 7-Zip download", 470, 248, 220, 36, () => Process.Start(new ProcessStartInfo("https://www.7-zip.org/") { UseShellExecute = true }));
        if (target != null)
            LabelAt(body, "Install folder: " + target + "\r\nCache folder: " + ActiveCacheDir(target), 2, 298, 686, 44, 9, Muted);
    }

    void PreviewAndRepair()
    {
        string dir = Install.ResolveLocation(path.Text);
        if (!File.Exists(Path.Combine(dir, "install.json")))
        {
            bool hasAnomaly = File.Exists(Path.Combine(dir, "Anomaly", "bin", "AnomalyDX11.exe"));
            bool hasMo2 = File.Exists(Path.Combine(dir, "GAMMA", "ModOrganizer.exe"));
            if (hasAnomaly && (!hasMo2 || !LiveSupport.Complete(dir)))
                Info("Anomaly 1.5.3 is extracted in " + dir + ", but G.A.M.M.A. setup hasn't finished yet.\r\n\r\nClick 'Install G.A.M.M.A.' to continue from where it left off.");
            else if (hasAnomaly && hasMo2)
                Info("A live G.A.M.M.A. installation was found in " + dir + ".\r\n\r\nFull file-by-file repair only applies to receipt-tracked installs, so your files were left untouched.");
            else
                Info("Nothing is installed in " + dir + " yet.\r\n\r\nPick the folder where G.A.M.M.A. is installed or click 'Install G.A.M.M.A.' first.");
            return;
        }
        var receipt = InstallJob.LoadReceipt(dir);
        var report = RepairService.InspectPatchAware(dir, receipt, CancellationToken.None);
        if (report.IsClean)
        {
            Info("Everything matches!\r\nValid files: " + (report.StockValidCount + report.GammaReplacementCount) + "\r\nUser files preserved: " + report.UserOwnedCount);
            return;
        }
        Info("Found " + report.MissingCount + " missing and " + report.CorruptCount + " changed file(s).\r\nUser saves and settings are untouched.");
    }

    void ExportLogs()
    {
        string dir = TryValidatePath() ?? Path.GetTempPath();
        string outDir = Path.Combine(ActiveCacheDir(dir), "logs");
        string[] snapshot;
        lock (recentLogs) snapshot = recentLogs.ToArray();
        string file = DiagnosticsLog.ExportBundle(outDir, dir, snapshot);
        Info("Diagnostics saved to:\r\n" + file);
    }

    Task Advance()
    {
        if (page == 1 && next.Text=="Try again") return RunLiveInstall();
        if (page == 1 || page == 3) { LocationPage(); return Task.CompletedTask; }
        if(LiveSupport.Complete(Install.ResolveLocation(path.Text)))
        {
            Mo2Launcher.LaunchPortable(Install.ResolveLocation(path.Text));
            return Task.CompletedTask;
        }
        return RunLiveInstall();
    }

    async Task RunLiveInstall()
    {
        if (stop != null) return;
        root = Install.ResolveLocation(path.Text);
        path.Text=root;
        StandardSetup.RequireIndependentRoot(root);
        string cacheDir = Install.Validate(ActiveCacheDir(root));
        StartPage(2, "INSTALLING", "Setting up G.A.M.M.A.", "Working…");
        next.Enabled = false;
        var stepLbl = LabelAt(body, "Preparing…", 3, 62, 680, 32, 13, Color.White, true);
        var detailLbl = LabelAt(body, "Checking your folder and existing downloads…", 3, 98, 680, 56, 10, Mint);
        var bar = Put(body, new ProgressBar { Style = ProgressBarStyle.Marquee, MarqueeAnimationSpeed = 25, Minimum = 0, Maximum = 100 }, 3, 174, 680, 18);
        var metaLbl = LabelAt(body, "You can click Stop anytime — finished downloads are saved.", 3, 206, 680, 40, 9, Muted);

        stop = new CancellationTokenSource();
        var token = stop.Token;
        string lastStep = "Preparing";
        IProgress<LiveProgressEvent> progress = new Progress<LiveProgressEvent>(ev =>
        {
            lastStep = "Step " + ev.StepIndex + " of " + ev.TotalSteps + ": " + ev.Title;
            Log(ev.Title + " — " + ev.Detail);
            if (!body.Controls.Contains(stepLbl)) return;
            stepLbl.Text = "Step " + ev.StepIndex + " of " + ev.TotalSteps + ":  " + ev.Title;
            detailLbl.Text = ev.Detail ?? "";
            if (ev.Percent >= 0 && ev.Percent <= 100)
            {
                if (bar.Style != ProgressBarStyle.Continuous) bar.Style = ProgressBarStyle.Continuous;
                bar.Value = ev.Percent;
            }
            else if (bar.Style != ProgressBarStyle.Marquee)
            {
                bar.Style = ProgressBarStyle.Marquee;
            }
            if (ev.BytesPerSecond > 0)
            {
                string speed = StoragePreflight.FormatBytes((long)ev.BytesPerSecond) + "/s";
                string eta = ev.Eta.HasValue ? "  •  ETA ~" + (int)Math.Ceiling(ev.Eta.Value.TotalMinutes) + "m" : "";
                metaLbl.Text = speed + eta;
            }
        });

        try
        {

            var outcome = await Task.Run(async () =>
            {
                Install.CheckDrive(root);
                var tools=Directory.CreateDirectory(Path.Combine(Path.GetTempPath(),"gs-"+Guid.NewGuid().ToString("N")));
                try
                {
                    var installer = new LiveInstaller(LiveSupport.Tool(tools.FullName));
                    foreach(var item in selectedFiles) installer.SelectedFiles[item.Key]=item.Value;
                    return await installer.RunAsync(root, cacheDir, archive, cacheMode, token, progress.Report);
                }
                finally { try { tools.Delete(true); } catch(IOException) {} catch(UnauthorizedAccessException) {} }
            });

            if (outcome.ManualDownloads.Count == 0 && outcome.Succeeded)
            {
                StartPage(1, "INSTALLED", "Installation finished", "Back");
                LabelAt(body, outcome.Summary + "\r\n\r\nInstalled mods: " + (outcome.InstalledMods + outcome.SkippedMods) +
                    "\r\nLocation: " + root + "\r\n\r\nClick Play below to open Mod Organizer 2 with the G.A.M.M.A. profile.", 3, 60, 685, 190, 11, Mint);
                ButtonAt(body, "Play G.A.M.M.A.", 4, 286, 220, 46, () => Mo2Launcher.LaunchPortable(root), true);
                ButtonAt(body, "Open folder", 238, 286, 150, 46, () => Process.Start(new ProcessStartInfo(root) { UseShellExecute = true }));
            }
            else
            {
                Log("PAUSED: "+outcome.Summary);
                StartPage(1, "PAUSED", "Setup needs attention", "Try again");
                if(outcome.ManualCount==0)
                    LabelAt(body,outcome.Summary,3,65,680,190,11,Color.White);
                else
                {
                    LabelAt(body,outcome.Summary,3,53,684,48,9,Muted);
                    var items=Put(body,new ComboBox { DropDownStyle=ComboBoxStyle.DropDownList },3,104,685,32);
                    var reason=LabelAt(body,"",3,151,683,80,10,Color.White);
                    foreach(var item in outcome.ManualDownloads) items.Items.Add((item.Deferred?"Deferred — ":"Failed — ")+item.Name+"   •   "+item.FileName);
                    Func<ManualDownloadItem> current=()=>outcome.ManualDownloads[items.SelectedIndex];
                    items.SelectedIndexChanged+=(o,e)=>{ if(items.SelectedIndex>=0) reason.Text=current().Reason+(String.IsNullOrEmpty(current().ExpectedMd5)?"":"\r\nMD5: "+current().ExpectedMd5); };
                    items.SelectedIndex=0;
                    ButtonAt(body,"Open source",4,236,170,40,()=>{
                        Uri direct;
                        if(Uri.TryCreate(current().Url,UriKind.Absolute,out direct) && direct.Scheme=="https" &&
                            (direct.Host=="github.com" || direct.Host=="www.moddb.com" || direct.Host=="moddb.com"))
                            Process.Start(new ProcessStartInfo(direct.AbsoluteUri){UseShellExecute=true});
                        else Info("No supported source link is available for this item.");
                    });
                    ButtonAt(body,"Choose archive…",184,236,185,40,()=>{
                        var item=current();
                        using(var dialog=new OpenFileDialog {Title=item.Name,Filter="Mod archives|*.7z;*.rar;*.zip|All files|*.*"})
                        {
                            if(dialog.ShowDialog(this)!=DialogResult.OK) return;
                            if(item.FileName==Catalog.BaseName) archive=dialog.FileName;
                            else selectedFiles[item.FileName]=dialog.FileName;
                            reason.Text="Selected "+dialog.SafeFileName+". Setup will check it on retry.";
                        }
                    },true);
                    ButtonAt(body,"Import folder…",374,236,180,40,()=>{
                        using(var dialog=new FolderBrowserDialog {Description="Choose a folder containing downloaded mod archives. Matching published checksums are required."})
                        {
                            if(dialog.ShowDialog(this)!=DialogResult.OK) return;
                            try
                            {
                                Guard.Plain(dialog.SelectedPath);
                                Guard.AtomicWriteAllText(Path.Combine(cacheDir,"import-folder.txt"),dialog.SelectedPath);
                                reason.Text="Import folder selected. Resume to match and verify archives without copying them.";
                            }
                            catch(Exception ex) when(ex is IOException || ex is UnauthorizedAccessException || ex is InvalidDataException)
                            { Info("Could not save import folder: "+ex.Message); }
                        }
                    });
                }
                string folder=Path.Combine(cacheDir,"downloads");
                ButtonAt(body,"Downloads",4,288,170,42,()=>Process.Start(new ProcessStartInfo(folder){UseShellExecute=true}));
                string list=Path.Combine(cacheDir,outcome.ManualCount>0?"pending-downloads.txt":"missing-mods.txt");
                if(File.Exists(list)) ButtonAt(body,"Full list",184,288,185,42,()=>Process.Start(new ProcessStartInfo(list){UseShellExecute=true}));
                ButtonAt(body,"Export logs",374,288,120,42,()=>ExportLogs());
                if(outcome.MissingFullSevenZip) ButtonAt(body,"Get 7-Zip",500,288,144,42,()=>Process.Start(new ProcessStartInfo("https://www.7-zip.org/"){UseShellExecute=true}));
            }
        }
        catch (OperationCanceledException)
        {
            LocationPage();
            Info(token.IsCancellationRequested ? "Paused. Resume here to reuse your downloads." : "The download timed out. Resume here to retry.");
        }
        catch (Exception ex)
        {
            Log("INSTALL ERROR (" + lastStep + "): " + ex.ToString());
            LocationPage();
            Info("Failed during " + lastStep + ":\r\n\r\n" + ex.Message + "\r\n\r\nYour finished downloads were saved — click Install to resume.");
        }
        finally { stop.Dispose(); stop = null; }
    }

    async Task RunReview(bool verify)
    {
        if (stop != null) return;
        root = Install.ResolveLocation(path.Text);
        path.Text=root;
        StandardSetup.RequireIndependentRoot(root);
        string cacheDir = Install.Validate(ActiveCacheDir(root));
        StartPage(2, "CHECK", verify ? "Checking installed files" : "Checking sources", "Working…");
        next.Enabled = false;
        var status = LabelAt(body, "Working…", 3, 76, 680, 160, 11, Mint);
        Put(body, new ProgressBar { Style = ProgressBarStyle.Marquee, MarqueeAnimationSpeed = 25 }, 3, 250, 680, 16);
        stop = new CancellationTokenSource();
        var token = stop.Token;
        IProgress<string> progress = new Progress<string>(s => { Log(s); if (body.Controls.Contains(status)) status.Text = s; });
        try
        {
            string result = await Task.Run(async () =>
            {
                if (verify)
                {
                    if (!File.Exists(Path.Combine(root, "install.json")))
                    {
                        bool hasAnomaly = File.Exists(Path.Combine(root, "Anomaly", "bin", "AnomalyDX11.exe"));
                        bool hasMo2 = File.Exists(Path.Combine(root, "GAMMA", "ModOrganizer.exe"));
                        if (hasAnomaly && (!hasMo2 || !LiveSupport.Complete(root)))
                            throw new Exception("Anomaly 1.5.3 is extracted, but G.A.M.M.A. setup hasn't finished yet.\r\nClick 'Install G.A.M.M.A.' to continue.");
                        if (hasAnomaly && hasMo2)
                            return LiveSupport.VerifyLayout(root);
                        throw new Exception("Nothing is installed in " + root + " yet. Click 'Install G.A.M.M.A.' first.");
                    }
                    var report = InstallJob.VerifyDetailed(root, token);
                    return report.IsClean ? "All inventoried files match." : "Found " + report.MissingCount + " missing, " + report.CorruptCount + " changed.";
                }
                Directory.CreateDirectory(root);
                var candidate = archive ?? Path.Combine(root, Catalog.BaseName);
                return await Review.Run(root, cacheDir, cacheMode, archive != null || File.Exists(candidate) ? candidate : null, offline.Checked, token, progress.Report);
            });
            StartPage(1, "RESULTS", verify ? "File check complete" : "Source check complete", "Back");
            LabelAt(body, result, 3, 62, 685, 210, 10, Color.White);
            ButtonAt(body, "Open folder", 4, 288, 160, 42, () => Process.Start(new ProcessStartInfo(root) { UseShellExecute = true }));
            ButtonAt(body, "Export logs", 176, 288, 160, 42, () => ExportLogs());
        }
        catch (OperationCanceledException) { LocationPage(); }
        catch { LocationPage(); throw; }
        finally { stop.Dispose(); stop = null; }
    }
}

