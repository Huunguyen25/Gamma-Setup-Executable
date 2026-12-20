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
        Guard.Require(tail.TrimEnd((char)92).Length>0,"Select a subfolder instead of a drive root.");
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
        ServicePointManager.SecurityProtocol=SecurityProtocolType.Tls12;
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
    string root; int page;
    CancellationTokenSource stop;
    string archive;
    readonly CheckBox offline=new CheckBox { Text="Offline • Use cached or local files only", ForeColor=Color.White };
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
        LabelAt(this, "UNOFFICIAL  /  WINDOWS SETUP", 87, 56, 330, 19, 8, Muted, true);
        step = LabelAt(this, "", 414, 33, 316, 32, 10, Gold, true);
        step.TextAlign = ContentAlignment.MiddleRight;
        Controls.Add(body);
        LabelAt(this, "Experimental   •   Source review only", 38, 499, 335, 40, 9, Muted);
        back = ButtonAt(this, "Cancel", 386, 496, 112, 46, () => { if (stop != null) { stop.Cancel(); back.Enabled = false; } else if (page == 1) LocationPage(); else Close(); });
        next = ButtonAt(this, "Continue", 512, 496, 220, 46, async () => { try { await Advance(); } catch (Exception ex) { Info(ex.Message); } }, true);

        path.TextChanged += (o, e) => UpdatePath();
        FormClosing += (o, e) => { if (stop != null) { e.Cancel = true; stop.Cancel(); } };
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
        StartPage(0, "LOCATION", "Choose an install folder", "Check sources   →");
        LabelAt(body, "Review sources for a fresh install. Only metadata is cached. Game folders stay untouched.", 1, 52, 690, 46, 11, Muted);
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
        ButtonAt(body,"Local Anomaly…",3,248,168,38,()=>{
            using(var dialog=new OpenFileDialog {Filter="Anomaly archive|*.7z"})
                if(dialog.ShowDialog(this)==DialogResult.OK) { archive=dialog.FileName; LocationPage(); }
        });
        LabelAt(body,archive==null?"Optional • Select your 1.5.3 archive to verify it":Path.GetFileName(archive),185,257,494,29,10,Muted);
        Put(body,offline,4,301,420,38);
        ButtonAt(body,"Verify installation",468,300,220,38,async ()=>{
            try { await Run(true); } catch(Exception e) { Info(e.Message); }
        });
    }
    void UpdatePath()
    {
        try
        {
            var dir=Install.Validate(path.Text);
            preview.ForeColor=Mint;
            preview.Text=Path.Combine(dir,"Anomaly")+"\r\n"+Path.Combine(dir,"GAMMA")+"\r\n"+
                (new DriveInfo(Path.GetPathRoot(dir)).AvailableFreeSpace/1e9).ToString("0")+" GB free   •   Cache in .gamma-cache";
        }
        catch(Exception e) {preview.ForeColor=Gold; preview.Text=e.Message;}
    }

    Task Advance()
    {
        if(page==1) { LocationPage(); return Task.CompletedTask; }
        return Run(false);
    }

    async Task Run(bool verify)
    {
        if(stop!=null) return;
        root=Install.Validate(path.Text);
        bool localOnly=offline.Checked;
        StartPage(2,"CHECKS",verify?"Verifying managed files":"Reviewing pinned sources","Checking…");
        next.Enabled=false;
        var status=LabelAt(body,"Checking the destination…",3,88,680,190,11,Mint);
        stop=new CancellationTokenSource();
        var token=stop.Token;
        IProgress<string> progress=new Progress<string>(s=>{if(body.Controls.Contains(status)) status.Text=s;});
        try
        {
            string result=await Task.Run(async ()=>{
                Install.CheckDrive(root);
                if(verify)
                {
                    if(!File.Exists(Path.Combine(root,"install.json"))) throw new Exception("No independent installer receipt here. Existing folders have been left alone.");
                    var issues=InstallJob.Verify(root,token).ToArray();
                    return issues.Length==0?"All inventoried files match. User settings and extra files were excluded.":
                        issues.Length+" discrepancies\r\n"+String.Join("\r\n",issues.Take(6));
                }
                foreach(string name in new[]{"Anomaly","GAMMA","install.json"})
                    if(Directory.Exists(Path.Combine(root,name)) || File.Exists(Path.Combine(root,name)))
                        throw new Exception("Existing data found. Choose a new folder or verify a managed installation.");
                Directory.CreateDirectory(root);
                var candidate=archive??Path.Combine(root,Catalog.BaseName);
                var missing=Install.Missing();
                var audit=await Review.Run(root,archive!=null || File.Exists(candidate)?candidate:null,localOnly,token,progress.Report);
                return audit+(missing.Count==0?"":"\r\nUnconfirmed runtimes: "+String.Join(", ",missing));
            });
            StartPage(1,"RESULTS",verify?"Verification report":"Installation blocked pending validation","Choose folder");
            LabelAt(body,result,3,62,685,222,11,Color.White);
            ButtonAt(body,"Open folder",4,294,174,41,()=>Process.Start(new ProcessStartInfo(root){UseShellExecute=true}));
        }
        catch(OperationCanceledException) {LocationPage(); if(!token.IsCancellationRequested) Info("Source timed out. Retry or use local metadata.");}
        catch {LocationPage(); throw;}
        finally {stop.Dispose();stop=null;}
    }
}
