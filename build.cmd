@echo off
setlocal
cd /d "%~dp0"
set "compiler=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
set "refs=/nologo /codepage:65001 /optimize+ /r:System.Drawing.dll /r:System.Windows.Forms.dll /r:System.Web.Extensions.dll /r:Microsoft.CSharp.dll"
"%compiler%" %refs% /target:winexe /out:GammaWizard.exe GammaWizard.cs || exit /b 1
"%compiler%" %refs% /target:exe /main:Tests /out:Tests.exe GammaWizard.cs Tests.cs || exit /b 1
Tests.exe || exit /b 1
