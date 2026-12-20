using System;
using System.IO;
using System.Net;
using System.Linq;

using System.Text.RegularExpressions;
using System.Diagnostics;
using System.Drawing;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Security.Cryptography;
using System.Collections.Generic;
using System.Web.Script.Serialization;

class Sources
{
    public const string Wiki = "https://github.com/Grokitach/Stalker_GAMMA/wiki/Installing-GAMMA";
    public const string Raw = "https://raw.githubusercontent.com/wiki/Grokitach/Stalker_GAMMA/Installing-GAMMA.md";
    public string[] names = { "Anomaly-1.5.3-Full.2.7z", "GAMMA RC3.7z" };
    public string[] hashes = { "E564D9110E673EACFA5604B0837F6E6208EAE4CD46CD5682326ED59F931527AE",
                               "2CEDA1782B0B7737747C16974F1FE014BC1915CAF1B08A1CBA71E7950485192D" };
    public string[] hosts = { "www.moddb.com", "www.mediafire.com", "gofile.io", "mega.nz" };
    public string[] pages = { "https://www.moddb.com/mods/stalker-anomaly/downloads/stalker-anomaly-153",
                              "https://www.mediafire.com/folder/agyul0e6fbban/STALKER_GAMMA",
                              "https://gofile.io/d/Y8NnGS", "https://mega.nz/folder/xeUC3TJa#D2tWBrPrKi64Kq_S4CCYrg" };
    public void Update(string md)
    {
        for (int i = 0; i < 2; i++)
        {
            Match m = Regex.Match(md, @"(?im)^\|\s*" + Regex.Escape(names[i]) + @"\s*\|\s*\x60?([a-f0-9]{64})\b");
            if (!m.Success || m.Groups[1].Value.ToUpperInvariant() != hashes[i])
                throw new InvalidDataException(
                    "The wiki version, checksum or table changed. Check the guide before using a newer setup.");
        }
        for (int i = 0; i < 4; i++)
        {
            string row = new[] { "Moddb direct download", "Mediafire", "Gofile", "MEGA" }[i];
            var m = Regex.Match(md, @"(?im)^\|\s*" + row + @"\s*\|\s*(https://[^\s|]+)");
            Uri u;
            if (m.Success && Uri.TryCreate(m.Groups[1].Value, UriKind.Absolute, out u) && u.Host == hosts[i] &&
                u.IsDefaultPort && u.UserInfo == "")
                pages[i] = u.AbsoluteUri;
        }
    }
    CookieContainer cookies = new CookieContainer();
    public HttpWebResponse Get(string url, string referer = null)
    {
        var r = (HttpWebRequest)WebRequest.Create(url);
        r.UserAgent = "GammaWizard/1.0 (Windows)";
        r.CookieContainer = cookies;
        r.Timeout = 20000;
        r.ReadWriteTimeout = 30000;
        r.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;
        if (referer != null)
            r.Referer = referer;
        var res = (HttpWebResponse)r.GetResponse();
        if (res.ResponseUri.Scheme != "https")
        {
            res.Close();
            throw new IOException("Insecure redirect.");
        }
        return res;
    }
    public string Page(string url, string from = null)
    {
        using (var res = Get(url, from)) using (var sr = new StreamReader(res.GetResponseStream()))
        {
            char[] buf = new char[3000000];
            int n = sr.ReadBlock(buf, 0, buf.Length);
            if (n == buf.Length)
                throw new IOException("Unexpected page size.");
            return new string(buf, 0, n);
        }
    }
    public static IEnumerable<string> Links(string html, string origin, string domain)
    {
        foreach (Match m in Regex.Matches(html, @"(?i)\bhref\s*=\s*[""']([^""']+)[""']"))
        {
            Uri u;
            if (Uri.TryCreate(new Uri(origin), WebUtility.HtmlDecode(m.Groups[1].Value), out u) &&
                u.Scheme == "https" && u.IsDefaultPort && u.UserInfo == "" &&
                (u.Host == domain || u.Host.EndsWith("." + domain, StringComparison.Ordinal)))
                yield return u.AbsoluteUri;
        }
    }
    public static string ModLink(string html, string page)
    {
        var links = Links(html, page, "moddb.com");
        return links.FirstOrDefault(x => new Uri(x).AbsolutePath.StartsWith("/downloads/mirror/")) ??
               links.FirstOrDefault(x => new Uri(x).AbsolutePath.StartsWith("/downloads/start/"));
    }
    public static string MediaKey(string json)
    {
        dynamic data = new JavaScriptSerializer().DeserializeObject(json);
        foreach (var f in data["response"]["folder_content"]["files"])
            if (Regex.IsMatch((string)f["filename"], @"(?i)^GAMMA[ _]RC3\.7z$") &&
                Regex.IsMatch((string)f["quickkey"], "^[a-z0-9]+$"))
                return f["quickkey"];
        throw new IOException("RC3 missing from MediaFire.");
    }
    public string Resolve(int i, out string from)
    {
        from = pages[i];
        if (i == 0)
        {
            string link = ModLink(Page(from, Wiki), from);
            if (link != null && new Uri(link).AbsolutePath.StartsWith("/downloads/start/"))
            {
                string html = Page(link, from);
                from = link;
                link = ModLink(html, from);
            }
            if (link != null && new Uri(link).AbsolutePath.StartsWith("/downloads/mirror/"))
                return link;
            throw new IOException("ModDB needs a browser.");
        }
        var key = Regex.Match(from, @"/folder/([a-zA-Z0-9]+)").Groups[1].Value;
        string id;
        try
        {
            id = MediaKey(Page("https://www.mediafire.com/api/1.5/folder/get_content.php?folder_key=" + key +
                               "&content_type=files&response_format=json"));
        }
        catch (Exception)
        {
            if (key != "agyul0e6fbban")
                throw;
            id = "xgldcs2qbzpcz20";
        }
        from = "https://www.mediafire.com/file_premium/" + id + "/GAMMA_RC3.7z/file";
        var direct = Links(Page(from, pages[1]), from, "mediafire.com")
                         .FirstOrDefault(x => Regex.IsMatch(new Uri(x).Host, @"^download\d*\.mediafire\.com$"));
        if (direct == null)
            throw new IOException("MediaFire needs a browser.");
        return direct;
    }
    public static string Digest(Stream input, Action<long> progress)
    {
        using (var sha = SHA256.Create())
        {
            byte[] b = new byte[1048576];
            int n;
            while ((n = input.Read(b, 0, b.Length)) > 0)
            {
                sha.TransformBlock(b, 0, n, b, 0);
                progress(input.Position);
            }
            sha.TransformFinalBlock(b, 0, 0);
            return BitConverter.ToString(sha.Hash).Replace("-", "");
        }
    }
}

