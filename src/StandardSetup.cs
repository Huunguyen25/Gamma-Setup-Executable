using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Linq;
using System.Diagnostics;
using System.Collections.Generic;
using System.Threading;
using System.Text.RegularExpressions;
using System.Windows.Automation;

// Standard uses the original RC3 bridge. Never mix it with the independently assembled pack.
static class StandardSetup
{
    const string Marker = "standard-setup.state";
    const string LauncherRelative = ".Grok's Modpack Installer/G.A.M.M.A. Launcher.exe";
    internal static string Launcher(string root) => Guard.Child(Path.Combine(root,"GAMMA"),LauncherRelative);
    static string StatePath(string root) => Path.Combine(root,Marker);
    static string State(string root)
    {
        var file=StatePath(root);
        if(!File.Exists(file)) return "";
        Guard.Plain(file);
        return File.ReadAllText(file).Trim();
    }
    static void Save(string root,string value) => Guard.AtomicWriteAllText(StatePath(root),value);
    internal static void RequireStandardRoot(string root)
    {
        foreach(var dir in new[]{Path.Combine(root,"Anomaly"),Path.Combine(root,"GAMMA"),LiveSupport.LegacyStandardCache(root),LiveSupport.CacheDir(root),LiveSupport.DownloadsDir(root),Path.Combine(LiveSupport.CacheDir(root),"backups"),Path.Combine(root,"GAMMA",".Grok's Modpack Installer")})
            if(Directory.Exists(dir)) Guard.Plain(dir);
        Guard.Require(!File.Exists(Path.Combine(root,"advanced-setup.state")) && !File.Exists(Path.Combine(root,"install-live.json")) && !File.Exists(Path.Combine(root,"install.json"))
            && !File.Exists(Path.Combine(root,".gamma-cache","live-resume.json"))
            && !File.Exists(Path.Combine(root,".gamma-cache","live-core-checkpoint.json"))
            && (!Directory.Exists(Path.Combine(root,"GAMMA")) || File.Exists(Launcher(root))),
            "This folder contains an independent or incomplete non-RC3 installation. Resume via Advanced or choose a different folder.");
    }
    internal static void RequireIndependentRoot(string root)
    {
        Guard.Require(!File.Exists(StatePath(root)) && !File.Exists(Launcher(root)),
            "This is a Standard RC3 folder. Use Standard installation or choose another folder for Advanced.");
    }
    internal static void MarkIndependentRoot(string root)
    {
        RequireIndependentRoot(root);
        string path=Path.Combine(root,"advanced-setup.state");
        if(!File.Exists(path)) Guard.AtomicWriteAllText(path,"independent");
    }
    internal static void MarkStandardRoot(string root)
    {
        RequireStandardRoot(root);
        if(State(root)=="") Save(root,File.Exists(Launcher(root))?"legacy":"archives");
        Directory.CreateDirectory(LiveSupport.DownloadsDir(root));
    }

    static string Mo2(string root) => Path.Combine(root,"GAMMA","ModOrganizer.exe");
    static string Ini(string root) => Path.Combine(root,"GAMMA","ModOrganizer.ini");
    static string Game(string root) => Path.Combine(root,"Anomaly");
    static string Ltx(string root) => Path.Combine(Game(root),"appdata","user.ltx");
    const int SettingsLimit=2000000;

    // The pinned GAMMA config includes the bare default_controls and unbindall
    // commands as well as key/value commands. Require a renderer and sane text.
    static bool ValidSettings(string text)
    {
        bool valid;
        var entries=UserLtx.ParseLines(text,out valid);
        return valid && entries.Any(e=>e.Key.Equals("renderer",StringComparison.OrdinalIgnoreCase));
    }

    static void CheckSettingsDirectory(string root)
    {
        Guard.Plain(root);
        Guard.Plain(Game(root));
        string dir=Path.GetDirectoryName(Ltx(root));
        if(Directory.Exists(dir)) Guard.Plain(dir);
    }

