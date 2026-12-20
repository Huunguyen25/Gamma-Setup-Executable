param([switch]$TestBuild)
$ErrorActionPreference='Stop'
Push-Location $PSScriptRoot
try {
 $sdk = (dotnet --list-sdks | Where-Object { $_ -match '^10[.]0[.]100 ' } | Select-Object -First 1)
 if($sdk -notmatch '^(\S+) \[(.+)\]'){throw "Install the .NET 10.0.100 SDK"}
 $compiler = Join-Path $Matches[2] "$($Matches[1])\Roslyn\bincore\csc.dll"
 $fx="$env:windir\Microsoft.NET\Framework64\v4.0.30319"
 $refs='mscorlib','System','System.Core','System.Windows.Forms','System.Drawing','System.Net.Http','System.Web.Extensions','System.Xml','System.Management','Microsoft.CSharp' | ForEach-Object {"/r:$fx\$_.dll"}
 $sources = (Get-ChildItem src/*.cs).FullName
 $options=@('/target:winexe','/win32icon:Gamma.ico','/out:GammaSetup.exe')
 if($TestBuild){$options=@('/target:exe','/main:Offline','/define:WINDOWS_SMOKE','Smoke.cs','tests/Offline.cs','tests/HttpFixtures.cs','/out:Offline.exe')}
 dotnet $compiler /nologo /nostdlib /deterministic @options /platform:x64 /optimize @refs GammaSetup.cs @sources
 if($LASTEXITCODE){throw 'Build failed'}
} finally {Pop-Location}
