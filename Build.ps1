param([switch]$TestBuild)
$ErrorActionPreference='Stop'
Push-Location $PSScriptRoot
try {
 $sdks = @(dotnet --list-sdks)
 $sdk = $sdks | Where-Object { $_ -match '^10[.]0[.]100 ' } | Select-Object -First 1
 if (-not $sdk) {
  $sdk = $sdks | Where-Object { $_ -match '^[0-9]+[.][0-9]+[.][0-9]+' } | Select-Object -Last 1
  if ($sdk) { Write-Warning "Using local SDK $sdk (CI pins 10.0.100)." }
 }
 if($sdk -notmatch '^(\S+) \[(.+)\]'){throw "Install the .NET 10.0.100 SDK"}
 $compiler = Join-Path $Matches[2] "$($Matches[1])\Roslyn\bincore\csc.dll"
 $fx="$env:windir\Microsoft.NET\Framework64\v4.0.30319"
 $refs='mscorlib','System','System.Core','System.Windows.Forms','System.Drawing','System.Net.Http','System.Web.Extensions','System.Xml','System.Management','System.IO.Compression','System.IO.Compression.FileSystem','Microsoft.CSharp' | ForEach-Object {"/r:$fx\$_.dll"}
 $sources = (Get-ChildItem src/*.cs | Sort-Object Name).FullName
 $options=@('/target:winexe','/win32icon:Gamma.ico','/out:GammaSetup.exe')
 if($TestBuild){
  $tests = (Get-ChildItem tests/*.cs | Sort-Object Name).FullName
  $options=@('/target:exe','/main:Offline','/define:WINDOWS_SMOKE','Smoke.cs') + $tests + @('/out:Offline.exe')
 }
 dotnet $compiler /nologo /nostdlib /deterministic /resource:7zr.exe,7zr.exe @options /platform:x64 /optimize @refs GammaSetup.cs @sources
 if($LASTEXITCODE){throw 'Build failed'}
} finally {Pop-Location}