    // A null value means the file is absent; false means it is temporarily
    // unreadable (for example, X-Ray still owns a write handle).
    static bool ObserveSettings(string root,out string content)
    {
        content=null;
        CheckSettingsDirectory(root);
        string path=Ltx(root);
        if(!File.Exists(path)) return true;
        Guard.Plain(path);
        try
        {
            using(var file=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read))
            {
                Guard.Require(file.Length<=SettingsLimit,"Existing user.ltx is unexpectedly large; it was left untouched.");
                using(var reader=new StreamReader(file,Encoding.UTF8,true)) content=reader.ReadToEnd();
            }
            return true;
        }
        catch(IOException) {return false;}
    }

    static bool SettingsExist(string root)
    {
        // Layout checks can run before extraction has created Anomaly.
        if(!Directory.Exists(Game(root))) return false;
        string content;
        return ObserveSettings(root,out content) && ValidSettings(content);
    }

    // Reuse the same small SHA-256-pinned definition as Advanced, via the
    // existing verified cache. Bound the entire attempt so offline Standard
    // installations can quickly fall back to game-generated settings.
    internal static byte[] LoadPinnedDefaults(string root,CancellationToken token)
    {
        using(var timeout=CancellationTokenSource.CreateLinkedTokenSource(token))
        using(var handler=new HttpClientHandler {AllowAutoRedirect=false,AutomaticDecompression=DecompressionMethods.GZip|DecompressionMethods.Deflate})
        using(var client=new HttpClient(handler) {Timeout=Timeout.InfiniteTimeSpan})
        {
            timeout.CancelAfter(TimeSpan.FromSeconds(12));
            var options=new DownloadOptions {EnforceCatalogAllowlist=true,MaxRetries=1,StallTimeout=TimeSpan.FromSeconds(8)};
            var cache=new Cache(LiveSupport.CacheDir(root),client,options);
            string hash=Catalog.Hashes[Catalog.Defaults];
            string file=cache.Get(hash,null,Catalog.Raw+Catalog.Defaults,SettingsLimit,timeout.Token).GetAwaiter().GetResult();
            Guard.Plain(file);
            using(var input=new FileStream(file,FileMode.Open,FileAccess.Read,FileShare.Read))
            {
                Guard.Require(input.Length<=SettingsLimit,"Default user.ltx exceeds the size limit.");
                using(var buffer=new MemoryStream())
                {
                    input.CopyTo(buffer);
                    token.ThrowIfCancellationRequested();
                    return buffer.ToArray();
                }
            }
        }
    }

    // Publish only if the destination is still missing. File.Move is atomic on
    // the same volume and, unlike a replace, will never overwrite user settings.
    static void PublishNewSettings(string root,byte[] bytes,CancellationToken token)
    {
        CheckSettingsDirectory(root);
        string path=Ltx(root);
        string dir=Directory.CreateDirectory(Path.GetDirectoryName(path)).FullName;
        Guard.Plain(dir);
        string temp=Path.Combine(dir,".user-ltx-"+Guid.NewGuid().ToString("N")+".tmp");
        try
        {
            using(var output=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            {
                output.Write(bytes,0,bytes.Length);
                output.Flush(true);
            }
            token.ThrowIfCancellationRequested();
            try {File.Move(temp,path);}
            catch(IOException)
            {
                // Another process may have initialized the file in the meantime.
                // Reuse a valid file, but do not replace an invalid one.
                if(!SettingsExist(root)) throw;
            }
        }
        finally {if(File.Exists(temp)) File.Delete(temp);}
    }

    // Injectable loader and game fallback keep the decision path testable
    // offline; only the production wrapper knows how to launch the executable.
    internal static bool InitializeSettings(string root,CancellationToken token,Action<string> progress,
        Func<CancellationToken,byte[]> loadDefaults,Func<bool> launchFallback)
    {
        token.ThrowIfCancellationRequested();
        if(SettingsExist(root)) return true;
        Guard.Require(!File.Exists(Ltx(root)),
            "Existing user.ltx is unreadable or does not look valid. It was left untouched. Back it up and move it aside before resuming if you want to regenerate settings.");

        progress("Preparing verified GAMMA settings (no game launch needed)…");
        byte[] bytes=null;
        try
        {
            bytes=loadDefaults(token);
            token.ThrowIfCancellationRequested();
            Guard.Require(bytes!=null && bytes.Length>0 && bytes.Length<=SettingsLimit,"Default user.ltx is empty or exceeds the size limit.");
            using(var input=new MemoryStream(bytes))
                Guard.Require(Guard.Hash(input,token)==Catalog.Hashes[Catalog.Defaults],"Default user.ltx checksum mismatch.");
            Guard.Require(ValidSettings(new UTF8Encoding(false,true).GetString(bytes).TrimStart('\uFEFF')),"Pinned user.ltx is not a valid settings file.");
        }
        catch(Exception ex) when(ex is IOException || ex is InvalidDataException || ex is UnauthorizedAccessException ||
            ex is HttpRequestException || ex is WebException || ex is OperationCanceledException || ex is DecoderFallbackException)
        {
            token.ThrowIfCancellationRequested(); // a real Stop must never start X-Ray
            bytes=null;
            progress("Verified settings unavailable; falling back to Anomaly initialization.");
        }

        token.ThrowIfCancellationRequested();
        // The user or another process may have generated settings during the fetch.
        if(SettingsExist(root)) return true;
        Guard.Require(!File.Exists(Ltx(root)),"Existing user.ltx appeared but is not valid. It was left untouched; close Anomaly and review the file before resuming.");
        if(bytes==null)
            return launchFallback() && SettingsExist(root);
        PublishNewSettings(root,bytes,token);
        Guard.Require(SettingsExist(root),"Could not verify the created user.ltx.");
        progress("Verified user.ltx is ready; skipping Anomaly launch.");
        return true;
    }

    internal static bool CorrectMo2(string root)
    {
        if(!File.Exists(Ini(root)) || !File.Exists(Path.Combine(root,"GAMMA","portable.txt"))) return false;
        Guard.Plain(Ini(root));
        string expected=Profile.GamePath(Game(root));
        string general=GeneralSection(File.ReadAllText(Ini(root)));
        return Regex.Matches(general,@"(?im)^gamePath\s*=\s*(.+)$").Cast<Match>().Any(m=>{
            string v=m.Groups[1].Value.Trim().Trim('"');
            if(v==expected) return true;
            // Qt may mix printable characters and escaped bytes when it rewrites the INI.
            if(v.StartsWith("@ByteArray(") && v.EndsWith(")"))
            {
                v=v.Substring(11,v.Length-12);
                try
                {
                    var bytes=new List<byte>();
                    for(int i=0;i<v.Length;i++)
                    {
                        if(v[i]=='\\' && i+3<v.Length && v[i+1]=='x')
                        {bytes.Add(Convert.ToByte(v.Substring(i+2,2),16));i+=3;}
                        else if(v[i]=='\\' && i+1<v.Length && v[i+1]=='\\') {bytes.Add(92);i++;}
                        else bytes.AddRange(System.Text.Encoding.UTF8.GetBytes(v[i].ToString()));
                    }
                    v=System.Text.Encoding.UTF8.GetString(bytes.ToArray());
                }
                catch(FormatException) {return false;}
            }
            return String.Equals(v.Replace('\\','/').TrimEnd('/'),Game(root).Replace('\\','/').TrimEnd('/'),StringComparison.OrdinalIgnoreCase);
        });
    }
    static string GeneralSection(string text)
    {
        var m=Regex.Match(text,@"(?ims)^\[General\][ \t]*\r?\n(.*?)(?=^\[|\z)");
        return m.Success?m.Groups[1].Value:"";
    }

    // Merge only the game identity into the RC3 portable config, preserving other sections.
    internal static string BindGamePath(string ini,string game)
    {
        string original=GeneralSection(ini);
        string[] keys={"gameName","gamePath","first_start"};
        var kept=original.Split(new[]{'\n'},StringSplitOptions.None).Where(l=>!keys.Any(k=>Regex.IsMatch(l,@"^\s*"+k+@"\s*=",RegexOptions.IgnoreCase)));
        string general=String.Join("\n",kept).TrimEnd('\r','\n')+"\r\ngameName=STALKER Anomaly\r\ngamePath="+Profile.GamePath(game)+"\r\nfirst_start=false\r\n";
        var m=Regex.Match(ini,@"(?ims)^\[General\][ \t]*\r?\n.*?(?=^\[|\z)");
        return m.Success?ini.Substring(0,m.Index)+"[General]\r\n"+general+ini.Substring(m.Index+m.Length):"[General]\r\n"+general+ini;
    }
    static void PrepareMo2(string root)
    {
        if(CorrectMo2(root)) return;
        string ini=Ini(root);
        string old="";
        if(File.Exists(ini))
        {
            Guard.Plain(ini);
            old=File.ReadAllText(ini);
            string backups=Directory.CreateDirectory(Path.Combine(LiveSupport.CacheDir(root),"backups")).FullName;
            File.Copy(ini,Path.Combine(backups,"ModOrganizer-"+Guid.NewGuid().ToString("N")+".ini"));
        }
        Guard.AtomicWriteAllText(ini,BindGamePath(old,Game(root)));
        string portable=Path.Combine(root,"GAMMA","portable.txt");
        if(!File.Exists(portable)) Guard.AtomicWriteAllText(portable,"");
        Guard.Require(CorrectMo2(root),"Could not bind the portable MO2 game path.");
    }

    internal static bool ReadyLayout(string root,out string reason)
    {
        reason=null;
        if(!SettingsExist(root) || !File.Exists(Mo2(root)) || !CorrectMo2(root) ||
           !File.Exists(Path.Combine(Game(root),"bin","AnomalyDX11.exe")))
        {reason="Anomaly settings or portable MO2 configuration are incomplete.";return false;}
        string profile=Path.Combine(root,"GAMMA","profiles","G.A.M.M.A","modlist.txt");
        string mods=Path.Combine(root,"GAMMA","mods");
        if(!File.Exists(profile) || !Directory.Exists(mods))
        {reason="The G.A.M.M.A profile or mods directory is missing.";return false;}
        Guard.Plain(profile); Guard.Plain(mods);
        string order=File.ReadAllText(profile);
        if(!order.Split('\n').Any(l=>l.StartsWith("+") && !l.TrimEnd().EndsWith("_separator")))
        {reason="No enabled mods are listed in the G.A.M.M.A profile.";return false;}
        var missing=LiveSupport.MissingEnabled(order,mods);
        if(missing.Length>0) {reason=missing.Length+" enabled mod folders have no content. First: "+missing[0];return false;}
        return true;
    }
    internal static void ConfirmComplete(string root)
    {
        string reason;
        Guard.Require(ReadyLayout(root,out reason),reason);
        Save(root,"complete");
    }
    internal static Process LaunchMo2(string root)
    {
        string reason;
        Guard.Require(State(root)=="complete","The official launcher has not confirmed completion.");
        Guard.Require(ReadyLayout(root,out reason),reason);
        return Start(Mo2(root),Path.GetDirectoryName(Mo2(root)));
    }

    static Process Start(string path,string working)
    {
        Guard.Plain(path);
        return Process.Start(new ProcessStartInfo(path){UseShellExecute=false,WorkingDirectory=working});
    }
    static Process Existing(string path)
    {
        foreach(var p in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(path)))
        {
            try
            {
                if(String.Equals(p.MainModule.FileName,path,StringComparison.OrdinalIgnoreCase)) return p;
            }
            catch(System.ComponentModel.Win32Exception)
            {
                // An elevated or inaccessible process may already own these files.
                p.Dispose();
                throw new InvalidOperationException("A running "+Path.GetFileName(path)+" cannot be inspected. Close it and resume.");
            }
            catch(InvalidOperationException) { }
            p.Dispose();
        }
        return null;
    }
    static void LauncherVersion(string path)
    {
        Guard.Require(File.Exists(path),"The RC3 launcher is missing.");
        var v=FileVersionInfo.GetVersionInfo(path);
        Guard.Require(v.FileMajorPart>8 || v.FileMajorPart==8 && v.FileMinorPart>=6,
            "The official launcher is older than v8.6. Update it using the installation guide before resuming.");
    }
    static Process StartOfficial(string path)
    {
        Guard.Plain(path);
        return Process.Start(new ProcessStartInfo(path){UseShellExecute=true,WorkingDirectory=Path.GetDirectoryName(path)});
    }
    internal static void OpenLauncher(string root)
    {
        string path=Launcher(root); LauncherVersion(path);
        using(var existing=Existing(path))
        {if(existing!=null) return;}
        using(var started=StartOfficial(path)) {}
    }

    internal static void Sleep(CancellationToken token,int ms=1000)
    {if(token.WaitHandle.WaitOne(ms)) token.ThrowIfCancellationRequested();}

    static bool InitializeAnomaly(string root,CancellationToken token,Action<string> progress)
    {
        string exe=Path.Combine(Game(root),"bin","AnomalyDX11.exe");
        using(var other=Existing(exe))
        {
            if(other!=null) throw new InvalidOperationException("Anomaly is already running. Close it before resuming setup.");
        }
        return InitializeSettings(root,token,progress,ct=>LoadPinnedDefaults(root,ct),()=>GenerateSettingsInGame(root,exe,token,progress));
    }

    // No arbitrary new-folder heuristic: watch user.ltx specifically and only
    // close the process we started. Some X-Ray builds only flush it on close.
    internal static bool ShouldCloseInitializedGame(TimeSpan? responsiveFor,TimeSpan? unchangedFor,bool validSettings)
    {
        if(!responsiveFor.HasValue || !unchangedFor.HasValue || unchangedFor.Value<TimeSpan.FromSeconds(3)) return false;
        return (validSettings && responsiveFor.Value>=TimeSpan.FromSeconds(10)) ||
            responsiveFor.Value>=TimeSpan.FromSeconds(60);
    }

    static bool GenerateSettingsInGame(string root,string exe,CancellationToken token,Action<string> progress)
    {
        token.ThrowIfCancellationRequested();
        using(var other=Existing(exe))
        {
            if(other!=null) throw new InvalidOperationException("Anomaly is already running. Close it before resuming setup.");
        }
        if(SettingsExist(root)) return true;
        Guard.Require(!File.Exists(Ltx(root)),"Existing user.ltx was left untouched; close Anomaly and review it before resuming.");
        progress("Starting Anomaly DX11 to generate user.ltx…");
        using(var game=Start(exe,Path.GetDirectoryName(exe)))
        {
            var clock=Stopwatch.StartNew();
            TimeSpan? stableSince=null,windowSince=null;
            TimeSpan nextCloseAttempt=TimeSpan.Zero;
            string last=null;
            bool valid=false, closeSent=false;
            try
            {
                while(clock.Elapsed<TimeSpan.FromMinutes(3))
                {
                    token.ThrowIfCancellationRequested();
                    if(game.HasExited) return SettingsExist(root);
                    game.Refresh();
                    var now=clock.Elapsed;
                    if(game.MainWindowHandle!=IntPtr.Zero && game.Responding)
                    {if(!windowSince.HasValue) windowSince=now;}
                    else windowSince=null;
                    string current;
                    if(!ObserveSettings(root,out current))
                    {stableSince=null;valid=false;}
                    else if(!stableSince.HasValue || !String.Equals(last,current,StringComparison.Ordinal))
                    {last=current;stableSince=now;valid=ValidSettings(current);}

                    if(!closeSent && now>=nextCloseAttempt && ShouldCloseInitializedGame(
                        windowSince.HasValue?(TimeSpan?)(now-windowSince.Value):null,
                        stableSince.HasValue?(TimeSpan?)(now-stableSince.Value):null,valid))
                    {
                        progress("Closing initialized Anomaly normally; checking user.ltx after exit…");
                        nextCloseAttempt=now+TimeSpan.FromSeconds(3);
                        closeSent=game.CloseMainWindow();
                    }
                    Sleep(token,500);
                }
                return false;
            }
            finally
            {
                // Never force-kill X-Ray. Only request a normal close of the process we started.
                if(token.IsCancellationRequested && !game.HasExited) try {game.CloseMainWindow();} catch(InvalidOperationException) {}
            }
        }
    }

    internal static bool CompletionText(string s)
    {
        return (s??"").Split('\n').Any(l=>Regex.IsMatch(l.Trim(),@"^(?:\[\d{2}:\d{2}:\d{2}\]\s*)?Installation finished[.!]?$",RegexOptions.IgnoreCase));
    }
    internal sealed class Result { public bool Ready; public string Message; }
    static Result Pause(string s) => new Result{Message=s+" Existing downloads and files remain intact. You can finish in the official launcher, then confirm completion here."};
    static Result Done() => new Result{Ready=true,Message="The official launcher reported installation finished and the enabled mod folders are present. Open Mod Organizer and run Anomaly (DX11)."};
    static Result Monitor(string root,Process launcher,CancellationToken token,Action<string> progress)
    {
        progress("Official GAMMA launcher is downloading and installing mods…");
            var deadline=DateTime.UtcNow.AddHours(12);
            while(DateTime.UtcNow<deadline && !launcher.HasExited)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    if(StandardUi.OfficialFinished(launcher))
                    {
                        string reason;
                        if(!ReadyLayout(root,out reason)) return Pause("The launcher reported completion, but "+reason);
                        Save(root,"complete");
                        return Done();
                    }
                }
                catch(ElementNotAvailableException) { }
                Sleep(token,5000);
            }
            return Pause("The official launcher closed or exceeded the monitoring timeout before completion could be verified.");
    }
    internal static Result Automate(string root,CancellationToken token,Action<string> progress)
    {
        RequireStandardRoot(root);
        if(State(root)=="complete")
        {
            string reason;
            if(ReadyLayout(root,out reason)) return Done();
            return Pause(reason);
        }
        LauncherVersion(Launcher(root));
        if(!InitializeAnomaly(root,token,progress)) return Pause("Anomaly did not finish initialization automatically. Close the game if it is still running, then resume.");
        using(var existingMo2=Existing(Mo2(root)))
            if(existingMo2!=null) return Pause("Mod Organizer is already running. Close it before resuming.");
        string phase=State(root);
        using(var current=Existing(Launcher(root)))
        {
            if(current!=null)
            {
                if(phase=="updating") return Monitor(root,current,token,progress);
                return Pause("The official launcher is already running. Let it finish, then confirm completion here. To retry automation, close it and resume.");
            }
        }
        // A previously interrupted first initialization might have partly changed the files.
        // Do not blindly repeat the official first-install operation.
        if(phase=="legacy")
            return Pause("An existing RC3 installation was detected. To protect custom mods and settings, setup will not rerun destructive first initialization. Use the official launcher or confirm an already completed installation.");
        if(phase=="initializing")
            return Pause("First initialization was interrupted. Check the MO2 game path in the official launcher and finish the installation there.");
        if(phase=="archives") PrepareMo2(root);
        using(var launcher=StartOfficial(Launcher(root)))
        {
            if(phase=="archives")
            {
                progress("Starting official First Install Initialization…");
                Save(root,"initializing");
                if(!StandardUi.WaitButton(launcher,token,"First Install Initialization"))
                {
                    Save(root,"archives");
                    return Pause("Could not locate the official initialization button. Complete first initialization in the launcher.");
                }
                var until=DateTime.UtcNow.AddMinutes(3);
                bool closed=false;
                while(DateTime.UtcNow<until && !launcher.HasExited)
                {
                    token.ThrowIfCancellationRequested();
                    using(var mo=Existing(Mo2(root)))
                    {
                        if(mo!=null)
                        {
                            try {StandardUi.TrySelectGameFolder(mo,Game(root));} catch(ElementNotAvailableException) {}
                            if(CorrectMo2(root) && StandardUi.Mo2MainWindow(mo))
                            {
                                Sleep(token,3000);
                                if(mo.CloseMainWindow())
                                {
                                    var exitAt=DateTime.UtcNow.AddSeconds(30);
                                    while(!mo.HasExited && DateTime.UtcNow<exitAt) Sleep(token);
                                    closed=mo.HasExited && CorrectMo2(root);
                                    if(closed) break;
                                }
                            }
                        }
                    }
                    Sleep(token);
                }
                if(!closed) return Pause("Mod Organizer initialization could not be verified automatically. Select the Anomaly folder if prompted, close MO2 and finish in the official launcher.");
                Save(root,"initialized");
            }
            if(!CorrectMo2(root)) return Pause("Mod Organizer game path does not match the selected Anomaly folder.");
            progress("Starting official Install / Update GAMMA…");
            if(!StandardUi.WaitButton(launcher,token,"Install / Update GAMMA","Install / Update G.A.M.M.A.","Install/Update GAMMA"))
                return Pause("Could not locate the official install/update button. Start it in the launcher.");
            Save(root,"updating");
            return Monitor(root,launcher,token,progress);
        }
    }
}

