param([switch]$TestBuild)
$ErrorActionPreference='Stop'
Push-Location $PSScriptRoot
try {
 $sdk = (dotnet --list-sdks | Select-Object -Last 1)
 if($sdk -notmatch '^(\S+) \[(.+)\]'){throw "Install the .NET SDK"}
 $compiler = Join-Path $Matches[2] "$($Matches[1])\Roslyn\bincore\csc.dll"
 $fx="$env:windir\Microsoft.NET\Framework64\v4.0.30319"
 $refs='mscorlib','System','System.Core','System.Windows.Forms','System.Drawing','System.Net.Http','System.Web.Extensions','System.Xml','System.Management','Microsoft.CSharp' | ForEach-Object {"/r:$fx\$_.dll"}
 $embedded=Get-ChildItem *.dll,*.txt,7zr.exe | ForEach-Object {"/resource:$($_.Name),$($_.Name)"}
 $options=@('/target:winexe','/win32icon:Gamma.ico','/out:GammaSetup.exe')
 if($TestBuild){$options=@('/target:exe','/main:Smoke','Smoke.cs','/out:Smoke.exe')}
 dotnet $compiler /nologo /nostdlib @options /platform:x64 /optimize @refs @embedded /r:Microsoft.Web.WebView2.Core.dll /r:Microsoft.Web.WebView2.WinForms.dll GammaSetup.cs Automation.cs
 if($LASTEXITCODE){throw 'Build failed'}
} finally {Pop-Location}



