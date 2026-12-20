# GAMMA Setup

Unofficial Windows x64 wizard for Anomaly 1.5.3 and GAMMA RC3. Run GammaSetup.exe as a standard user. The official launcher can separately request administrator access. This tool never changes security settings.

## Automatic mode (experimental, fresh installs only)

Get the current Windows [FaithBeam stalker-gamma CLI](https://github.com/FaithBeam/stalker-gamma-cli/releases) separately. Extract its release with all accompanying files. Choose a short parent path such as D:\Games, click Automatic install, select the trusted stalker-gamma.exe, then click Install. This executes third-party code. Use a version supporting JSON output and STALKER_GAMMA_APPDATA. The CLI handles the full download and installation including MO2 setup and mods. This route skips the official GUI, local archives and the standalone DX11 launch. It uses the CLI's current mod list and download sources, which can differ from RC3.

Setup creates a private profile under .gamma-setup, checks its three paths and calls full-install. It never requests Defender exclusions. It checks the process exit code, JSON success, MO2 game path, DX11 executable, an enabled mod list entry and a populated mods directory. These checks do not prove every mod works. Start the game through MO2. Host challenges may still interrupt downloads.

Interrupt the CLI with Ctrl+C in its console. Check .gamma-setup/logs on failure. Setup will refuse to overwrite existing Anomaly, GAMMA, Cache or .gamma-setup folders. To retry a failed full-install with resume.txt, open PowerShell in the parent folder and use the same CLI version and profile:

```powershell
$env:STALKER_GAMMA_APPDATA = Join-Path $PWD '.gamma-setup'
& 'C:\Tools\stalker-gamma.exe' config
# Verify all paths before continuing. Replace the example CLI path as needed.
& 'C:\Tools\stalker-gamma.exe' full-install --resume
```

## Official archive mode

1. Choose an internal parent folder such as D:\Games. Setup creates Anomaly and GAMMA underneath it. Automatic downloads use that drive. The wizard checks for 150 GB of free space for a fresh install. It checks for some common runtime files and registry entries. See the [guide](https://github.com/Grokitach/Stalker_GAMMA/wiki/Installing-GAMMA) for the full prerequisites.
2. Review the files. Setup looks for the original filenames in the parent folder and the standard Downloads folder. Browse accepts renamed archives. New copy requests a fresh download without deleting your local file. Use Browse to switch files. Choose MediaFire, Gofile or MEGA in the GAMMA mirror dropdown. A detected local archive takes priority until you select New copy. Website opens a mirror externally. Rescan picks up new files. If a game folder already contains its expected executables, setup skips it without verifying its version or modifications. Only use trusted folders and a clean Anomaly installation.
3. Start setup. The integrated WebView2 browser tries to start ModDB and MediaFire downloads. If a host changes, requires interaction or blocks the embedded browser, close the mirror window, use Website and select the completed .7z via Browse. Gofile and MEGA use the regular browser and a file picker. If a mirror is offline, switch mirrors. If all hosts fail, check the project Discord linked in the guide.
4. For newly extracted Anomaly with no settings, setup starts bin\AnomalyDX11.exe with bin as working directory. A responsive window and stable, readable settings trigger a normal close request after at least 18 seconds. This is a heuristic and cannot confirm the main menu. If the menu stays open, quit normally. Setup checks the exit code and settings again. After three minutes it offers a manual check. Stop leaves the game running. Existing installations with missing settings require manual launch.
5. Open GAMMA Launcher from the last screen. Use First Install Initialization once. Point Mod Organizer at the Anomaly folder and close it. Run Install / Update G.A.M.M.A. with the defaults. Wait for installation to finish, then click Play and run Anomaly (DX11) in Mod Organizer.

## Recovery and maintenance

* No torrent, permanent download token, automated security prompt or antivirus exclusion is used. The wizard requires .NET Framework 4.8 and Windows x64. WebView2 Runtime is needed for in-app downloads. No separate archive program is required.
* Setup checks the raw GitHub wiki on each start, parses HTTPS links for the four supported hosts, and falls back to saved landing pages. A page being listed does not guarantee availability. Only the two supported versions are intended. New guide hashes require review and a rebuild. Links and checksum checks live in Sources and Package in GammaSetup.cs.
* The wiki RC3 digest starts with 2ceda178. The newer RC3 archive from the MediaFire folder starts with 00a55436. Both full SHA-256 values are accepted. MediaFire file metadata is obtained from the folder API. An unrecognized download is never extracted.
* Only a file downloaded inside the wizard in this session is eligible for cleanup. Closing a transfer can discard its partial file. Completed downloads are retained on extraction failure. Look for .gamma-*.7z in the install parent and select one with Browse to retry. Interrupted operations do not resume by byte. If cleanup is off, setup attempts to give successful downloads their normal filenames. It never overwrites an existing archive or game directory.
* Extraction uses a unique staging folder. A process crash may leave a .gamma-stage- folder. Existing incomplete installation folders must be checked separately or avoided by choosing another destination.

## Build and tests

From an extracted source folder on Windows with the .NET SDK and .NET Framework 4.8 installed, run Build.ps1 in PowerShell. No NuGet restore is required. The main target is a Windows GUI executable. Run Build.ps1 -TestBuild and then .\Smoke.exe --mirrors to test mirror selection without downloading files. For the full developer tests, run Build.ps1 -TestBuild and then Smoke.exe from the same directory on a machine satisfying the free-space and runtime checks. The smoke test uses disposable fixtures on the system drive and never launches the games.

The mirror regression test cycles through the three hosts and checks that the selection survives a rescan. The smoke test covers staged extraction, preserving the user archive, removing a managed archive, rejecting a bad hash and avoiding overwrite. A complete fresh live installation through the new executable was not performed.

## Included components

* [7zr.exe](https://7-zip.org/download.html) 26.04 x86 reduced 7-Zip console extractor, Igor Pavlov, public domain. SHA-256 256FECA8E274E5DA655E2A284FABAFD9F554365EB164862089DACD4E8276D282. Runs hidden.
* [Microsoft.Web.WebView2 1.0.3537.50](https://www.nuget.org/packages/Microsoft.Web.WebView2/1.0.3537.50) includes the .NET Framework controls and x64 loader. LICENSE.txt and NOTICE.txt are included in source and embedded in the executable. Browser data is kept in LocalAppData\GammaSetup\Browser.
* The build is unsigned. Game and mod data are not distributed with the installer.


## Prototype verification

Compiled against .NET Framework 4.8 reference assemblies. Simulated tests ran under Mono on Linux. No Windows game, live CLI downloads or real MO2 launch were tested. AutomationTests.cs can be built with Automation.cs and System.Web.Extensions. Run verification/run.sh under Linux with Mono and Python 3 for all fixtures.
