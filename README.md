# GammaWizard

An unofficial Windows setup helper for S.T.A.L.K.E.R. Anomaly 1.5.3 and GAMMA RC3. No game or mod files are bundled. This is a preview. Full downloads and the complete Windows install still need testing.

## Getting started

1. Check the [GAMMA installation guide](https://github.com/Grokitach/Stalker_GAMMA/wiki/Installing-GAMMA) for game prerequisites including DirectX, Visual C++ x64 and .NET Framework 3.5. The helper targets Windows x64 with .NET Framework 4.8. Install [7-Zip](https://7-zip.org/) in Program Files for offline extraction.
2. On Windows, extract the source ZIP and double-click **build.cmd** to compile and test. Open **GammaWizard.exe**. It is unsigned. Use a normal user account.
3. Select a short, writable parent folder such as D:\Games on an internal drive. Allow at least 150 GB free, ideally 175–200 GB. Setup creates Anomaly and GAMMA beneath it. Only reuse trusted folders. Existing launchers are identified by name and cannot be verified.
4. Choose **Start setup**. If a host requires browser interaction, click the relevant mirror, download the individual .7z file anywhere, choose **Use local .7z** and retry. Do not download a whole folder as a ZIP.
5. Launch Anomaly, click Play, reach the menu, quit and close its launcher. Continue setup. In the GAMMA launcher check the version against the guide, run **First Install Initialization** once, select the Anomaly folder and close Mod Organizer. Click **Install / Update GAMMA** with defaults. After it finishes choose Play, Anomaly (DX11), Run.

## Downloads and cleanup

- The wiki is checked before a fresh install. Mirror URLs can refresh on known domains. Unexpected archive names or hashes stop setup for review. If GitHub is unreachable you can confirm use of bundled values. See guide-fixture.md for the expected files and hashes.
- ModDB and MediaFire resolution is best effort. Session checks, JavaScript and changed markup can prevent automatic downloads. Gofile and MEGA open in a browser. If all mirrors fail, check the official guide or community for a matching archive.
- Setup tries installed 7-Zip first, then a temporary copy of 7zr.exe from 7-zip.org pinned by SHA-256 to version 26.04. If the vendor updates it, install current 7-Zip manually.
- Each archive must pass SHA-256 before extraction. Setup stages files beside their destination and checks for the launcher before moving them into place. Temporary downloads are discarded on success, failure or cancellation. Interrupted downloads start over. Local archives are deleted only when you explicitly choose Yes after extraction.
- Setup does not modify antivirus settings or install prerequisites. Never run an untrusted existing launcher.

## Tests

Tests.cs checks wiki changes, mirror parsing and SHA-256. To exercise extraction and rollback too, create tiny.7z containing sample.txt with the word sample in the project root, then run Tests.exe with the absolute path to 7z.exe as its only argument.
