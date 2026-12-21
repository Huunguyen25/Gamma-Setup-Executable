# GAMMA Setup • Standard + Advanced Windows installer

Experimental Windows x64 build. **Standard is the default:** it restores the original main-branch Anomaly 1.5.3 / GAMMA RC3 download and SHA-256 verification workflow, including MediaFire, Gofile and MEGA choices and local archive selection. RC3 is a bootstrap archive, not a fully installed modpack. The official GAMMA launcher performs the remaining mod installation and may still require network access or user interaction. No game content is bundled.

**Standard workflow:** choose a fresh folder, review the archives, and start setup. Archives are kept by default in the install root's `.gamma-cache/downloads`. Standard preserves valid existing user.ltx settings. If missing, it first retrieves the same SHA-256-pinned GAMMA default configuration used by Advanced (using the local verified cache when available), checks its syntax and renderer, and creates user.ltx without opening the game. If the verified defaults cannot be retrieved or validated, it starts Anomaly DX11 as a fallback, monitors user.ltx for stable contents and a responsive window, requests a normal close, and verifies settings after exit. The fallback also supports engines that write settings on normal shutdown. An existing invalid or unreadable settings file is left untouched and requires review rather than silent reset. It binds the portable MO2 game path while preserving unrelated INI sections, then attempts the official launcher’s First Install Initialization and Install / Update GAMMA using exact accessible controls. It may select a recognized MO2 folder picker and closes MO2 only after recognizing its main window and validating the selected game path. Existing RC3 installations without a Standard checkpoint are not automatically reinitialized. If controls, game startup, permissions, or official completion cannot be verified, the wizard pauses with manual official-launcher/confirmation options instead of marking installation complete. Manual confirmation also checks the profile and enabled mod folders. Stop cancels monitoring without killing the official launcher. Setup does not bypass host restrictions.

**Advanced mode** switches to the independent wizard inside the same window, keeping the selected location. It downloads individual archives and retains all its existing resume/checksum/mirror recovery behavior. Use different folders for Standard and Advanced; mode markers and existing-layout checks prevent mixing. Existing Advanced downloads and installed mods are preserved. Full Windows UI interaction and live official launcher completion remain unverified.

## Install location (both modes)

Choose a drive or parent folder; setup appends `STALKER` automatically in both the path preview and the actual installation, even when the selected parent contains older setup files. The folder is created only when setup starts. For example, selecting `D:\Games` installs to `D:\Games\STALKER`; selecting `D:\` installs to `D:\STALKER`. Selecting the STALKER folder itself does not append it twice. Both modes use this same structure:

```text
STALKER/
  Anomaly/
  GAMMA/
  .gamma-cache/
    downloads/
