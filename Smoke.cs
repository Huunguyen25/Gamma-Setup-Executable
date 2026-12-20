// Run from the extracted source folder. Only creates dummy files under fresh temporary folders on the system drive.
using System;
using System.IO;
using System.Linq;
using System.Diagnostics;
using System.Reflection;
using System.Threading.Tasks;
using System.Threading;
using System.Windows.Forms;
using System.Collections.Generic;
class Smoke
{
    static object Field(Wizard w, string name) => typeof(Wizard).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance).GetValue(w);
    static void Assert(bool ok, string name)
    {
        if (!ok)
            throw new Exception(name);
        Console.WriteLine("Passed   " + name);
    }
    [STAThread]
    static void Main(string[] args)
    {
        if (args.Contains("--mirrors"))
        {
            // Run without downloads, game launchers or free-space requirements.
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
            var sources = new Sources();
            sources.Parse("https://www.mediafire.com/folder/testkey/STALKER_GAMMA");
            Assert(sources.MediaFolderKey() == "testkey", "startup MediaFire folder parsing");
            var guide = string.Join("\r\n", Package.All().Select(p => p.FileName + " " + p.Hash));
            Assert(Sources.MatchesChecksums(guide), "startup guide checksums");
            Assert(!Sources.MatchesChecksums(guide.Replace(Package.All()[0].Hash, "bad")), "reject changed guide");
            using (var form = new Wizard(false))
            {
                form.Show();
                string dir = Directory.CreateDirectory(Boot.Temp).FullName;
                try
                {
                    var flags = BindingFlags.Instance | BindingFlags.NonPublic;
                    typeof(Wizard).GetField("root", flags).SetValue(form, dir);
                    var packages = (Package[])Field(form, "packs");
                    string file = Path.Combine(dir, packages[1].FileName);
                    File.WriteAllText(file, "fixture");
                    typeof(Wizard).GetMethod("FilesPage", flags).Invoke(form, null);
                    var panel = (Panel)Field(form, "body");
                    var picker = panel.Controls.OfType<ComboBox>().Single();
                    Assert(picker.Text == "MediaFire", "initial mirror");
                    foreach (int index in new[] { 1, 2, 0, 2, 1 })
                    {
                        picker.SelectedIndex = index;
                        Assert((int)Field(form, "mirror") == index + 1 && picker.Parent == panel &&
                            !picker.IsDisposed, "switch to " + picker.Text);
                    }
                    var row = panel.Controls.OfType<Panel>().Single(r => r.Controls.OfType<Button>().Any(b => b.Text == "New copy"));
                    row.Controls.OfType<Button>().Single(b => b.Text == "New copy").PerformClick();
                    Assert(packages[1].Detect(dir) == null && File.Exists(file), "new copy keeps local file");
                    panel.Controls.OfType<Button>().Single(b => b.Text == "Rescan").PerformClick();
                    Assert(panel.Controls.OfType<ComboBox>().Single().Text == "Gofile" &&
                        packages[1].Detect(dir) == file, "rescan retains mirror and finds local file");
                }
                finally { Directory.Delete(dir, true); }
            }
            return;
        }
        var work = Boot.Temp;
        var root = Path.Combine(Path.GetPathRoot(work), "GammaTest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        var z = Path.Combine(work, "7zr.exe");
        File.Copy("7zr.exe", z);
        try
        {
            var w = new Wizard();
            w.Shown += async (o, e) =>
            {
                try
                {
                    var p = (Package[])Field(w, "packs");
                    var owned = (HashSet<string>)Field(w, "owned");

                    typeof(Wizard).GetField("root", BindingFlags.NonPublic | BindingFlags.Instance).SetValue(w, root);
                    foreach (var pkg in p)
                    {
                        var dir = Path.Combine(work, pkg.Folder);
                        foreach (var file in new[] { pkg.Exe, pkg.Folder == "Anomaly" ? @"bin\AnomalyDX11.exe" : "ModOrganizer.exe", @"appdata\user.ltx" })
                        {
                            var path = Path.Combine(dir, file);
                            Directory.CreateDirectory(Path.GetDirectoryName(path));
                            File.WriteAllText(path, "Test fixture");
                        }
                        pkg.Selected = Path.Combine(work, pkg.FileName);
                        using (var proc = Process.Start(new ProcessStartInfo(z, "a \"" + pkg.Selected + "\" * -bso0") { WorkingDirectory = dir, UseShellExecute = false, CreateNoWindow = true }))
                        {
                            proc.WaitForExit();
                            Assert(proc.ExitCode == 0, pkg.Name + " fixture created");
                        }
                        using (var input = File.OpenRead(pkg.Selected))
                            pkg.Hash = Install.Digest(input, CancellationToken.None, i => { });
                    }
                    string managed = p[1].Selected;
                    owned.Add(managed);
                    typeof(Wizard).GetMethod("FilesPage", BindingFlags.NonPublic | BindingFlags.Instance).Invoke(w, null);
                    await (Task)typeof(Wizard).GetMethod("Advance", BindingFlags.NonPublic | BindingFlags.Instance).Invoke(w, null);
                    Assert(Install.Exists(root, p[0]) && Install.Exists(root, p[1]), "both folders extracted");
                    Assert(File.Exists(p[0].Selected), "local file preserved");
                    Assert(!File.Exists(managed), "managed archive removed");
                    try
                    {
                        Install.Unpack(p[0].Selected, root, p[0], CancellationToken.None, (s, i) => { });
                        throw new Exception("replaced destination");
                    }
                    catch (IOException) { Assert(true, "existing destination preserved"); }
                    p[0].Hash = "bad";
                    try
                    {
                        Install.Unpack(p[0].Selected, root, p[0], CancellationToken.None, (s, i) => { });
                        throw new Exception("accepted bad hash");
                    }
                    catch (Exception ex) when (ex.Message.Contains("SHA-256")) { Assert(true, "checksum mismatch blocked"); }
                }
                catch (Exception ex) { Console.WriteLine(ex); Environment.ExitCode = 1; }
                finally { w.Close(); }
            };
            Application.Run(w);
        }
        finally { Directory.Delete(work, true); if (Directory.Exists(root)) Directory.Delete(root, true); }
    }
}

