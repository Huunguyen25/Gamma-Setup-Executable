using System;
using System.IO;
using System.Threading;
class AutomationTests
{
    static void Check(bool ok,string label) { if (!ok) throw new Exception(label); Console.WriteLine("Passed " + label); }
    static void Main(string[] args)
    {
        string root = Path.Combine(Path.GetTempPath(),"gamma test "+Guid.NewGuid());
        Directory.CreateDirectory(root);
        try
        {
            var game=Path.Combine(root,"Anomaly");
            var file=Path.Combine(Directory.CreateDirectory(Path.Combine(game,"appdata")).FullName,"user.ltx");
            Check(!Automation.Settings(file),"missing settings");
            File.WriteAllText(file,"vid_mode 1920x1080");
            Check(!Automation.Settings(file),"partial settings");
            File.AppendAllText(file,"\nrs_fullscreen off\nrenderer renderer_r4\n");
            Check(Automation.Settings(file),"valid settings");
            using (File.Open(file,FileMode.Open,FileAccess.Write,FileShare.None))
                Check(!Automation.Settings(file),"write lock");
            Check(!Automation.Launch(game,CancellationToken.None,Console.WriteLine).Result,"missing bin");
            var bin=Directory.CreateDirectory(Path.Combine(game,"bin")).FullName;
            File.WriteAllText(Path.Combine(bin,"AnomalyDX11.exe"),"dummy");
            Check(Automation.Launch(game,CancellationToken.None,Console.WriteLine).Result,"skip existing");
            var gamma=Directory.CreateDirectory(Path.Combine(root,"GAMMA")).FullName;
            var profile=Directory.CreateDirectory(Path.Combine(gamma,"profiles","G.A.M.M.A")).FullName;
            Directory.CreateDirectory(Path.Combine(gamma,"mods","test"));
            File.WriteAllText(Path.Combine(gamma,"ModOrganizer.exe"),"dummy");
            File.WriteAllText(Path.Combine(profile,"modlist.txt"),"+example");
            string ini=Path.Combine(gamma,"ModOrganizer.ini");
            File.WriteAllText(ini,"gamePath=@ByteArray(wrong)");
            Check(!Automation.Installed(root),"wrong game");
            File.WriteAllText(ini,"gamePath=@ByteArray("+game.Replace('\\','/')+")");
            Check(Automation.Installed(root),"correct game and mods");
            if(args.Length>0)
            {
                Automation.Run(args[0],root,"config",Console.WriteLine,true);
                Check(true,"CLI profile with spaces");
                foreach(string mode in new[]{"wrong","failure","missing","nonzero"})
                {
                    bool rejected=false;
                    try { Automation.Run(args[0],root,mode,Console.WriteLine,true); }
                    catch(Exception) { rejected=true; }
                    Check(rejected,mode);
                }
            }
        }
        finally { Directory.Delete(root,true); }
    }
}