// UI Automation is isolated so pure recovery and config logic can be tested without a desktop.
static class StandardUi
{
    // Exact accessible button names only. Never use screen coordinates or blindly send keystrokes.
    internal static string Normalize(string title) => Regex.Replace((title??"").Replace("&","").Trim(),@"\s+"," ").ToLowerInvariant();
    static AutomationElement[] WindowsFor(Process process)
    {
        if(process.HasExited) return new AutomationElement[0];
        return AutomationElement.RootElement.FindAll(TreeScope.Children,new PropertyCondition(AutomationElement.ProcessIdProperty,process.Id)).Cast<AutomationElement>().ToArray();
    }
    static bool InvokeButton(Process process,params string[] labels)
    {
        var hits=new List<AutomationElement>();
        foreach(var win in WindowsFor(process))
        {
            foreach(AutomationElement e in win.FindAll(TreeScope.Descendants,new PropertyCondition(AutomationElement.ControlTypeProperty,ControlType.Button)))
                if(labels.Select(Normalize).Contains(Normalize(e.Current.Name)) && e.Current.IsEnabled && !e.Current.IsOffscreen)
                    hits.Add(e);
        }
        if(hits.Count!=1) return false;
        object pattern;
        if(!hits[0].TryGetCurrentPattern(InvokePattern.Pattern,out pattern)) return false;
        ((InvokePattern)pattern).Invoke();
        return true;
    }
    internal static bool WaitButton(Process launcher,CancellationToken token,params string[] labels)
    {
        var until=DateTime.UtcNow.AddSeconds(45);
        while(DateTime.UtcNow<until && !launcher.HasExited)
        {
            token.ThrowIfCancellationRequested();
            try {if(InvokeButton(launcher,labels)) return true;}
            catch(ElementNotAvailableException) { }
            StandardSetup.Sleep(token);
        }
        return false;
    }
    internal static bool TrySelectGameFolder(Process mo,string game)
    {
        foreach(var win in WindowsFor(mo))
        {
            string title=Normalize(win.Current.Name);
            if(!(title.Contains("select") || title.Contains("choose") || title.Contains("browse")) ||
               !(title.Contains("folder") || title.Contains("directory") || title.Contains("game"))) continue;
            var controls=win.FindAll(TreeScope.Descendants,Condition.TrueCondition).Cast<AutomationElement>().ToArray();
            var fields=controls.Where(e=>e.Current.ControlType==ControlType.Edit && e.Current.IsEnabled &&
                (Normalize(e.Current.Name)=="folder:" || Normalize(e.Current.Name)=="folder" || Normalize(e.Current.Name)=="folder name:" ||
                 Normalize(e.Current.Name)=="file name:" || Normalize(e.Current.Name)=="directory")).ToArray();
            var buttons=controls.Where(e=>e.Current.ControlType==ControlType.Button && e.Current.IsEnabled &&
                new[]{"select folder","choose folder","open","ok"}.Contains(Normalize(e.Current.Name))).ToArray();
            if(fields.Length!=1 || buttons.Length!=1) continue;
            object value,invoke;
            if(fields[0].TryGetCurrentPattern(ValuePattern.Pattern,out value) && buttons[0].TryGetCurrentPattern(InvokePattern.Pattern,out invoke))
            {
                var v=(ValuePattern)value;
                if(v.Current.IsReadOnly) continue;
                v.SetValue(game);
                if(String.Equals(v.Current.Value,game,StringComparison.OrdinalIgnoreCase))
                {((InvokePattern)invoke).Invoke();return true;}
            }
        }
        return false;
    }
    internal static bool Mo2MainWindow(Process mo)
    {
        var wins=WindowsFor(mo).Where(w=>!w.Current.IsOffscreen).ToArray();
        if(wins.Length!=1 || !wins[0].Current.Name.StartsWith("Mod Organizer",StringComparison.OrdinalIgnoreCase)) return false;
        object pattern;
        if(wins[0].TryGetCurrentPattern(WindowPattern.Pattern,out pattern) && ((WindowPattern)pattern).Current.IsModal) return false;
        return wins[0].FindAll(TreeScope.Descendants,new PropertyCondition(AutomationElement.ControlTypeProperty,ControlType.Button))
            .Cast<AutomationElement>().Any(b=>Normalize(b.Current.Name)=="run" && b.Current.IsEnabled && !b.Current.IsOffscreen);
    }
    internal static bool OfficialFinished(Process launcher)
    {
        foreach(var window in WindowsFor(launcher))
        {
            foreach(AutomationElement e in window.FindAll(TreeScope.Descendants,Condition.TrueCondition))
            {
                if(StandardSetup.CompletionText(e.Current.Name)) return true;
                object p;
                if(e.TryGetCurrentPattern(ValuePattern.Pattern,out p) && StandardSetup.CompletionText(((ValuePattern)p).Current.Value)) return true;
                if(e.TryGetCurrentPattern(TextPattern.Pattern,out p) && StandardSetup.CompletionText(((TextPattern)p).DocumentRange.GetText(200000))) return true;
            }
        }
        return false;
    }
}