class Wizard : Form
{
    Sources src = new Sources();
    TextBox root;
    Button start, stop, browse;
    Label status, details;
    ProgressBar bar;
    string[] picked = new string[2];
    Button[] files = new Button[2], mirrors = new Button[4];
    volatile bool cancel;
    bool busy;
    Color gold = Color.FromArgb(237, 183, 84), muted = Color.FromArgb(179, 191, 197);
    Label Line(string s, int x, int y, int w, int h, float size, Color c)
    {
        var l = new Label { Text = s,
                            Left = x,
                            Top = y,
                            Width = w,
                            Height = h,
                            ForeColor = c,
                            Font = new Font("Segoe UI", size),
                            UseMnemonic = false };
        Controls.Add(l);
        return l;
    }
    Button Btn(string s, int x, int y, int w, Action click)
    {
        var b = new Button { Text = s,
                             Left = x,
                             Top = y,
                             Width = w,
                             Height = 36,
                             FlatStyle = FlatStyle.Flat,
                             BackColor = Color.FromArgb(48, 58, 63) };
        b.FlatAppearance.BorderSize = 0;
        b.Click += delegate
        {
            try
            {
                click();
            }
            catch (Exception e)
            {
                MessageBox.Show(e.Message);
            }
        };
        Controls.Add(b);
        return b;
    }
    void Open(string url)
    {
        Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
    }
    Wizard()
    {
        Text = "GAMMA   /   Community setup";
        Font = new Font("Segoe UI", 10);
        BackColor = Color.FromArgb(23, 29, 32);
        ForeColor = Color.WhiteSmoke;
        ClientSize = new Size(666, 554);
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        Line("S.T.A.L.K.E.R.    /    UNOFFICIAL SETUP", 28, 22, 430, 22, 9, gold);
        Line("GAMMA   RC3", 25, 42, 420, 52, 25, ForeColor);
        Btn("GitHub guide", 505, 35, 132, () => Open(Sources.Wiki));
        Line("01     Install location", 28, 109, 540, 28, 12, ForeColor);
        root = new TextBox { Left = 30,
                             Top = 151,
                             Width = 459,
                             Text = @"C:\Games",
                             Font = new Font("Segoe UI", 12),
                             BackColor = BackColor,
                             ForeColor = ForeColor };
        Controls.Add(root);
        browse = Btn("Browse…", 505, 146, 132, delegate {
            using (var d = new FolderBrowserDialog {
                Description = "Choose a parent folder on an internal drive"
            }) if (d.ShowDialog() == DialogResult.OK) root.Text = d.SelectedPath;
        });
        Line(@"Creates \Anomaly and \GAMMA here. Allow 150 GB minimum, ideally 175–200 GB.", 28, 193, 620, 30, 10,
             muted);
        Line("02     Archives", 28, 232, 580, 30, 12, ForeColor);
        for (int j = 0; j < 2; j++)
        {
            int i = j, y = 271 + i * 47;
            Line(i == 0 ? "Anomaly 1.5.3" : "GAMMA RC3", 28, y + 7, 140, 25, 10, ForeColor);
   files[i]=Btn("Use local .7z",505,y,132,delegate{
    using(var d=new OpenFileDialog{Filter="7-Zip archive|*.7z",Title="Select "+src.names[i]}){
     if(d.ShowDialog()==DialogResult.OK){picked[i]=d.FileName;files[i].Text="Change .7z";details.Text=d.FileName;
        }
    }
});
}
for (int j = 0; j < 4; j++)
{
    int i = j;
    mirrors[i] = Btn(new[] { "ModDB", "MediaFire", "Gofile", "MEGA" }[i], 177 + Math.Max(0, i - 1) * 108,
                     i == 0 ? 271 : 318, 101, () => Open(src.pages[i]));
}
status = Line("Ready to check GitHub and download missing files", 28, 378, 615, 31, 11, gold);
bar = new ProgressBar { Left = 30, Top = 414, Width = 607, Height = 7 };
Controls.Add(bar);
details = Line("Setup removes its own archives after extraction. It asks before deleting local files.", 28, 431, 610,
               55, 10, muted);
stop = Btn("Cancel", 355, 493, 106,
           () =>
           {
               cancel = true;
               stop.Enabled = false;
               status.Text = "Stopping after the current operation…";
           });
stop.Enabled = false;
start = Btn("Start setup", 472, 493, 165, Run);
start.BackColor = gold;
start.ForeColor = BackColor;
FormClosing += (s, e) =>
{
    if (busy)
    {
        cancel = true;
        e.Cancel = true;
        status.Text = "Stopping safely…";
    }
};
}
void Check()
{
    if (cancel)
        throw new OperationCanceledException();
}
void ShowStep(string title, string note, int percent = 0)
{
    Invoke(new Action(delegate {
        status.Text = title;
        details.Text = note;
        bar.Value = percent;
    }));
}
void Prompt(string msg)
{
    Check();
    if ((DialogResult)Invoke(new Func<DialogResult>(
            () => MessageBox.Show(this, msg, "GAMMA setup", MessageBoxButtons.OKCancel))) != DialogResult.OK)
        throw new OperationCanceledException();
}
async void Run()
{
    if (busy)
        return;
    busy = true;
    cancel = false;
    stop.Enabled = true;
    var controls = files.Concat(mirrors).Cast<Control>().Concat(new Control[] { start, browse, root }).ToArray();
    foreach (var c in controls)
        c.Enabled = false;
    string dir = root.Text.Trim();
    try
    {
        await Task.Run(() => Install(dir));
        start.Text = "Open launcher";
    }
    catch (OperationCanceledException)
    {
        ShowStep("Setup stopped", "Completed folders and local archives are preserved.");
    }
    catch (Exception ex)
    {
        ShowStep("Setup paused", ex.Message);
        MessageBox.Show(this, ex.Message, "Setup paused");
        start.Text = "Retry";
    }
    finally
    {
        busy = false;
        stop.Enabled = false;
        foreach (var c in controls)
            c.Enabled = true;
    }
}
void Progress(string title, long done, long total)
{
    Check();
    int p = total > 0 ? (int)Math.Min(100, 100 * done / total) : 0;
    ShowStep(title,
             String.Format("{0:N1} MB   {1}", done / 1e6,
                           total > 0 ? " / " + (total / 1e6).ToString("N1") + " MB    " + p + "%" : ""),
             p);
}
void Download(string url, string referer, string path, long max, string name)
{
    Check();
    using (var res = src.Get(url, referer)) using (var input = res.GetResponseStream()) using (
        var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write))
    {
        if (res.ContentType.StartsWith("text/") || res.ContentLength > max)
            throw new IOException("Unexpected download.");
        byte[] b = new byte[131072];
        int n;
        var clock = Stopwatch.StartNew();
        while ((n = input.Read(b, 0, b.Length)) > 0)
        {
            Check();
            if (file.Length + n > max)
                throw new IOException("Download too large.");
            file.Write(b, 0, n);
            if (clock.ElapsedMilliseconds > 200)
            {
                Progress("Downloading " + name, file.Length, res.ContentLength);
                clock.Restart();
            }
        }
        if (res.ContentLength >= 0 && file.Length != res.ContentLength)
            throw new IOException("Incomplete download.");
    }
}
string Extractor(string temp)
{
    foreach (var key in new[] { "ProgramW6432", "ProgramFiles", "ProgramFiles(x86)" })
    {
        var baseDir = Environment.GetEnvironmentVariable(key);
        if (String.IsNullOrEmpty(baseDir))
            continue;
        var exe = Path.Combine(baseDir, "7-Zip", "7z.exe");
        if (File.Exists(exe))
            return exe;
    }
    string tool = Path.Combine(temp, "7zr.exe");
    ShowStep("Getting the 7-Zip extractor", "Verifying the portable tool before use.");
    try
    {
        Download("https://7-zip.org/a/7zr.exe", null, tool, 4000000, "7-Zip");
        using (
            var f = File.OpenRead(
                tool)) if (Sources.Digest(f, x => Check()) !=
                           "256FECA8E274E5DA655E2A284FABAFD9F554365EB164862089DACD4E8276D282") throw new IOException();
        return tool;
    }
    catch (IOException)
    {
        throw new IOException(
            "Portable extractor unavailable or updated. Install 7-Zip from https://7-zip.org and retry.");
    }
    catch (WebException)
    {
        throw new IOException("Install 7-Zip from https://7-zip.org and retry.");
    }
}
internal static void Extract(string exe, string path, string dest, string marker, Func<bool> stopping,
                             Action<string, string, int> report)
{
    Action Check = () =>
    {
        if (stopping())
            throw new OperationCanceledException();
    };
    string stage = dest + ".partial-" + Guid.NewGuid().ToString("N");
    report("Extracting " + Path.GetFileName(dest), "7-Zip is working. This can take several minutes.", 0);
    var info = new ProcessStartInfo(exe, "x -t7z -y -aoa -bsp1 -bso0 -bse0 \"" + path + "\" -o\"" + stage +
                                             "\"") { UseShellExecute = false, CreateNoWindow = true,
                                                       RedirectStandardOutput = true, RedirectStandardInput = true,
                                                       WorkingDirectory = Path.GetDirectoryName(exe) };
    try
    {
        using (var p = Process.Start(info))
        {
            p.StandardInput.Close();
            int pct = 0;
            p.OutputDataReceived += (s, e) =>
            {
                if (e.Data == null)
                    return;
                var m = Regex.Match(e.Data, @"(\d{1,3})%");
                if (m.Success)
                    Interlocked.Exchange(ref pct, Math.Min(100, int.Parse(m.Groups[1].Value)));
            };
            p.BeginOutputReadLine();
            while (!p.WaitForExit(500))
            {
                if (stopping())
                {
                    try
                    {
                        p.Kill();
                    }
                    catch (InvalidOperationException)
                    {
                    }
                    p.WaitForExit();
                    Check();
                }
                report("Extracting " + Path.GetFileName(dest), "Writing to a temporary folder on the selected drive…",
                       pct);
            }
            p.WaitForExit();
            Check();
            if (p.ExitCode != 0 || !File.Exists(Path.Combine(stage, marker)))
                throw new IOException("Extraction failed. Check disk space, 7-Zip and archive layout.");
        }
        if (Directory.Exists(dest))
            Directory.Delete(dest, false);
        Directory.Move(stage, dest);
    }
    finally
    {
        if (Directory.Exists(stage))
            Directory.Delete(stage, true);
    }
}
void Prepare(int i, string tool, string work, string dest, string marker)
{
    string path = picked[i], name = src.names[i];
    bool owned = path == null;
    if (owned)
    {
        path = Path.Combine(work, name);
        ShowStep("Finding " + name, "Checking for a fresh download link…");
        try
        {
            string from;
            string url = src.Resolve(i, out from);
            Download(url, from, path, 18000000000L, name);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception e)
        {
            throw new IOException(e.Message + "\nDownload " + name +
                                  " using a mirror above, then choose Use local .7z and Retry.");
        }
    }
    ShowStep("Checking SHA-256", name);
    using (var f = File.OpenRead(path))
    {
        var timer = Stopwatch.StartNew();
        string hash = Sources.Digest(f, x =>
                                        {
                                            Check();
                                            if (timer.ElapsedMilliseconds > 200)
                                            {
                                                Progress("Verifying " + name, x, f.Length);
                                                timer.Restart();
                                            }
                                        });
        if (hash != src.hashes[i])
            throw new IOException(
                "SHA-256 mismatch for " + name +
                ". Try another mirror and choose the correct .7z. Nothing from this archive was extracted.");
        Check();
        Extract(tool, path, dest, marker, () => cancel, ShowStep);
    }
    if (owned)
        File.Delete(path);
    else if ((DialogResult)Invoke(new Func<DialogResult>(
                 () => MessageBox.Show(
                     this, "Extraction succeeded. Permanently delete this local archive to save space?\n\n" + path,
                     "Optional cleanup", MessageBoxButtons.YesNo, MessageBoxIcon.Question,
                     MessageBoxDefaultButton.Button2))) == DialogResult.Yes)
    {
        File.Delete(path);
        picked[i] = null;
        Invoke(new Action(() => files[i].Text = "Use local .7z"));
    }
}
static bool Inside(string path, string parent)
{
    return !String.IsNullOrEmpty(parent) &&
           (path.TrimEnd('\\') + "\\").StartsWith(parent.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);
}
void Install(string input)
{
    if (!Regex.IsMatch(input, @"^[A-Za-z]:\\") || input.Substring(2).Contains(":"))
        throw new IOException(@"Choose a local path such as D:\Games.");
    string dir = Path.GetFullPath(input);
    var disk = new DriveInfo(Path.GetPathRoot(dir));
    if (disk.DriveType != DriveType.Fixed || disk.DriveFormat == "FAT32" ||
        Regex.IsMatch(dir, @"(?i)\\(users|windows|program files( \(x86\))?|programdata|onedrive[^\\]*)(\\|$)") ||
        Inside(dir, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)) ||
        Inside(dir, Environment.GetEnvironmentVariable("OneDrive")))
        throw new IOException(@"Use an internal drive outside protected or synced folders, e.g. D:\Games.");
    string[] dest = { Path.Combine(dir, "Anomaly"), Path.Combine(dir, "GAMMA") };
    string[] marker = { "AnomalyLauncher.exe", @".Grok's Modpack Installer\G.A.M.M.A. Launcher.exe" };
    string game = Path.Combine(dest[0], marker[0]), pack = Path.Combine(dest[1], marker[1]);
    for (int i = 0; i < 2; i++)
    {
        if (Directory.Exists(dest[i]) &&
            ((File.GetAttributes(dest[i]) & FileAttributes.ReparsePoint) != 0 ||
             (!File.Exists(Path.Combine(dest[i], marker[i])) && Directory.EnumerateFileSystemEntries(dest[i]).Any())))
            throw new IOException("Existing folder preserved. Choose a clean location. " + dest[i]);
    }
    bool hasGame = File.Exists(game), hasPack = File.Exists(pack);
    if (hasGame || hasPack)
        Prompt("Reuse existing folders only if you trust their executables. Existing files cannot be verified. " +
               "Confirm Anomaly is clean 1.5.3 for a new install.\n\n" +
               dir);
    if (!hasGame || !hasPack)
    {
        if (disk.AvailableFreeSpace < (!hasGame && !hasPack ? 150L : hasGame ? 130L : 28L) * 1000000000L)
            throw new IOException("Insufficient free space. Allow 150 GB for a fresh setup.");
        ShowStep("Checking GitHub", "Comparing archive names and published checksums…");
        string md = null;
        try
        {
            md = src.Page(Sources.Raw);
        }
        catch (WebException)
        {
            Prompt("GitHub is unavailable. Use the bundled 1.5.3 / RC3 mirror list and checksums?");
        }
        if (md != null)
            src.Update(md);
        Check();
        string work = Path.Combine(dir, ".gamma-setup-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            string tool = Extractor(work);
            if (!hasGame)
                Prepare(0, tool, work, dest[0], marker[0]);
            string config = Path.Combine(dest[0], @"appdata\user.ltx");
            if (!File.Exists(config))
            {
                Check();
                ShowStep("Start Anomaly once", "Click Play, reach the main menu, then quit.");
                Launch(game);
                Prompt("Click Play in Anomaly. Reach the main menu and quit the game and launcher. Then click OK.");
                if (!File.Exists(config) || Process.GetProcesses().Any(p => p.ProcessName.StartsWith("AnomalyDX") ||
                                                                            p.ProcessName == "AnomalyLauncher"))
                    throw new IOException("Finish the first Anomaly run and close it, then retry.");
            }
            if (Process.GetProcessesByName("AnomalyLauncher").Length > 0 ||
                Process.GetProcesses().Any(p => p.ProcessName.StartsWith("AnomalyDX")))
                throw new IOException("Close Anomaly and its launcher before continuing.");
            if (!hasPack)
                Prepare(1, tool, work, dest[1], marker[1]);
        }
        finally
        {
            Directory.Delete(work, true);
        }
    }
    Check();
    ShowStep("Files ready   /   Finish in the GAMMA launcher",
             "First Install Initialization → select " + dest[0] + " → close MO2 → Install / Update GAMMA.", 100);
    Prompt("Open the GAMMA launcher? Check the version against the guide (v8.6 at build time).\n\nFirst install " +
           "only: click First Install Initialization, select " +
           dest[0] +
           (" in Mod Organizer and close it.\n\nClick Install / Update GAMMA with defaults. When finished, click " +
            "Play, select Anomaly (DX11) and Run."));
    Launch(pack);
}
static void Launch(string file)
{
    Process.Start(
        new ProcessStartInfo(file) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(file) });
}
[STAThread]
static void Main()
{
    ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
    Application.EnableVisualStyles();
    Application.SetCompatibleTextRenderingDefault(false);
    Application.Run(new Wizard());
}
}
