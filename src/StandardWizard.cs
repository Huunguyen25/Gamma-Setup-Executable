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

namespace Standard
{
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
    static readonly object ToolLock = new object();
    static bool extractorReady, loaderReady;
    internal static string Extractor()
    {
        lock(ToolLock)
        {
            if(!extractorReady)
            {
                Directory.CreateDirectory(Temp);
                string file=Path.Combine(Temp,"7zr.exe");
                File.WriteAllBytes(file,Read("7zr.exe"));
                Guard.Require(Guard.Digest(file,CancellationToken.None).Equals("256FECA8E274E5DA655E2A284FABAFD9F554365EB164862089DACD4E8276D282",StringComparison.OrdinalIgnoreCase),"Bundled extractor checksum mismatch.");
                extractorReady=true;
            }
            return Path.Combine(Temp,"7zr.exe");
        }
    }
    internal static void PrepareBrowser()
    {
        lock(ToolLock)
        {
            if(loaderReady) return;
            Directory.CreateDirectory(Temp);
            File.WriteAllBytes(Path.Combine(Temp,"WebView2Loader.dll"),Read("WebView2Loader.dll"));
            loaderReady=true;
        }
    }
    internal static void Run()
    {
        AppDomain.CurrentDomain.AssemblyResolve += (o, e) =>
        {
            string n = new AssemblyName(e.Name).Name;
            return n == "Microsoft.Web.WebView2.Core" || n == "Microsoft.Web.WebView2.WinForms" ? Assembly.Load(Read(n + ".dll")) : null;
        };
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
        try { using(var window=new SetupWindow()) Application.Run(window); }
        catch (Exception e) { MessageBox.Show(e.Message, "GAMMA Setup"); }
        finally { try { if(Directory.Exists(Temp)) Directory.Delete(Temp,true); } catch(IOException) {} catch(UnauthorizedAccessException) {} }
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
        string current=LiveSupport.DownloadsDir(root);
        string legacy=LiveSupport.LegacyStandardCache(root);
        foreach(var cache in new[]{current,legacy})
        {
            string pointer=Path.Combine(cache,Folder+"-archive.txt");
            if(File.Exists(pointer))
            {
                try
                {
                    Guard.Plain(cache);
                    Guard.Plain(pointer);
                    string saved=Guard.Child(cache,File.ReadAllText(pointer).Trim());
                    if(File.Exists(saved)){Guard.Plain(saved);return saved;}
                }
                catch(Exception ex) when(ex is IOException || ex is UnauthorizedAccessException || ex is InvalidDataException) {}
            }
            string canonical=Path.Combine(cache,FileName);
            if(File.Exists(canonical)) return canonical;
        }
        // Existing archives outside the new cache remain valid inputs; never move or delete them.
        var candidates=new List<string>{root,Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),"Downloads")};
        if(String.Equals(Path.GetFileName(root),LiveSupport.ParentFolder,StringComparison.OrdinalIgnoreCase))
        {
            string parent=Path.GetDirectoryName(root);
            if(!String.IsNullOrEmpty(parent)) candidates.Add(parent);
        }
        foreach(var dir in candidates)
        {
            string candidate=Path.Combine(dir,FileName);
            if(File.Exists(candidate)) return candidate;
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
    public string Status = "Mirror links checked during archive review";
    static readonly Lazy<HttpClient> client = new Lazy<HttpClient>(() => new HttpClient { Timeout = TimeSpan.FromSeconds(10), MaxResponseContentBufferSize = 2000000 });
    static HttpClient http => client.Value;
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
    public static string Validate(string path) => global::Install.Validate(path);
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
                var si = new ProcessStartInfo(Boot.Extractor(), "x \"" + source + "\" -o\"" + stage + "\" -aos -bsp1 -bso0 -bse0")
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
        Target = Path.Combine(Directory.CreateDirectory(LiveSupport.DownloadsDir(root)).FullName, ".gamma-" + Guid.NewGuid().ToString("N") + ".7z");
        FormClosing += (o, e) => { if (!complete && active != null && active.State == CoreWebView2DownloadState.InProgress) active.Cancel(); };
        Shown += async (o, e) =>
        {
            try
            {
                if (!loaderSet)
                {
                    Boot.PrepareBrowser();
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
class Wizard : SetupView
{
    public static readonly Color Bg = Color.FromArgb(20, 25, 26), Gold = Color.FromArgb(245, 191, 77), Card = Color.FromArgb(33, 40, 41), Muted = Color.FromArgb(171, 186, 184), Mint = Color.FromArgb(136, 214, 173);
    readonly Package[] packs = Package.All();
    readonly Sources sources = new Sources();
    readonly Panel body = new BufferedPanel { Location = new Point(38, 122), Size = new Size(694, 355) };
    readonly TextBox path = new TextBox { Text = Path.Combine(@"C:\Games",LiveSupport.ParentFolder), BackColor = Card, ForeColor = Color.White, BorderStyle = BorderStyle.None, Font = new Font("Segoe UI", 12) };
    readonly CheckBox legacy = new CheckBox { Text = "Resume older installation (use its original folder)", ForeColor = Color.White };
    readonly CheckBox cleanup = new CheckBox { Checked = false, Text = "Remove archives downloaded by this installer after successful extraction", ForeColor = Color.White };
    readonly string[] hosts = { "MediaFire", "Gofile", "MEGA" };
    readonly Button back, next;
    readonly Label footer, step;
    string root; int page;
    CancellationTokenSource stop;
    bool locked;
    Task loading;
    readonly bool refreshSources;
    int mirror = 1;
    public Wizard(bool refreshOnShow = true)
    {
        refreshSources = refreshOnShow;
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
        footer = LabelAt(this, sources.Status, 38, 499, 303, 40, 9, Muted);
        footer.Cursor = Cursors.Hand;
        footer.Click += (o, e) => Open(Sources.Wiki);
        back = ButtonAt(this, "Cancel", 352, 496, 146, 46, () => { if (stop != null) { stop.Cancel(); back.Enabled = false; } else if (page == 1 || page == 2) LocationPage(); else SwitchMode(); });
        next = ButtonAt(this, "Continue", 512, 496, 220, 46, async () => { try { await Advance(); } catch (Exception ex) { Info(ex.Message); } }, true);

        path.TextChanged += (o, e) => DestinationEdited();
        legacy.CheckedChanged += (o,e) => DestinationEdited();
        VisibleChanged += (o,e) => { if(Visible && page==0) UpdatePath(true); };
        HandleCreated += (o,e) => { if(Visible && page==0) UpdatePath(); };
        LocationPage();
        ResumeLayout(false);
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
        CancelLocationCheck();
        ClearPage(body,path,legacy,cleanup);
        page = n;
        step.Text = "0" + (n + 1) + "    /    " + name;
        next.Text = action;
        back.Text = n == 1 ? "Back" : n == 2 ? "Stop" : "Advanced mode";
        back.Enabled = true;
        next.Enabled = true;
        Invalidate();
        LabelAt(body, title, 0, 0, 690, 46, 21, Color.White, true);
    }
    Label preview;
    public override string LocationText => path.Text;
    public override bool LegacySelection => legacy.Checked;
    public override void SetLocation(string input, bool useLegacy)
    {
        if(path.Text!=input) path.Text=input;
        if(legacy.Checked!=useLegacy) legacy.Checked=useLegacy;
    }
    public override bool AllowClose()
    {
        if(stop!=null) { stop.Cancel(); return false; }
        return !locked;
    }
    string ResolvePath() => global::Install.ResolveLocation(path.Text,legacy.Checked);
    void DestinationEdited()
    {
        foreach(var p in packs) { p.Selected=null;p.ForceDownload=false; }
        if(page==0) UpdatePath();
    }
    void LocationPage()
    {
        body.SuspendLayout();
        try
        {
            StartPage(0, "STANDARD", "Standard installation", "Check files   →");
            LabelAt(body, "Recommended: Anomaly + GAMMA RC3. Choose a parent for the STALKER folder.", 1, 48, 690, 44, 11, Muted);
            var box = Put(body, new Panel { BackColor = Card }, 2, 102, 555, 48);
            Put(box, path, 14, 12, 526, 26);
            ButtonAt(body, "Browse…", 568, 102, 124, 48, () =>
            {
                using(var dialog=new FolderBrowserDialog { Description="Choose a drive or parent folder for STALKER", SelectedPath=path.Text })
                    if(dialog.ShowDialog(this)==DialogResult.OK)
                        path.Text=global::Install.PreviewLocation(dialog.SelectedPath,legacy.Checked);
            });
            checkedInput=null;
            preview=LabelAt(body,"",3,155,688,82,10,Mint);
            Put(body,legacy,4,239,687,26);
            Put(body,cleanup,4,269,687,32);
            LabelAt(body,"Allow 150 GB for a fresh install. Local archives are always kept.",3,329,680,26,9,Muted);
            UpdatePath();
        }
        finally { body.ResumeLayout(false); }
    }
    string checkedInput;
    bool checkedLegacy;
    DateTime checkedAt;
    void UpdatePath(bool keepResult=false)
    {
        if(preview==null || preview.IsDisposed || page!=0) return;
        CancelLocationCheck();
        string input=path.Text;
        bool useLegacy=legacy.Checked;
        bool reuse=keepResult && checkedInput==input && checkedLegacy==useLegacy;
        if(reuse && DateTime.UtcNow-checkedAt<TimeSpan.FromSeconds(3)) return;
        try
        {
            if(!reuse)
            {
                checkedInput=null;
                next.Enabled=false;
                string draft=global::Install.PreviewLocation(input,useLegacy);
                preview.ForeColor=Mint;
                preview.Text="Install root: "+draft+"   •   Checking drive…\r\nAnomaly  +  GAMMA  +  .gamma-cache\r\nDownloads: "+LiveSupport.DownloadsDir(draft);
            }
        }
        catch(Exception ex) { preview.ForeColor=Gold;preview.Text=ex.Message;return; }
        ProbeLocation(() =>
        {
            string r=global::Install.ResolveLocation(input,useLegacy);
            string free=(new DriveInfo(Path.GetPathRoot(r)).AvailableFreeSpace/1e9).ToString("0")+" GB free";
            StandardSetup.RequireStandardRoot(r);
            return Tuple.Create(r,free);
        }, result =>
        {
            string r=result.Item1;
            preview.ForeColor=Mint;
            preview.Text="Install root: "+r+"   •   "+result.Item2+"\r\nAnomaly  +  GAMMA  +  .gamma-cache\r\nDownloads: "+LiveSupport.DownloadsDir(r);
            checkedInput=input;checkedLegacy=useLegacy;checkedAt=DateTime.UtcNow;
            next.Enabled=true;
        }, ex => { checkedInput=null;next.Enabled=false;preview.ForeColor=Gold;preview.Text="Install root: "+global::Install.PreviewLocation(input,useLegacy)+"\r\n"+ex.Message; });
    }
    async void RefreshSources()
    {
        if(loading!=null && !loading.IsCompleted) return;
        footer.Text="Checking the GitHub guide…";
        loading=Task.Run(()=>sources.Refresh());
        await loading;
        if(!IsDisposed) footer.Text=sources.Status;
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
        if(refreshSources && loading==null) RefreshSources();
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
        ButtonAt(body, "Refresh links", 553, 273, 138, 35, () => RefreshSources());
        LabelAt(body, "For manual downloads, save to the STALKER cache shown on the location screen or select an existing archive.", 2, 321, 690, 30, 9, Muted);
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
            string destination=Directory.CreateDirectory(LiveSupport.DownloadsDir(root)).FullName;
            Info("Download GAMMA RC3 from " + hosts[index - 1] + " in your browser. Save the archive to:\r\n"+destination+"\r\nThen select the completed .7z file.");
            using (var pick = new OpenFileDialog { InitialDirectory=destination,Filter = "7-Zip archives|*.7z", CheckFileExists = true })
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
            string cache=LiveSupport.DownloadsDir(root);
            string saved=Path.Combine(cache,p.FileName);
            if(File.Exists(saved)) saved=Path.Combine(cache,Guid.NewGuid().ToString("N")+"-"+p.FileName);
            File.Move(window.Target,saved);
            Guard.AtomicWriteAllText(Path.Combine(cache,p.Folder+"-archive.txt"),Path.GetFileName(saved));
            owned.Add(saved);
            p.Selected = saved;
            return saved;
        }
    }
    void Finish(bool ready,string message)
    {
        StartPage(2,ready?"READY":"PAUSED",ready?"G.A.M.M.A. is ready":"Setup needs attention",ready?"Open Mod Organizer":"Resume setup");
        back.Text="Back";
        LabelAt(body,message,3,60,680,155,11,ready?Mint:Muted);
        if(!ready)
        {
            ButtonAt(body,"Open official launcher",3,242,220,44,()=>StandardSetup.OpenLauncher(root));
            ButtonAt(body,"Installation guide",235,242,180,44,()=>Open(Sources.Wiki));
            ButtonAt(body,"Confirm finished…",428,242,238,44,()=>{
                if(MessageBox.Show(this,"Did the official GAMMA launcher report Installation finished? Setup will also verify the profile and enabled mod folders.","Verify official launcher result",MessageBoxButtons.YesNo)!=DialogResult.Yes) return;
                StandardSetup.ConfirmComplete(root);
                Finish(true,"Official launcher completion confirmed and enabled mod folders verified. Open Mod Organizer to play Anomaly (DX11).");
            });
        }
        else ButtonAt(body,"Open game folder",3,242,220,44,()=>Process.Start(new ProcessStartInfo(root){UseShellExecute=true}));
    }
    async Task Advance()
    {
        if (locked)
            return;
        if (page == 0)
        {
            root = ResolvePath();
            locked=true;
            next.Enabled=false;back.Enabled=false;body.Enabled=false;
            try
            {
                string candidate=root;
                await Task.Run(() =>
                {
                    StandardSetup.RequireStandardRoot(candidate);
                    Install.CheckDrive(candidate);
                    foreach(var p in packs) p.Existing=Install.Exists(candidate,p);
                });
                path.Text=root;
                FilesPage();
            }
            finally { locked=false;body.Enabled=true;back.Enabled=true; if(page==0) UpdatePath(); }
            return;
        }
        if(page==2)
        {
            if(next.Text=="Open Mod Organizer")
            {
                StandardSetup.LaunchMo2(root);
                return;
            }
            FilesPage();
            return;
        }
        locked = true;
        FileStream installLock=null;
        try
        {
            Install.Validate(root);
            StandardSetup.RequireStandardRoot(root);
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
            installLock=new FileStream(Path.Combine(root,".gamma-install.lock"),FileMode.CreateNew,FileAccess.Write,FileShare.None,1,FileOptions.DeleteOnClose);
            StandardSetup.MarkStandardRoot(root);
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
                if (!Install.Exists(root, p))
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
                            else owned.Remove(f);
                        }
                        catch (Exception ex) { Info("Archive kept at " + f + "\n" + ex.Message); }
                    }
                }
                token.ThrowIfCancellationRequested();
            }
            var autoProgress=new Progress<string>(msg=>{if(!IsDisposed && body.Controls.Contains(status)){status.Text=msg;detail.Text="The official launcher handles network downloads. Stop pauses monitoring without killing it.";meter.Value=0;meter.Invalidate();}});
            try
            {
                var result=await Task.Run(()=>StandardSetup.Automate(root,token,msg=>((IProgress<string>)autoProgress).Report(msg)));
                Finish(result.Ready,result.Message);
            }
            catch(Exception ex) when(!token.IsCancellationRequested)
            {
                Finish(false,"Automatic initialization paused: "+ex.Message+"\r\nUse the official launcher or resume. Existing files are preserved.");
            }
        }
        catch (OperationCanceledException)
        {
            if(packs.All(p=>Install.Exists(root,p))) Finish(false,"Setup monitoring stopped. The official launcher, if running, has been left open. Resume to continue monitoring or confirm completion.");
            else FilesPage();
        }
        catch (Exception e) { Info(e.Message); try { FilesPage(); } catch { LocationPage(); } }
        finally { installLock?.Dispose(); stop?.Dispose(); stop = null; locked = false; }
    }
}




}
