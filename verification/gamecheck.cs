using System;
using System.IO;
using System.Threading;
class GameCheck {
 static void Main(string[] args){
   var game=Directory.CreateDirectory(Path.Combine(Path.GetTempPath(),"gamma "+Guid.NewGuid())).FullName;
   try {
    var bin=Directory.CreateDirectory(Path.Combine(game,"bin")).FullName;
    var exe=Path.Combine(bin,"AnomalyDX11.exe");
    File.Copy(args[0],exe);
    foreach(var mode in new[]{"normal","crash","empty"}){
      Environment.SetEnvironmentVariable("TEST_GAME",mode);
      File.Delete(Path.Combine(game,"appdata","user.ltx"));
      if(Automation.Launch(game,CancellationToken.None,Console.WriteLine).Result != (mode=="normal")) throw new Exception(mode);
      Console.WriteLine("Passed "+mode);
    }
   }finally{Directory.Delete(game,true);}
 }
}
