using System;
using System.IO;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Collections.Generic;
using System.Web.Script.Serialization;

static class Automation
{
    internal static bool Settings(string file)
    {
        try
        {
            using (var stream = File.Open(file, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var reader = new StreamReader(stream))
            {
                if (stream.Length == 0 || stream.Length > 4194304) return false;
                var lines = reader.ReadToEnd().Split('\n');
                return lines.Any(x => x.StartsWith("vid_mode ") || x.StartsWith("renderer ")) &&
                       lines.Count(x => x.Trim().Contains(" ")) >= 3;
            }
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    internal static async Task<bool> Launch(string game, CancellationToken token, Action<string> report)
    {
        string bin = Path.Combine(game,"bin"), exe = Path.Combine(bin,"AnomalyDX11.exe");
        string file = Path.Combine(game,"appdata","user.ltx");
        if (!Directory.Exists(bin) || !File.Exists(exe)) return false;
        if (Settings(file)) return true;
        if (File.Exists(file)) return false;
        token.ThrowIfCancellationRequested();
        using (var p = Process.Start(new ProcessStartInfo(exe) { WorkingDirectory = bin, UseShellExecute = false }))
        {
            var clock = Stopwatch.StartNew();
            string previous = null;
            int stable = 0;
            bool requested = false;
            while (clock.Elapsed.TotalSeconds < 180)
            {
                await Task.Delay(1000, token);
                p.Refresh();
                if (p.HasExited) return p.ExitCode == 0 && Settings(file);
                if (requested || clock.Elapsed.TotalSeconds < 15 || p.MainWindowHandle == IntPtr.Zero || !p.Responding) continue;
                if (!Settings(file)) { stable = 0; continue; }
                var info = new FileInfo(file);
                string stamp = info.Length + "/" + info.LastWriteTimeUtc.Ticks;
                stable = previous == stamp ? stable + 1 : 0;
                previous = stamp;
                if (stable >= 3)
                {
                    token.ThrowIfCancellationRequested();
                    requested = p.CloseMainWindow();
                    report("Waiting for Anomaly to exit. If prompted, quit normally.");
                }
            }
            return false;
        }
    }

    internal static bool Installed(string root)
    {
        var gamma = Path.Combine(root,"GAMMA");
        var game = Path.Combine(root,"Anomaly");
        var ini = Path.Combine(gamma,"ModOrganizer.ini");
        var mods = Path.Combine(gamma,"profiles","G.A.M.M.A","modlist.txt");
        return File.Exists(Path.Combine(game,"bin","AnomalyDX11.exe")) &&
            File.Exists(Path.Combine(gamma,"ModOrganizer.exe")) && File.Exists(ini) &&
            File.ReadLines(ini).Contains("gamePath=@ByteArray(" + game.Replace('\\','/') + ")",StringComparer.OrdinalIgnoreCase) &&
            File.Exists(mods) && File.ReadLines(mods).Any(l => l.StartsWith("+")) &&
            Directory.Exists(Path.Combine(gamma,"mods")) && Directory.EnumerateDirectories(Path.Combine(gamma,"mods")).Any();
    }

    internal static void Run(string exe, string root, string args, Action<string> report, bool verify = false)
    {
        string state = Path.Combine(root,".gamma-setup");
        var start = new ProcessStartInfo(exe, args + " --json") {
            WorkingDirectory = Path.GetDirectoryName(exe), UseShellExecute = false,
            RedirectStandardOutput = true, StandardOutputEncoding = System.Text.Encoding.UTF8,
            CreateNoWindow = args != "full-install"
        };
        start.EnvironmentVariables["STALKER_GAMMA_APPDATA"] = state;
        var json = new JavaScriptSerializer();
        bool success = false, matched = false;
        string error = null;
        using (var p = Process.Start(start))
        {
            string line;
            var timer = Stopwatch.StartNew();
            while ((line = p.StandardOutput.ReadLine()) != null)
            {
                Dictionary<string,object> row;
                try { row = json.Deserialize<Dictionary<string,object>>(line); }
                catch (Exception) { continue; }
                if (row == null || !row.ContainsKey("type")) continue;
                var type = row["type"] as string;
                if (type == "result")
                {
                    success = row.ContainsKey("success") && true.Equals(row["success"]);
                    if (row.ContainsKey("error")) error = row["error"] as string;
                }
                if (type == "profile" && row.ContainsKey("profile"))
                {
                    var profile = row["profile"] as Dictionary<string,object>;
                    matched = profile != null && new[]{"Anomaly","GAMMA","Cache"}.All(k =>
                        profile.ContainsKey(k.ToLowerInvariant()) && String.Equals(profile[k.ToLowerInvariant()] as string,
                        Path.Combine(root,k),StringComparison.OrdinalIgnoreCase));
                }
                if (timer.ElapsedMilliseconds > 500 && row.ContainsKey("message") && row["message"] is string)
                {
                    report((string)row["message"]);
                    timer.Restart();
                }
            }
            p.WaitForExit();
            if (p.ExitCode != 0 || !success || (verify && !matched))
                throw new Exception("Could not confirm " + args.Split(' ')[0] + ". " + error + "\nCheck " + Path.Combine(state,"logs"));
        }
    }
}