```

Use **Advanced mode** or **Standard mode** in the same footer position to switch without opening another window. The selected location is carried across. The two installation modes cannot mix in the same root. If you have an installation or interrupted setup from an older build at a different root, enable **Resume older installation (use its original folder)** and select its actual root. Setup will verify that an existing installation is present and will not rename or relocate it. Leave this option unchecked for new installations. Existing Standard archives in `.gamma-standard-cache` will still be detected and verified, while new downloads use `.gamma-cache/downloads`. Existing local archives are read in place. External mirror downloads in a regular browser should be saved to the displayed cache path; browser-controlled download destinations cannot be enforced. The separate Advanced cache selector has been removed so new downloads stay within the install parent.

## Advanced: install or resume

1. Extract GammaSetup.exe from the GammaSetup-Windows-x64 workflow artifact. Run it as a normal user on Windows with .NET Framework 4.8. Check [game prerequisites](https://github.com/Grokitach/Stalker_GAMMA/wiki/Installing-GAMMA) first.
2. Choose a short path on an internal drive. Allow approximately 150 GB for a fresh installation, with extra room for extraction. Browse adds STALKER to the selected parent by default. The text field shows the exact destination. New installs default to C:\Games\STALKER.
3. For an interrupted setup outside the STALKER convention, enable **Resume older installation** and select the original folder containing Anomaly and GAMMA (for example C:\Games). Choose Resume setup. The default cache remains under the original root; if an older build used a separate external cache, its files are left untouched and can be selected/imported manually. Do not move or delete the three folders or run two installers against the same location.
4. If a host requires a browser, choose the affected item, click Open source, download the archive, then Choose archive and Try again. Select all needed items before retrying. Selected paths are held for this session. The cache downloads folder also accepts files under their requested names. ZIP and 7z work out of the box. RAR and multipart archives need a full [7-Zip](https://7-zip.org/) installation.
5. Once setup finishes, open MO2 and run Anomaly (DX11). Check your MO2 profile before starting a game. Back up existing saves, settings and custom mods before trying experimental builds.

## Where files go

- Anomaly contains the game, patches, appdata and saves.
- GAMMA contains MO2, its portable profile and mods.
- .gamma-cache contains downloaded archives, verified metadata, temporary work, backups and diagnostics. Keep it for retries. Setup can re-extract downloaded repositories without downloading them again. The cache is separate from your game saves.
- install-live.json records completed live setup. The older install.json belongs to the receipt-based pipeline. Live Verify checks the executable, portable layout and enabled mod folders. It does not provide full checksum-based repair.

## Troubleshooting

If an older build reports "Suspicious compression ratio in ZIP entry" for a DDS texture during step 3, use the updated executable and resume from the same root and cache. Managed ZIP extraction now limits total expanded bytes, verifies actual output lengths and checks destination free space instead of rejecting high compression ratios alone. Path, entry-count, hash, duplicate and link protections remain; the 7-Zip listing ratio check is unchanged.

For a step 3 path error on the old build, run the updated executable against the same root. It removes the GitHub revision wrapper before checking Windows path length. The final game paths must still fit Windows and MO2 limits. A corrupted repository ZIP is replaced after successful download, with the previous copy kept alongside it. Check pending-downloads.txt or missing-mods.txt in the cache when setup pauses. The Offline option applies to source review only.

### Individual mod downloads and resume

ModDB requests are serialized and paced. Public GAMMA mirror availability (older launcher TSV format) is consulted at most once per installation when multiple eligible links are advertised; the public GitHub mirror list is a bounded fallback. Only actual links advertised by ModDB are ranked, and missing or unrecognized advisory data leaves provider order intact. Ordinary mirror failures refresh the advertised mirror list and retry within a bounded budget; transient failures receive one final pass after the main queue. A browser challenge or three consecutive forbidden responses pause ModDB, while a server-provided cooldown is saved across resume clicks. GitHub downloads and local/verified cache archives can continue. For HTTP 429 or a temporary server error with Retry-After, Advanced waits once per phase when the remaining cooldown is at most ten minutes. The countdown can be stopped. After the deadline it retries pending work. Longer waits, repeated restrictions and browser verification require attention. The pending list distinguishes failed requests from deferred work. The installer does not bypass browser verification or change IP addresses.

Published archive checksums allow partial downloads to resume on another authorized mirror; the entire archive is checked before promotion. Without a checksum, the original URL and a strong ETag must match. The live resume checkpoint is updated at most every 30 seconds and on graceful exit from the mod phase, not for every progress event. Advanced records a separate base receipt after each successful recipe. Resume verifies the recipe, revision and SHA-256 inventory of selected files. When the source archive is available, its SHA-256 must also match. Legacy folders without receipts are rebuilt.

Download recovery architecture was informed by the public `FaithBeam/stalker-gamma-cli` project and HTTP standards; this implementation is independent and does not bundle or link its code.

The Advanced step 4 count is now **checked**, with separate installed, already-present and pending counts. Conflicting filenames from distinct source/digest identities use separate local archive names; this prevents accidental cross-source cache reuse but does not establish the correctness of upstream metadata. Published MD5 is checked when provided. A checksum mismatch in an existing archive triggers reacquisition; unverified archives are not authenticated by local hashing alone.

Advanced downloads the four pinned repositories early and waits for all base recipes before applying overlays. A replaced base folder is retained under GAMMA/.previous-<id>-<number>. Unrelated files carry forward. Allow disk space for these backups. A legacy live-core-checkpoint.json is ignored.

After the base pass, setup applies large files, Gunslinger, Stalker_GAMMA and gamma_setup in that order. The relative precedence of these repositories still needs comparison with a clean official install. Missing enabled folders block completion and appear in the cache's missing-mods.txt. Anomaly patches run after profile configuration. If interrupted, resume rechecks bases and replays all overlays, including any that changed a base file. This can require reselecting a manual archive for a damaged base.

Diagnostics remain in memory (up to 5,000 events); use Export logs directly on the paused screen or in Maintenance to write a report. No continuous diagnostic disk writes occur.

## Build and test

CI pins SDK 10.0.100. The runtime target is .NET Framework 4.8. Run these commands from PowerShell in the repository root.

```powershell
./Build.ps1
./Build.ps1 -TestBuild
./Offline.exe "$PWD\7zr.exe"
```

The executable embeds the checksum-checked reduced 7zr extractor. The test suite uses dummy game data and HTTP fixtures, including the live wizard pipeline from a partial step 3 install. No modpack or game content is bundled.

## Known limits

- The MO2 archive size is checked but no trusted upstream SHA-256 is pinned. Some mod sources also lack a published digest. A locally computed hash cannot establish authenticity.
- The pinned profile and maker list control ordering. Only matching API records enrich archive metadata. Hosts can change, throttle, or require manual interaction. Unresolved enabled mod folders prevent completion.
- The four core repositories and overlay order, special mod variants, real RAR archives, MO2 first launch and the game main menu still require authorized live validation. Maintenance functions for receipt-based installs are not all integrated with the live wizard.


### Recovering blocked or missing mod archives

A Cloudflare challenge triggers a five-minute local cooldown (unless the provider supplies Retry-After). Resume can still install GitHub or locally available archives during this period. Opening a source in your regular browser remains the supported manual path; no challenge bypass is attempted. The pending list includes available MD5 compatibility checksums. Use **Use GAMMA downloads…** before installation or **Import and resume…** when paused to choose an existing STALKER root, GAMMA directory, or archive directory. Advanced checks known download folders (including GAMMA/downloads and the legacy standard cache) and can reuse renamed ZIP/7z/RAR archives by matching published MD5. Archive hashing is lazy and the index is kept in memory for each run; extraction rechecks the checksum. Browser Downloads retains name-based lookup unless explicitly selected for checksum scanning. No drive-wide search, copying or deleting imported archives. For archives without a published digest, use **Choose archive** for the specific mod. The selected import folder is remembered in the cache.

Catalog enrichment now tolerates changes in row numbering while requiring an unambiguous matching source and extraction instructions. The stale Mark Switch GitHub URL is corrected to its renamed repository (same repository ID and main branch). The original pinned mod folder and instructions are retained. 7-Zip validation distinguishes directory and deletion metadata from empty files and reports missing paths rather than just “Incomplete extraction.”

### Check an existing official download folder

In Advanced, select **Tools → Maintenance → Compare downloads** and choose the official GAMMA folder. The check runs offline and reads the archives in place. You can stop it, or copy the report from the results screen. It counts start-page and mirror references in the launcher's local text lists without printing URLs. A reference does not establish which request was made at runtime.

The v920 index covers 384 distinct ModDB archives, including the main menu theme and Visible Body. The report excludes GitHub downloads, core repositories and installed MO2 folders. An unverified file has the expected name but could not be validated. A missing file had no matching archive in this directory. To use matching files in Advanced, select **Use GAMMA downloads…** and keep the destination separate from the official install.

The embedded index contains only ModDB IDs, published compatibility MD5 values and archive names derived from the [GAMMA catalog](https://stalker-gamma.com/api/client/v1/mods/list). It fills missing metadata only for the pinned maker file with SHA-256 `6acb4720f705bbecf0a61cb4ff5aa4ee3b38fb4843cd417ab032e2a1f96fadc4`. Live checksum records take precedence. The index does not provide direct download links or authenticate archives.
