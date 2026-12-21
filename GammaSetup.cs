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
    static string LocalPath(string input)
    {
        string raw=(input??"").Trim().Replace('/','\\');
        if(Regex.IsMatch(raw,@"^[a-zA-Z]:$")) raw+="\\";
        if(!Regex.IsMatch(raw,@"^[a-zA-Z]:\\") || raw.Substring(2).Contains(":"))
            throw new IOException("Choose a local drive or folder.");
        return Path.GetFullPath(raw);
    }
    public static string PreviewLocation(string input, bool legacy = false)
    {
        string raw=LocalPath(input);
        // No drive, file or directory queries on the UI thread.
        return legacy ? raw : LiveSupport.ChooseRoot(raw);
    }
    public static string ResolveLocation(string input, bool legacy = false)
    {
        string root=Validate(LiveSupport.ChooseRoot(LocalPath(input),legacy));
        LiveSupport.RequireNotNested(root);
        return root;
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

class Wizard : SetupView
{
    public static readonly Color Bg = Color.FromArgb(20, 25, 26), Gold = Color.FromArgb(245, 191, 77), Card = Color.FromArgb(33, 40, 41), Muted = Color.FromArgb(171, 186, 184), Mint = Color.FromArgb(136, 214, 173);
    readonly Panel body = new BufferedPanel { Location = new Point(38, 122), Size = new Size(694, 355) };
    readonly TextBox path = new TextBox { Text = Path.Combine(@"C:\Games",LiveSupport.ParentFolder), BackColor = Card, ForeColor = Color.White, BorderStyle = BorderStyle.None, Font = new Font("Segoe UI", 12) };
    readonly Button back, next;
    readonly Label step;
    readonly List<string> recentLogs = new List<string>();
    readonly CheckBox legacy = new CheckBox { Text = "Resume older installation (use its original folder)", ForeColor = Color.White };
    string root, archive, importSource;
    readonly Dictionary<string,string> selectedFiles=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
    int page; // 0=Home, 1=Results, 2=Progress, 3=Maintenance
    bool showAdvanced;
    CacheMode cacheMode = CacheMode.Standard;
    CancellationTokenSource stop;
    readonly CheckBox offline = new CheckBox { Text = "Offline source check only", ForeColor = Color.White };

    public Wizard()
    {
        SuspendLayout();
        BackColor = Bg;
        ForeColor = Color.White;
        Font = new Font("Segoe UI", 10);
        DoubleBuffered = true;
        LabelAt(this, "G A M M A", 85, 24, 250, 31, 17, Color.White, true);
        LabelAt(this, "UNOFFICIAL  /  WINDOWS SETUP", 87, 56, 330, 19, 8, Muted, true);
        step = LabelAt(this, "", 414, 33, 316, 32, 10, Gold, true);
        step.TextAlign = ContentAlignment.MiddleRight;
        Controls.Add(body);
        LabelAt(this, "Advanced independent installer  •  Beta", 38, 499, 303, 40, 9, Muted);
        back = ButtonAt(this, "Standard mode", 352, 496, 146, 46, () =>
        {
            if (stop != null) { stop.Cancel(); back.Enabled = false; }
            else if (page == 1 || page == 3) LocationPage();
            else SwitchMode();
        });
        next = ButtonAt(this, "Install G.A.M.M.A.   →", 512, 496, 220, 46, async () =>
        {
            try { await Advance(); }
            catch (Exception ex) { Log("ERROR: " + ex.Message); Info(ex.Message); }
        }, true);

        path.TextChanged += (o, e) => DestinationEdited();
        legacy.CheckedChanged += (o,e) => DestinationEdited();
        VisibleChanged += (o,e) => { if(Visible && page==0) UpdatePath(true); };
        HandleCreated += (o,e) => { if(Visible && page==0) UpdatePath(); };
        LocationPage();
        ResumeLayout(false);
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
        CancelLocationCheck();
        ClearPage(body,path,legacy,offline);
        page = n;
        step.Text = "0" + (n == 3 ? 2 : n == 1 ? 3 : n == 2 ? 2 : 1) + "    /    " + name;
        next.Text = action;
        back.Text = (n == 1 || n == 3) ? "Back" : n == 2 ? "Stop" : "Standard mode";
        back.Enabled = true;
        next.Enabled = true;
        Invalidate();
        LabelAt(body, title, 0, 0, 690, 46, 21, Color.White, true);
    }

    Label preview, detectedHint;
    Button play, toolsToggle;
    Panel toolsPanel;
    public override string LocationText => path.Text;
    public override bool LegacySelection => legacy.Checked;
    public override void SetLocation(string input,bool useLegacy)
    {
        if(path.Text!=input) path.Text=input;
        if(legacy.Checked!=useLegacy) legacy.Checked=useLegacy;
    }
    public override bool AllowClose()
    {
        if(stop==null) return true;
        stop.Cancel();
        return false;
    }
    string ResolvePath() => Install.ResolveLocation(path.Text,legacy.Checked);
    void DestinationEdited()
    {
        selectedFiles.Clear();
        if(page==0) UpdatePath();
    }
    bool ChooseImport()
    {
        using(var dialog=new FolderBrowserDialog {Description="Choose an existing STALKER, GAMMA or downloads folder. Setup reads matching archives without changing the original installation."})
        {
            if(dialog.ShowDialog(this)!=DialogResult.OK) return false;
            Guard.Plain(dialog.SelectedPath);
            importSource=dialog.SelectedPath;
            return true;
        }
    }

    void LocationPage()
    {
        body.SuspendLayout();
        try
        {
            StartPage(0, "ADVANCED", "Advanced installation", "Install G.A.M.M.A.   →");
            LabelAt(body, "Independent mod downloads. Choose a parent for the STALKER folder.", 1,48,690,44,11,Muted);
            var box=Put(body,new Panel { BackColor=Card },2,102,555,48);
            Put(box,path,14,12,526,26);
            ButtonAt(body,"Browse…",568,102,124,48,() =>
            {
                using(var dialog=new FolderBrowserDialog { Description="Choose a drive or parent folder for STALKER", SelectedPath=path.Text })
                    if(dialog.ShowDialog(this)==DialogResult.OK)
                        path.Text=Install.PreviewLocation(dialog.SelectedPath,legacy.Checked);
            });
            checkedInput=null;
            preview=LabelAt(body,"",3,155,688,82,10,Mint);
            Put(body,legacy,4,239,687,26);
            toolsToggle=ButtonAt(body,showAdvanced?"Tools ▴":"Tools ▾",3,269,138,32,()=>{
                showAdvanced=!showAdvanced;
                toolsToggle.Text=showAdvanced?"Tools ▴":"Tools ▾";
                toolsPanel.Visible=showAdvanced;
                detectedHint.Visible=!showAdvanced;
            });
            play=ButtonAt(body,"Play G.A.M.M.A.",152,269,180,32,()=>Mo2Launcher.LaunchPortable(ResolvePath()),true);
            play.Visible=false;
            Button import=null;
            import=ButtonAt(body,importSource==null?"Use GAMMA downloads…":"Change downloads source…",345,269,344,32,()=>{
                if(ChooseImport()) import.Text="Using "+Path.GetFileName(importSource)+"  •  Change…";
            });
            detectedHint=LabelAt(body,"",3,309,688,42,9,Muted);
            toolsPanel=Put(body,new BufferedPanel { BackColor=Color.FromArgb(26,32,33) },2,305,690,48);
            ButtonAt(toolsPanel,"Anomaly .7z…",6,6,114,36,()=>{
                using(var dialog=new OpenFileDialog { Filter="Anomaly archive|*.7z" })
                    if(dialog.ShowDialog(this)==DialogResult.OK) { archive=dialog.FileName; UpdatePath(); }
            });
            ButtonAt(toolsPanel,"Open cache",126,6,198,36,()=>{
                string folder=ActiveCacheDir(ResolvePath());
                if(Directory.Exists(folder)) Process.Start(new ProcessStartInfo(folder){UseShellExecute=true});
                else Info("The cache is created when setup starts. It stores downloaded files for retries.");
            });
            ButtonAt(toolsPanel,"Sources",330,6,112,36,async ()=>{
                try { await RunReview(false); } catch(Exception e) { Info(e.Message); }
            });
            ButtonAt(toolsPanel,"Verify",448,6,86,36,async ()=>{
                try { await RunReview(true); } catch(Exception e) { Info(e.Message); }
            });
            ButtonAt(toolsPanel,"Maintenance…",540,6,144,36,()=>MaintenancePage());
            toolsPanel.Visible=showAdvanced;
            detectedHint.Visible=!showAdvanced;
            UpdatePath();
        }
        finally { body.ResumeLayout(false); }
    }

    string TryValidatePath()
    {
        try { return ResolvePath(); }
        catch { return null; }
    }

    string checkedInput;
    bool checkedLegacy;
    DateTime checkedAt;
    void UpdatePath(bool keepResult=false)
    {
        if(preview==null || preview.IsDisposed || page!=0) return;
        CancelLocationCheck();
        string input=path.Text, localArchive=archive;
        bool useLegacy=legacy.Checked;
        bool reuse=keepResult && checkedInput==input && checkedLegacy==useLegacy;
        if(reuse && DateTime.UtcNow-checkedAt<TimeSpan.FromSeconds(3)) return;
        try
        {
            if(!reuse)
            {
                checkedInput=null;
                next.Enabled=false;
                next.Text="Install G.A.M.M.A.   →";
                play.Visible=false;
                detectedHint.Text="";
                string draft=Install.PreviewLocation(input,useLegacy);
                preview.ForeColor=Mint;
                preview.Text="Install root: "+draft+"   •   Checking drive…\r\nAnomaly  +  GAMMA  +  .gamma-cache\r\nDownloads: "+LiveSupport.DownloadsDir(draft);
            }
        }
        catch(Exception ex) { preview.ForeColor=Gold;preview.Text=ex.Message;return; }
        ProbeLocation(() =>
        {
            string dir=Install.ResolveLocation(input,useLegacy);
            long free=new DriveInfo(Path.GetPathRoot(dir)).AvailableFreeSpace;
            StandardSetup.RequireIndependentRoot(dir);
            bool complete=LiveSupport.Complete(dir);
            bool resume=!complete && LiveSupport.InProgress(dir);
            string reason;
            bool canPlay=Mo2Launcher.CanLaunch(dir,out reason);
            string found=LiveInstaller.TryFindLocalAnomaly(dir,ActiveCacheDir(dir),localArchive);
            bool has7z=new SevenZip(Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"7zr.exe")).HasFullExtractor;
            var notes=new List<string>();
            if(resume) notes.Add("Existing files detected. Resume at this location.");
            if(!String.Equals(Path.GetFileName(dir),LiveSupport.ParentFolder,StringComparison.OrdinalIgnoreCase)) notes.Add("Existing legacy root (not renamed).");
            if(found!=null) notes.Add("Found "+Path.GetFileName(found)+" (will reuse it)");
            if(!has7z) notes.Add("RAR files may need 7-Zip.");
            return new {dir,free,complete,resume,canPlay,found,notes=String.Join("   •   ",notes)};
        }, result =>
        {
            string dir=result.dir;
            preview.ForeColor=result.free>=120L*1024*1024*1024?Mint:Gold;
            preview.Text="Install root: "+dir+"   •   "+StoragePreflight.FormatBytes(result.free)+" free\r\nAnomaly  +  GAMMA  +  .gamma-cache\r\nDownloads: "+LiveSupport.DownloadsDir(dir);
            detectedHint.ForeColor=result.found!=null?Mint:Muted;
            detectedHint.Text=result.notes;
            play.Visible=result.canPlay;
            next.Text=result.complete?"Open MO2":result.resume?"Resume setup   →":"Install G.A.M.M.A.   →";
            checkedInput=input;checkedLegacy=useLegacy;checkedAt=DateTime.UtcNow;
            next.Enabled=true;
        }, ex => { checkedInput=null;next.Enabled=false;play.Visible=false;preview.ForeColor=Gold;preview.Text="Install root: "+Install.PreviewLocation(input,useLegacy)+"\r\n"+ex.Message; });
    }

    void MaintenancePage()
    {
        string target = TryValidatePath();
        StartPage(3, "ADVANCED", "Maintenance & troubleshooting", "Back to setup");
        LabelAt(body, "Optional tools for repairs, backups, offline bundles, and diagnostics. Nothing is deleted without confirmation.", 2, 46, 686, 36, 10, Muted);

        ButtonAt(body, "Preview / Repair", 2, 92, 220, 40, () => PreviewAndRepair());
        ButtonAt(body, "Shader cache cleanup", 236, 92, 220, 40, () =>
        {
            string dir = ResolvePath();
            var previewInfo = RepairService.PreviewShaderCacheCleanup(dir);
            if (previewInfo.Paths.Count == 0) { Info("No shader cache files found."); return; }
            if (MessageBox.Show(this, "Remove " + previewInfo.Paths.Count + " shader cache files (" + StoragePreflight.FormatBytes(previewInfo.TotalBytes) + ")?",
                "Confirm shader cleanup", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
                Info("Removed " + RepairService.ApplyCleanup(previewInfo, true) + " shader cache file(s).");
        });
        ButtonAt(body, "ReShade cleanup", 470, 92, 220, 40, () =>
        {
            string dir = ResolvePath();
            var previewInfo = RepairService.PreviewReShadeCleanup(dir);
            if (previewInfo.Paths.Count == 0) { Info("No known obsolete ReShade files found in Anomaly/bin."); return; }
            if (MessageBox.Show(this, "Remove " + previewInfo.Paths.Count + " standard ReShade file(s)? Custom presets stay untouched.",
                "Confirm ReShade cleanup", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
                Info("Removed " + RepairService.ApplyCleanup(previewInfo, true) + " ReShade file(s).");
        });

        ButtonAt(body, "Backup settings", 2, 144, 220, 40, () =>
        {
            string dir = ResolvePath();
            string backupDir = Path.Combine(ActiveCacheDir(dir), "backups");
            var saved = McmBackup.BackupUserState(dir, backupDir, CancellationToken.None);
            Info(saved.Count == 0 ? "No user settings files found to back up." : "Backed up " + saved.Count + " file(s) to:\r\n" + backupDir);
        });
        ButtonAt(body, "Restore backup", 236, 144, 220, 40, () =>
        {
            string dir = ResolvePath();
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
            string dir = ResolvePath();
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
            string dir = ResolvePath();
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
        ButtonAt(body,"Compare downloads",270,248,192,36,async ()=>{
            try { await CompareDownloads(); }
            catch(Exception ex) { Info(ex.Message); }
        });
        ButtonAt(body, "Open 7-Zip download", 470, 248, 220, 36, () => Process.Start(new ProcessStartInfo("https://www.7-zip.org/") { UseShellExecute = true }));
        if (target != null)
            LabelAt(body, "Install folder: " + target + "\r\nCache folder: " + ActiveCacheDir(target), 2, 298, 686, 44, 9, Muted);
    }

    async Task CompareDownloads()
    {
        if(stop!=null) return;
        string selected;
        using(var picker=new FolderBrowserDialog {Description="Choose the official GAMMA folder. This reads local archives to compare checksums and makes no changes.",ShowNewFolderButton=false})
        {
            if(picker.ShowDialog(this)!=DialogResult.OK) return;
            selected=picker.SelectedPath;
        }
        StartPage(2,"CHECK","Comparing official downloads","Checking…");
        next.Enabled=false;
        var status=LabelAt(body,"Reading local archive names…",3,75,680,85,11,Mint);
        LabelAt(body,"This may read several gigabytes. No files are changed or uploaded.",3,165,680,66,10,Muted);
        stop=new CancellationTokenSource();
        var token=stop.Token;
        IProgress<string> progress=new Progress<string>(s=>{if(!status.IsDisposed) status.Text=s;});
        try
        {
            var result=await Task.Run(()=>OfficialDownloads.Compare(selected,token,progress.Report),token);
            token.ThrowIfCancellationRequested();
            StartPage(3,"RESULTS","Official downloads compared","Back to setup");
            LabelAt(body,"ModDB archives only. Select and copy the report below to share it.",3,49,680,36,10,Muted);
            Put(body,new TextBox { Multiline=true,ReadOnly=true,ScrollBars=ScrollBars.Both,WordWrap=false,
                BackColor=Card,ForeColor=Color.White,Text=result },3,87,684,255);
        }
        catch(OperationCanceledException) { MaintenancePage(); }
        catch { MaintenancePage(); throw; }
        finally { stop.Dispose(); stop=null; }
    }

    void PreviewAndRepair()
    {
        string dir = ResolvePath();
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
        if(page==1 && next.Text=="Standard mode")
        {
            LocationPage();
            SwitchMode();
            return Task.CompletedTask;
        }
        if (page == 1 && next.Text=="Try again") return RunLiveInstall();
        if (page == 1 || page == 3) { LocationPage(); return Task.CompletedTask; }
        if(LiveSupport.Complete(ResolvePath()))
        {
            Mo2Launcher.LaunchPortable(ResolvePath());
            return Task.CompletedTask;
        }
        return RunLiveInstall();
    }

    async Task RunLiveInstall()
    {
        if (stop != null) return;
        root = ResolvePath();
        path.Text=root;
        StandardSetup.RequireIndependentRoot(root);
        string cacheDir = Install.Validate(ActiveCacheDir(root));
        if(importSource!=null)
        {
            Guard.Plain(importSource);
            if(Directory.Exists(cacheDir)) Guard.Plain(cacheDir);
            Guard.AtomicWriteAllText(Path.Combine(cacheDir,"import-folder.txt"),importSource);
        }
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
                StartPage(1, "PAUSED", outcome.BrowserVerification?"ModDB requires browser verification":"Setup needs attention",
                    outcome.BrowserVerification?"Standard mode":"Try again");
                if(outcome.ManualCount==0)
                    LabelAt(body,outcome.Summary,3,65,680,190,11,Color.White);
                else
                {
                    LabelAt(body,outcome.Summary,3,53,684,48,9,Muted);
                    var items=Put(body,new ComboBox { DropDownStyle=ComboBoxStyle.DropDownList },3,104,685,32);
                    var reason=LabelAt(body,"",3,151,683,80,10,Color.White);
                    foreach(var item in outcome.ManualDownloads) items.Items.Add((item.BlockedRequest?"ModDB blocked — ":item.Deferred?"Deferred — ":"Failed — ")+item.Name+"   •   "+item.FileName);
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
                    ButtonAt(body,"Choose archive…",184,236,185,40,async ()=>{
                        try
                        {
                            var item=current();
                            using(var dialog=new OpenFileDialog {Title=item.Name,Filter="Mod archives|*.7z;*.rar;*.zip|All files|*.*"})
                            {
                                if(dialog.ShowDialog(this)!=DialogResult.OK) return;
                                if(item.FileName==Catalog.BaseName) archive=dialog.FileName;
                                else selectedFiles[item.FileName]=dialog.FileName;
                            }
                            await RunLiveInstall();
                        }
                        catch(Exception ex) { Info(ex.Message); }
                    },true);
                    ButtonAt(body,"Import and resume…",374,236,180,40,async ()=>{
                        try { if(ChooseImport()) await RunLiveInstall(); }
                        catch(Exception ex) { Info(ex.Message); }
                    },outcome.BrowserVerification);
                    if(outcome.BrowserVerification)
                        ButtonAt(body,"Retry",560,236,126,40,async ()=>{
                            try { await RunLiveInstall(); } catch(Exception ex) { Info(ex.Message); }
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
        root = ResolvePath();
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

