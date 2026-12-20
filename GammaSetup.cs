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
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

static class Boot
{
    internal static readonly string Temp = Path.Combine(Path.GetTempPath(), "GammaSetup-" + Guid.NewGuid().ToString("N"));
    internal static byte[] Read(string name)
    {
        using (var s = typeof(Boot).Assembly.GetManifestResourceStream(name))
        using (var m = new MemoryStream())
        {
            s.CopyTo(m);
            return m.ToArray();
        }
    }
    [STAThread]
    static void Main()
    {
        AppDomain.CurrentDomain.AssemblyResolve += (o, e) =>
        {
            string n = new AssemblyName(e.Name).Name;
            return n == "Microsoft.Web.WebView2.Core" || n == "Microsoft.Web.WebView2.WinForms" ? Assembly.Load(Read(n + ".dll")) : null;
        };
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
        Directory.CreateDirectory(Temp);
        try
        {
            foreach (string n in new[] { "7zr.exe", "WebView2Loader.dll" })
                File.WriteAllBytes(Path.Combine(Temp, n), Read(n));
            Application.Run(new Wizard());
        }
        catch (Exception e) { MessageBox.Show(e.Message, "GAMMA Setup"); }
        finally { try { Directory.Delete(Temp, true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
    }
}
class Package
{
    public string Name, Folder, Exe, Hash, FileName, Selected;
    public long Size;
    public bool Existing, ForceDownload;
    public Package(string title, string folder, string exe, string name, string hash, long size)
    {
        Name = title;
        Folder = folder;
        Exe = exe;
        FileName = name;
        Hash = hash;
        Size = size;
    }
    public static Package[] All() => new[]{
  new Package("Anomaly 1.5.3","Anomaly","AnomalyLauncher.exe","Anomaly-1.5.3-Full.2.7z","E564D9110E673EACFA5604B0837F6E6208EAE4CD46CD5682326ED59F931527AE",9742156148),
  new Package("GAMMA RC3","GAMMA",@".Grok's Modpack Installer\G.A.M.M.A. Launcher.exe","GAMMA RC3.7z","00A554364EE6881F16D1080F75D92175E4B19FE372265ECA211DE7478FDCC037",12248276398)};
    public bool Accepts(string hash) => hash.Equals(Hash, StringComparison.OrdinalIgnoreCase) ||
      (Folder == "GAMMA" && hash.Equals("2ceda1782b0b7737747c16974f1fe014bc1915caf1b08a1cba71e7950485192d", StringComparison.OrdinalIgnoreCase));
    public string Detect(string root)
    {
        if (Selected != null && File.Exists(Selected))
            return Selected;
        if (ForceDownload)
            return null;
        foreach (var dir in new[] { root, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads") })
        {
            var candidate = Path.Combine(dir, FileName);
            if (File.Exists(candidate))
                return candidate;
        }
        return null;
    }
}
class Sources
{
    public const string Wiki = "https://github.com/Grokitach/Stalker_GAMMA/wiki/Installing-GAMMA";
    public const string Raw = "https://raw.githubusercontent.com/wiki/Grokitach/Stalker_GAMMA/Installing-GAMMA.md";
    public string[] Links = { "https://www.moddb.com/mods/stalker-anomaly/downloads/stalker-anomaly-153", "https://www.mediafire.com/folder/agyul0e6fbban/STALKER_GAMMA", "https://gofile.io/d/Y8NnGS", "https://mega.nz/folder/xeUC3TJa#D2tWBrPrKi64Kq_S4CCYrg" };
    public string MediaPage;
    public bool Changed;
    public string Status = "Checking the GitHub guide…";
    static readonly HttpClient http = new HttpClient { Timeout = TimeSpan.FromSeconds(10), MaxResponseContentBufferSize = 2000000 };
    public int Parse(string md)
    {
        string[] patterns = { @"www\.moddb\.com/mods/stalker-anomaly/downloads/[\w-]+", @"www\.mediafire\.com/folder/[\w-]+(?:/[\w-]+)?", @"gofile\.io/d/[\w-]+", @"mega\.nz/folder/[\w-]+#[\w-]+" };
        int count = 0;
        for (int i = 0; i < 4; i++)
        {
            var m = Regex.Match(md, @"https://" + patterns[i] + @"(?=[\s|)\]]|$)", RegexOptions.IgnoreCase);
            if (m.Success)
            {
                Links[i] = m.Value;
                count++;
            }
        }
        return count;
    }
    // Explicit char arrays keep cross-builds compatible with .NET Framework 4.8.
    internal string MediaFolderKey() => new Uri(Links[1]).Segments[2].Trim(new[] { '/' });
    internal static bool MatchesChecksums(string md)
    {
        var lines = md.Split(new[] { '\n' });
        return Package.All().All(pkg => lines.Any(line => line.Contains(pkg.FileName) &&
            Regex.Matches(line, "[A-Fa-f0-9]{64}").Cast<Match>().Any(m => pkg.Accepts(m.Value))));
    }
    public async Task Refresh()
    {
        try
        {
            var md = await http.GetStringAsync(Raw);
            int n = Parse(md);
            Changed = !MatchesChecksums(md);
            if (Changed)
            {
                Status = "Guide checksums changed · review guide";
                return;
            }
            Status = n == 4 ? "Live guide   /   4 mirror links found" : "Guide changed   /   " + n + " live links · saved fallbacks";
        }
        catch { Status = "Guide unavailable   /   using saved mirror pages"; }
        MediaPage = null;
        try
        {
            var key = MediaFolderKey();
            string json = await http.GetStringAsync("https://www.mediafire.com/api/1.5/folder/get_content.php?content_type=files&response_format=json&folder_key=" + key);
            dynamic data = new JavaScriptSerializer().DeserializeObject(json);
            foreach (var f in data["response"]["folder_content"]["files"])
            {
                string id = f["quickkey"];
                if ((string)f["filename"] == "GAMMA RC3.7z" && Regex.IsMatch(id, @"^[a-z0-9]+$") && Package.All()[1].Accepts((string)f["hash"]))
                    MediaPage = "https://www.mediafire.com/file_premium/" + id + "/GAMMA_RC3.7z/file";
            }
        }
        catch { }
    }
}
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
    public static bool Exists(string root, Package p)
    {
        var d = Path.Combine(root, p.Folder);
        if (!Directory.Exists(d))
            return false;
        if (new DirectoryInfo(d).Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new Exception("Choose a location without linked game folders.");
        if (!File.Exists(Path.Combine(d, p.Exe)) || !File.Exists(Path.Combine(d, p.Folder == "GAMMA" ? "ModOrganizer.exe" : @"bin\AnomalyDX11.exe")))
            throw new Exception(d + " already exists and looks incomplete. Choose another parent folder. Existing files are preserved.");
        return true;
    }
    public static string Digest(Stream input, CancellationToken token, Action<int> report)
    {
        using (var alg = SHA256.Create())
        {
            byte[] b = new byte[1024 * 1024];
            int n, last = -1;
            while ((n = input.Read(b, 0, b.Length)) > 0)
            {
                token.ThrowIfCancellationRequested();
                alg.TransformBlock(b, 0, n, null, 0);
                int pct = (int)(100 * input.Position / input.Length);
                if (pct != last)
                {
                    report(pct);
                    last = pct;
                }
            }
            alg.TransformFinalBlock(b, 0, 0);
            return BitConverter.ToString(alg.Hash).Replace("-", "");
        }
    }
    public static void Unpack(string source, string root, Package p, CancellationToken token, Action<string, int> report)
    {
        var dest = Path.Combine(root, p.Folder);
        var stage = Path.Combine(root, ".gamma-stage-" + Guid.NewGuid().ToString("N"));
        using (var lockFile = File.Open(source, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            if (!p.Accepts(Digest(lockFile, token, pct => report("Verifying " + p.Name, pct))))
                throw new Exception("SHA-256 mismatch for " + p.Name + ". Choose another archive. A newer build may need updated checksums.");
            token.ThrowIfCancellationRequested();
            Directory.CreateDirectory(stage);
            try
            {
                report("Extracting " + p.Name, 0);
                var si = new ProcessStartInfo(Path.Combine(Boot.Temp, "7zr.exe"), "x \"" + source + "\" -o\"" + stage + "\" -aos -bsp1 -bso0 -bse0")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    WorkingDirectory = Boot.Temp
                };
                using (var proc = Process.Start(si))
                {
                    using (token.Register(() => { try { if (!proc.HasExited) proc.Kill(); } catch { } }))
                    {
                        int ch, value = 0, last = -1;
                        while ((ch = proc.StandardOutput.Read()) >= 0)
                        {
                            if (ch >= '0' && ch <= '9')
                                value = (value * 10 + ch - '0') % 1000;
                            else
                            {
                                if (ch == '%' && value <= 100 && value != last)
                                {
                                    report("Extracting " + p.Name, value);
                                    last = value;
                                }
                                value = 0;
                            }
                        }
                        proc.WaitForExit();
                        token.ThrowIfCancellationRequested();
                        if (proc.ExitCode != 0)
                            throw new Exception("7-Zip extraction failed (code " + proc.ExitCode + "). Check free space and retry.");
                    }
                }
                if (!File.Exists(Path.Combine(stage, p.Exe)) || !File.Exists(Path.Combine(stage, p.Folder == "GAMMA" ? "ModOrganizer.exe" : @"bin\AnomalyDX11.exe")))
                    throw new Exception("Missing launcher or game files. The archive was retained.");
                token.ThrowIfCancellationRequested();
                Directory.Move(stage, dest);
            }
            finally { if (Directory.Exists(stage)) try { Directory.Delete(stage, true); } catch { } }
        }
    }
}

// WebView keeps mirror cookies and short-lived links in the browser that obtained them.
class MirrorWindow : Form
{
    WebView2 browser = new WebView2 { Dock = DockStyle.Fill };
    Label note = new Label { Dock = DockStyle.Top, Height = 52, TextAlign = ContentAlignment.MiddleLeft, Padding = new Padding(15, 0, 10, 0) };
    CoreWebView2DownloadOperation active;
    bool complete; static bool loaderSet;
    public string Target;
    public MirrorWindow(string page, Package p, string root)
    {
        Text = "Get " + p.Name + "  /  GAMMA Setup";
        StartPosition = FormStartPosition.CenterParent;
        Size = new Size(1000, 750);
        BackColor = Wizard.Bg;
        ForeColor = Color.White;
        Font = new Font("Segoe UI", 10);
        Controls.Add(browser);
        Controls.Add(note);
        note.Text = "Looking for " + p.FileName + " …  If needed, use the site’s Download button. Close this window to switch mirrors.";
        Target = Path.Combine(root, ".gamma-" + Guid.NewGuid().ToString("N") + ".7z");
        FormClosing += (o, e) => { if (!complete && active != null && active.State == CoreWebView2DownloadState.InProgress) active.Cancel(); };
        Shown += async (o, e) =>
        {
            try
            {
                if (!loaderSet)
                {
                    CoreWebView2Environment.SetLoaderDllFolderPath(Boot.Temp);
                    loaderSet = true;
                }
                var env = await CoreWebView2Environment.CreateAsync(null, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GammaSetup", "Browser"));
                if (IsDisposed)
                    return;
                await browser.EnsureCoreWebView2Async(env);
                var core = browser.CoreWebView2;
                core.Settings.AreHostObjectsAllowed = false;
                core.Settings.IsWebMessageEnabled = false;
                core.PermissionRequested += (sender, arg) => arg.State = CoreWebView2PermissionState.Deny;
                core.NewWindowRequested += (sender, arg) => arg.Handled = true;
                core.NavigationStarting += (sender, arg) =>
                {
                    if (!Uri.TryCreate(arg.Uri, UriKind.Absolute, out var u) || u.Scheme != "https" || !Allowed(u.Host))
                        arg.Cancel = true;
                };
                core.DownloadStarting += (sender, arg) =>
                {
                    var op = arg.DownloadOperation;
                    var filename = Path.GetFileName(arg.ResultFilePath);
                    if (active != null || !filename.EndsWith(".7z", StringComparison.OrdinalIgnoreCase) ||
                      !filename.StartsWith(p.Folder, StringComparison.OrdinalIgnoreCase) || !Uri.TryCreate(op.Uri, UriKind.Absolute, out var url) || url.Scheme != "https" || !Allowed(url.Host))
                    {
                        arg.Cancel = true;
                        note.Text = "Only the selected .7z archive from the mirror is allowed. Use your browser for other hosts.";
                        return;
                    }
                    active = op;
                    arg.Handled = true;
                    arg.ResultFilePath = Target;
                    note.Text = "Downloading " + p.FileName;
                    op.BytesReceivedChanged += (a, b) =>
                    {
                        if (!IsDisposed)
                            note.Text = String.Format("Downloading {0}     {1:0.00} GB received     /     Close to cancel", p.Name, op.BytesReceived / 1e9);
                    };
                    op.StateChanged += (a, b) =>
                    {
                        if (IsDisposed)
                            return;
                        if (op.State == CoreWebView2DownloadState.Completed)
                        {
                            complete = true;
                            BeginInvoke(new Action(() => DialogResult = DialogResult.OK));
                        }
                        else if (op.State == CoreWebView2DownloadState.Interrupted)
                        {
                            note.Text = "Download interrupted (" + op.InterruptReason + "). Close and retry or choose another mirror.";
                        }
                    };
                };
                core.NavigationCompleted += async (sender, arg) =>
                {
                    try
                    {
                        if (active != null)
                            return;
                        if (!arg.IsSuccess)
                        {
                            note.Text = "If the transfer does not start, close this window and use Website or a different mirror.";
                            return;
                        }
                        var u = new Uri(core.Source);
                        if (u.Host == "www.mediafire.com" && u.AbsolutePath.StartsWith("/file"))
                            await core.ExecuteScriptAsync(@"(()=>{let a=document.querySelector('a#downloadButton'); if(a && /^https:\/\/download\d+\.mediafire\.com\//i.test(a.href)) location.assign(a.href)})()");
                        else if (u.Host == "www.moddb.com")
                            await core.ExecuteScriptAsync(@"(()=>{let a=document.querySelector('a[href^=""/downloads/mirror/""]') || (location.pathname.startsWith('/mods/stalker-anomaly/downloads/') && document.querySelector('a[href^=""/downloads/start/""]'));if(a && a.origin===location.origin) location.assign(a.href)})()");
                    }
                    catch { }
                };
                core.Navigate(page);
            }
            catch (Exception err) { if (!IsDisposed) { MessageBox.Show(this, err.Message + "\nUse Open in browser or choose a local archive.", "Browser unavailable"); Close(); } }
        };
    }
    static bool Allowed(string host) => new[] { "mediafire.com", "moddb.com", "moddb.net", "dl.dbolical.com", "modcdn.io" }.Any(h => host == h || host.EndsWith("." + h, StringComparison.OrdinalIgnoreCase));
}
class Meter : Control
{
    public int Value;
    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.Clear(Color.FromArgb(52, 60, 60));
        using (var b = new SolidBrush(Wizard.Gold))
            e.Graphics.FillRectangle(b, 0, 0, Width * Value / 100, Height);
    }
}
class Wizard : Form
{
    public static readonly Color Bg = Color.FromArgb(20, 25, 26), Gold = Color.FromArgb(245, 191, 77), Card = Color.FromArgb(33, 40, 41), Muted = Color.FromArgb(171, 186, 184), Mint = Color.FromArgb(136, 214, 173);
    readonly Package[] packs = Package.All();
    readonly Sources sources = new Sources();
    readonly Panel body = new Panel { Location = new Point(38, 122), Size = new Size(694, 355) };
    readonly TextBox path = new TextBox { Text = @"C:\Games", BackColor = Card, ForeColor = Color.White, BorderStyle = BorderStyle.None, Font = new Font("Segoe UI", 12) };
    readonly CheckBox cleanup = new CheckBox { Checked = true, Text = "Remove archives downloaded by this installer after successful extraction", ForeColor = Color.White };
    readonly string[] hosts = { "MediaFire", "Gofile", "MEGA" };
    readonly Button back, next;
    readonly Label footer, step;
    string root; int page;
    CancellationTokenSource stop;
    bool locked;
    Task loading;
    int mirror = 1;
    public Wizard(bool refreshOnShow = true)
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
        LabelAt(this, "UNOFFICIAL  /  WINDOWS SETUP", 87, 56, 330, 19, 8, Muted, true);
        step = LabelAt(this, "", 414, 33, 316, 32, 10, Gold, true);
        step.TextAlign = ContentAlignment.MiddleRight;
        Controls.Add(body);
        footer = LabelAt(this, sources.Status, 38, 499, 335, 40, 9, Muted);
        footer.Cursor = Cursors.Hand;
        footer.Click += (o, e) => Open(Sources.Wiki);
        back = ButtonAt(this, "Cancel", 386, 496, 112, 46, () => { if (stop != null) { stop.Cancel(); back.Enabled = false; } else if (page == 1) LocationPage(); else Close(); });
        next = ButtonAt(this, "Continue", 512, 496, 220, 46, async () => { try { await Advance(); } catch (Exception ex) { Info(ex.Message); } }, true);

        path.TextChanged += (o, e) => UpdatePath();
        FormClosing += (o, e) => { if (locked && page == 3) e.Cancel = true; if (stop != null) { e.Cancel = true; stop.Cancel(); } };
        if (refreshOnShow)
            Shown += async (o, e) => { loading = sources.Refresh(); await loading; if (!IsDisposed) footer.Text = sources.Status; };
        LocationPage();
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
            g.FillRectangle(brush, 38, 95, Math.Min(3, page + 1) * 231, 3);
        }
        using (var pen = new Pen(Card, 2))
        {
            g.DrawLine(pen, 38 + Math.Min(3, page + 1) * 231, 96, 732, 96);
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
    void Open(string address)
    {
        try
        {
            Process.Start(new ProcessStartInfo(address) { UseShellExecute = true, WorkingDirectory = File.Exists(address) ? Path.GetDirectoryName(address) : Environment.CurrentDirectory });
        }
        catch (Exception ex) { Info(ex.Message); }
    }
    void StartPage(int n, string name, string title, string action)
    {
        body.Controls.Clear();
        page = n;
        step.Text = "0" + (n + 1) + "    /    " + name;
        next.Text = action;
        back.Text = n == 1 ? "Back" : n == 2 ? "Stop" : "Close";
        back.Enabled = true;
        next.Enabled = true;
        Invalidate();
        LabelAt(body, title, 0, 0, 690, 46, 21, Color.White, true);
    }
    Label preview;
    void LocationPage()
    {
        StartPage(0, "LOCATION", "Choose an install folder", "Check files   →");
        LabelAt(body, "Pick an internal drive. Setup creates two separate folders and keeps existing installs.", 1, 52, 690, 46, 11, Muted);
        var box = Put(body, new Panel { BackColor = Card }, 2, 102, 555, 48);
        Put(box, path, 14, 12, 526, 26);
        ButtonAt(body, "Browse…", 568, 102, 124, 48, () =>
        {
            using (var dialog = new FolderBrowserDialog { Description = "Choose a parent folder for Anomaly and GAMMA", SelectedPath = path.Text })
                if (dialog.ShowDialog(this) == DialogResult.OK)
                    path.Text = dialog.SelectedPath;
        });
        preview = LabelAt(body, "", 3, 163, 688, 85, 10, Mint);
        UpdatePath();
        ButtonAt(body, cli == null ? "Automatic install…" : "Use official launcher", 3,237,205,36, () => {
            if (cli != null) cli = null;
            else using (var picker = new OpenFileDialog {Title="Choose a trusted FaithBeam stalker-gamma.exe",Filter="GAMMA CLI|stalker-gamma.exe"})
            {
                if (picker.ShowDialog(this) != DialogResult.OK) return;
                cli = picker.FileName;
            }
            LocationPage();
        });
        LabelAt(body,cli == null ? "Optional • Requires FaithBeam’s stalker-gamma.exe" : Path.GetFileName(cli) + " • Fresh install only • 150 GB",220,243,465,35,10,Muted);
        if (cli == null) Put(body, cleanup,4,284,687,32);
        else {
            next.Text = "Install   →";
            LabelAt(body,"The CLI downloads Anomaly, configures MO2 and installs mods. Local archives are skipped.",3,284,680,48,10,Mint);
        }
        LabelAt(body,"Official mode uses your archives and attempts DX11 first launch on fresh installs.",3,325,680,26,9,Muted);
    }
    void UpdatePath()
    {
        try
        {
            string r = Install.Validate(path.Text);
            preview.ForeColor = Mint;
            preview.Text = Path.Combine(r, "Anomaly") + "\n" + Path.Combine(r, "GAMMA") + "\n" + (new DriveInfo(Path.GetPathRoot(r)).AvailableFreeSpace / 1e9).ToString("0") + " GB free";
        }
        catch (Exception e) { preview.ForeColor = Gold; preview.Text = e.Message; }
    }
    void Choose(int i)
    {
        using (var d = new OpenFileDialog { Title = "Select " + packs[i].Name, Filter = "7-Zip archives|*.7z", CheckFileExists = true })
        {
            if (d.ShowDialog(this) == DialogResult.OK)
            {
                packs[i].Selected = d.FileName;
                FilesPage();
            }
        }
    }
    void FilesPage()
    {
        StartPage(1, "ARCHIVES", "Review game files", "Start setup   →");
        LabelAt(body, "Setup checks SHA-256 before extracting. Use Browse for renamed files or other folders.", 2, 48, 690, 36, 10, Muted);
        for (int i = 0; i < 2; i++)
        {
            int k = i;
            var p = packs[i];
            p.Existing = Install.Exists(root, p);
            var row = Put(body, new Panel { BackColor = Card }, 2, 86 + i * 91, 690, 82);
            LabelAt(row, p.Name, 15, 10, 180, 29, 12, Color.White, true);
            string f = p.Detect(root);
            LabelAt(row, p.Existing ? "Already extracted" : f != null ? "Local file" : "Download  ·  " + (p.Size / 1e9).ToString("0.0") + " GB", 198, 13, 258, 25, 10, p.Existing || f != null ? Mint : Gold, true);
            LabelAt(row, p.Existing ? Path.Combine(root, p.Folder) : f ?? p.FileName, 15, 44, 446, 27, 9, Muted);
            if (!p.Existing)
            {
                if (f != null)
                    ButtonAt(row, "New copy", 352, 9, 101, 28, () =>
                    {
                        // Only change the source. Leave the user's local file untouched.
                        p.Selected = null;
                        p.ForceDownload = true;
                        FilesPage();
                    });
                ButtonAt(row, "Website", 467, 22, 101, 38, () => Open(sources.Links[k == 0 ? 0 : mirror]));
                ButtonAt(row, "Browse…", 578, 22, 100, 38, () => Choose(k));
            }
        }
        LabelAt(body, "GAMMA mirror", 3, 280, 141, 30, 10, Color.White, true);
        // Keep the review page alive while Windows processes the selection.
        var picker = Put(body, new ComboBox
        {
            Name = "GammaMirror",
            AccessibleName = "GAMMA mirror",
            DropDownStyle = ComboBoxStyle.DropDownList,
            FlatStyle = FlatStyle.Flat,
            Font = new Font("Segoe UI", 11, FontStyle.Bold),
            ForeColor = Color.White,
            BackColor = Card
        }, 147, 277, 158, 30);
        picker.Items.AddRange(hosts);
        picker.SelectedIndex = mirror - 1;
        picker.SelectedIndexChanged += (o, e) =>
        {
            if (picker.SelectedIndex >= 0)
                mirror = picker.SelectedIndex + 1;
        };
        ButtonAt(body, "Rescan", 320, 273, 101, 35, () => { foreach (var p in packs) p.ForceDownload = false; FilesPage(); });
        ButtonAt(body, "Guide ↗", 432, 273, 110, 35, () => Open(Sources.Wiki));
        ButtonAt(body, "Refresh links", 553, 273, 138, 35, async () => { if (loading != null && !loading.IsCompleted) return; footer.Text = "Refreshing links…"; loading = sources.Refresh(); await loading; if (!IsDisposed) footer.Text = sources.Status; });
        LabelAt(body, "For manual downloads, save to Downloads and rescan or select the archive.", 2, 321, 690, 30, 9, Muted);
        if (packs.All(p => p.Existing))
            next.Text = "Continue   →";
    }


    readonly HashSet<string> owned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    string Download(Package p)
    {
        int index = p == packs[0] ? 0 : mirror;
        if (index > 1)
        {
            Open(sources.Links[index]);
            Info("Download GAMMA RC3 from " + hosts[index - 1] + " in your browser. Once it finishes, select the .7z file. You can also return to Review and rescan Downloads.");
            using (var pick = new OpenFileDialog { Filter = "7-Zip archives|*.7z", CheckFileExists = true })
            {
                if (pick.ShowDialog(this) != DialogResult.OK)
                    throw new OperationCanceledException();
                p.Selected = pick.FileName;
                return p.Selected;
            }
        }
        string pageUrl = index == 1 ? sources.MediaPage ?? sources.Links[1] : sources.Links[index];
        using (var window = new MirrorWindow(pageUrl, p, root))
        {
            if (window.ShowDialog(this) != DialogResult.OK)
            {
                if (File.Exists(window.Target))
                    try
                    {
                        File.Delete(window.Target);
                    }
                    catch { }
                throw new OperationCanceledException();
            }
            owned.Add(window.Target);
            p.Selected = window.Target;
            return window.Target;
        }
    }
    static bool Running()
    {
        foreach (var proc in Process.GetProcesses())
            using (proc)
                try { if (proc.ProcessName.StartsWith("AnomalyDX",StringComparison.OrdinalIgnoreCase)) return true; }
                catch (InvalidOperationException) { }
        return false;
    }
    async Task FirstRun(CancellationToken token, Label detail, bool fresh)
    {
        string game = Path.Combine(root, "Anomaly");
        string file = Path.Combine(game, @"appdata\user.ltx");
        if (Running()) throw new Exception("Close Anomaly before continuing.");
        if (Automation.Settings(file)) return;
        detail.Text = "Waiting for Anomaly settings. If the menu stays open, quit normally.\nStop leaves the game running.";
        if (fresh)
        {
            try
            {
                if (await Automation.Launch(game,token,s => detail.Text = s) && !Running()) return;
            }
            catch (System.ComponentModel.Win32Exception ex) { Info(ex.Message); }
            catch (IOException ex) { Info(ex.Message); }
        }
        token.ThrowIfCancellationRequested();
        if (!Running() && MessageBox.Show(this, "Start Anomaly Launcher? Click Play, reach the menu and quit normally.", "Manual first run", MessageBoxButtons.OKCancel) == DialogResult.OK)
            Open(Path.Combine(game,packs[0].Exe));
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (MessageBox.Show(this, "Quit Anomaly from its menu, then click OK to check appdata\\user.ltx.", "Manual first run", MessageBoxButtons.OKCancel) != DialogResult.OK)
                throw new OperationCanceledException();
            if (!Running() && Automation.Settings(file)) return;
            Info("The game is still open or the settings file is missing or incomplete.");
        }
    }

    string cli;
    async Task Automatic()
    {
        if (Running()) throw new Exception("Close Anomaly first.");
        if (new DriveInfo(Path.GetPathRoot(root)).AvailableFreeSpace < 150000000000L)
            throw new Exception("Allow 150 GB free for automatic installation.");
        if (new[]{"Anomaly","GAMMA","Cache",".gamma-setup"}.Any(k => Directory.Exists(Path.Combine(root,k)) || File.Exists(Path.Combine(root,k))))
            throw new Exception("Automatic mode needs a fresh destination without Anomaly, GAMMA, Cache or .gamma-setup folders.");
        var missing = Install.Missing();
        if (missing.Count > 0 && MessageBox.Show(this, "Could not confirm " + String.Join(", ",missing) + ". Continue?", "Runtime check",MessageBoxButtons.YesNo) != DialogResult.Yes) return;
        locked = true;
        try
        {
            Directory.CreateDirectory(root);
            StartPage(3,"AUTOMATIC","Setting up GAMMA","Working…");
            next.Enabled = back.Enabled = false;
            var status = LabelAt(body,"Creating an isolated CLI profile…",3,80,680,55,14,Gold,true);
            var detail = LabelAt(body,"",3,145,680,128,10,Muted);
            LabelAt(body,"To interrupt the install, press Ctrl+C in the CLI console. Partial files stay on disk.",3,288,680,60,10,Muted);
            IProgress<string> progress = new Progress<string>(msg => { if (!detail.IsDisposed) detail.Text = msg; });
            string args = "config create --anomaly \"" + Path.Combine(root,"Anomaly") + "\" --gamma \"" + Path.Combine(root,"GAMMA") + "\" --cache \"" + Path.Combine(root,"Cache") + "\"";
            await Task.Run(() => {
                Automation.Run(cli,root,args,progress.Report);
                Automation.Run(cli,root,"config",progress.Report,true);
            });
            status.Text = "Installing Anomaly, Mod Organizer and GAMMA mods…";
            await Task.Run(() => Automation.Run(cli,root,"full-install",progress.Report));
            if (!Automation.Installed(root)) throw new Exception("CLI finished but the DX11 game, MO2 configuration or mod files could not be confirmed. Inspect the install before playing.");
            StartPage(4,"READY","GAMMA installed","Open MO2   ↗");
            back.Text = "Close";
            LabelAt(body,"Mod Organizer is configured for " + Path.Combine(root,"Anomaly") + ".\n\nChoose Anomaly (DX11) in Mod Organizer and click Run.",3,80,680,160,12,Mint);
        }
        catch { LocationPage(); throw; }
        finally { locked = false; }
    }
    void Finish()
    {
        StartPage(2, "LAUNCHER", "Finish in GAMMA Launcher", "Open launcher   ↗");
        back.Text = "Close";
        LabelAt(body, "Both game folders are present. The mod download still runs in the official launcher.", 2, 51, 688, 45, 11, Muted);
        string[] titles = { "First Install Initialization", "Install / Update G.A.M.M.A.", "Play through Mod Organizer" };
        string[] notes = { "For a new install, select " + Path.Combine(root, "Anomaly") + " in Mod Organizer, then close it.", "Keep the default options. Wait for “Installation finished” before playing.", "Click Play, choose Anomaly (DX11), then click Run." };
        for (int i = 0; i < 3; i++)
        {
            LabelAt(body, "0" + (i + 1), 3, 99 + i * 78, 48, 30, 13, Gold, true);
            LabelAt(body, titles[i], 49, 99 + i * 78, 630, 30, 12, Color.White, true);
            LabelAt(body, notes[i], 50, 129 + i * 78, 638, 45, 10, Muted);
        }
        LabelAt(body, "Only approve Windows prompts for a launcher you trust.", 3, 332, 674, 23, 9, Muted);
    }
    async Task Advance()
    {
        if (locked)
            return;
        if (page == 0)
        {
            root = Install.Validate(path.Text);
            Install.CheckDrive(root);
            if (cli != null) { await Automatic(); return; }
            foreach (var p in packs)
                p.Existing = Install.Exists(root, p);
            FilesPage();
            return;
        }
        if (page == 4) { Open(Path.Combine(root,"GAMMA","ModOrganizer.exe")); return; }
        if (page == 2)
        {
            var launcher = Path.Combine(root, "GAMMA", packs[1].Exe);
            if (!File.Exists(launcher))
            {
                Info("The launcher has moved. Reopen setup to check the folders.");
                return;
            }
            var v = FileVersionInfo.GetVersionInfo(launcher);
            if (v.FileMajorPart < 8 || v.FileMajorPart == 8 && v.FileMinorPart < 6)
            {
                Info("This launcher predates v8.6. Open the guide and update it before continuing.");
                Open(Sources.Wiki);
                return;
            }
            Open(launcher);
            return;
        }
        locked = true;
        try
        {
            Install.Validate(root);
            var missing = Install.Missing();
            if (missing.Count > 0 && MessageBox.Show(this, "Could not confirm " + String.Join(", ", missing) + ". See Dependencies in the guide. Continue anyway?", "Runtime check", MessageBoxButtons.YesNo) != DialogResult.Yes)
            {
                Open(Sources.Wiki);
                return;
            }
            long needed = packs.All(p => p.Existing) ? 0 : packs[0].Existing ? 120 : 150;
            if (new DriveInfo(Path.GetPathRoot(root)).AvailableFreeSpace < needed * 1000000000L)
                throw new Exception("Allow " + needed + " GB of free space on this drive.");
            Directory.CreateDirectory(root);
            var marker = Path.Combine(root, ".gamma-write-" + Guid.NewGuid().ToString("N"));
            using (var test = new FileStream(marker, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose))
            {
            }
            StartPage(2, "INSTALLATION", "Preparing game files", "Working…");
            next.Enabled = false;
            var status = LabelAt(body, "Checking source files…", 2, 85, 685, 47, 14, Gold, true);
            var meter = Put(body, new Meter(), 4, 145, 681, 9);
            var detail = LabelAt(body, "", 3, 183, 685, 95, 11, Muted);
            LabelAt(body, "Canceling leaves completed game folders and verified downloads in place.", 3, 302, 680, 45, 10, Muted);
            stop = new CancellationTokenSource();
            var token = stop.Token;
            foreach (var p in packs)
            {
                token.ThrowIfCancellationRequested();
                bool fresh = !Install.Exists(root,p);
                if (fresh)
                {
                    string f = p.Detect(root);
                    if (f == null)
                    {
                        if (loading != null)
                            await loading;
                        if (sources.Changed && MessageBox.Show(this, "The wiki no longer lists both known checksums. This installer can only extract its supported versions. Continue looking for those versions?", "Guide changed", MessageBoxButtons.YesNo) != DialogResult.Yes)
                        {
                            Open(Sources.Wiki);
                            throw new OperationCanceledException();
                        }
                        token.ThrowIfCancellationRequested();
                        f = Download(p);
                    }
                    detail.Text = Path.GetFileName(f) + "\n\nDestination   " + Path.Combine(root, p.Folder);
                    var progress = new Progress<Tuple<string, int>>(v =>
                    {
                        if (stop != null && body.Controls.Contains(meter))
                        {
                            status.Text = v.Item1 + "   /   " + v.Item2 + "%";
                            meter.Value = v.Item2;
                            meter.Invalidate();
                        }
                    });
                    await Task.Run(() => Install.Unpack(f, root, p, token, (msg, n) => ((IProgress<Tuple<string, int>>)progress).Report(Tuple.Create(msg, n))));
                    if (owned.Contains(f))
                    {
                        try
                        {
                            if (cleanup.Checked)
                            {
                                File.Delete(f);
                                owned.Remove(f);
                                p.Selected = null;
                            }
                            else
                            {
                                var keep = Path.Combine(root, p.FileName);
                                File.Move(f, keep);
                                p.Selected = keep;
                                owned.Remove(f);
                            }
                        }
                        catch (Exception ex) { Info("Archive kept at " + f + "\n" + ex.Message); }
                    }
                }
                token.ThrowIfCancellationRequested();
                if (p == packs[0])
                {
                    status.Text = "Checking Anomaly first run…";
                    await FirstRun(token,detail,fresh);
                }
            }
            Finish();
        }
        catch (OperationCanceledException) { FilesPage(); }
        catch (Exception e) { Info(e.Message); try { FilesPage(); } catch { LocationPage(); } }
        finally { stop?.Dispose(); stop = null; locked = false; }
    }
}



