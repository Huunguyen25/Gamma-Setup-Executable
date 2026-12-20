# Independent installer development notes

## Baseline and scope

Branched from `main` at `13cb928d84544a17ce797b9cc076407ebaa0582f`. This branch implements an independent backend with no dependency on external CLIs, the RC3 archive, or automatic Anomaly launch. No game content is checked in, and nothing is merged to `main` or published without approval.

## Module architecture

- `src/Catalog.cs` — `Guard` utilities, `Catalog` maker/profile parser (`Stalker_GAMMA` commit `91ad3917ee9d13ddc43e734fc85c4c895206ad21`, definition `v920`), `Mod` deduplication keys & provenance, `SpecialRepos` descriptors & `DirectoriesOnly` overlay helper, `ApiCatalog` live TSV parser (plus JSON compatibility helper), and `Catalog.MatchProfile` separating exact matches, case-only mismatches, and missing entries.
- `src/Archive.cs` — Native `7zr.exe` `.7z` extraction, built-in managed `.zip` extraction (`ZipArchive`), optional discovered full `7z.exe` support for RAR/multipart archives, compression-ratio guards, Unix/Windows symlink & reparse rejection, duplicate case-insensitive detection, and GitHub top-level prefix stripping.
- `src/Cache.cs` — Content-addressed cache with `cache-index.json`, `Standard`/`Minimal` modes, `CollectProtectedHashes` (protects catalog pins, active `install.json` receipt, active `install-journal.json` in cache or install dir, and `bundle.json` manifests), previewed/confirmed pruning, concurrency gates, bandwidth throttling, authorized-HTTPS redirects, HTTP `Range`/`206` resume, and `null` ETA when total length is unknown.
- `src/Sources.cs` — `ModDbResolver` (mirror parsing + anti-bot/CAPTCHA detection → `ManualFallbackRequired`), `GitHubResolver` (pinned commit URLs, release assets, `X-RateLimit-Reset`), and `ManifestResolver` live-readiness blocker evaluation (now including `.rar` extractor checks).
- `src/PlanBuilder.cs` — Trusted orchestration layer with bounded concurrent downloads, per-SHA deduplication, pause/resume gate, 4-tier download recovery ladder (`OfficialSource -> VerifiedMirror -> LocalCache -> ManualFallback`), thread-safe `InstallJournal` updates (stored in `cache.Root`), `InstallJob.Fresh`, `UserLtx.MergeWithOfficialDefaults`, and optional `Minimal` cleanup.
- `src/Profiles.cs` — `InstallProfileRegistry` for multiple named independent installs (`Stable`/`Experimental`/`Custom`, overlap rejection, MO2 profile enumeration) and `Mo2ModManager` for safe `modlist.txt` enable/disable toggles with automatic backup.
- `src/Storage.cs`, `src/Config.cs`, `src/Journal.cs`, `src/Repair.cs`, `src/Updater.cs`, `src/InstallJob.cs`, `src/Review.cs`, `GammaSetup.cs` — Per-volume storage preflight, `user.ltx`/MCM backup & merge, `Mo2Launcher` portable readiness gating, crash-reconciled journal, redacted diagnostics, patch-aware `tools/checksums.md5` repair with rollback, confirmed shader cache & ReShade cleanup previews, incremental `UpdateDiff` + offline bundles, progress bar, separated `Verify` and `Preview / Repair`, `Import offline bundle`, `Saved profiles`, `Restore backup`, and gated live install.

## Live upstream audit findings (2026-12-19)

| Source | Status | Exact findings |
| --- | --- | --- |
| `https://stalker-gamma.com/api/client/v1/mods/list` | **Captured & verified** | Returns **TSV (`modpack_maker_list` format), NOT JSON**. 129,424 B, SHA-256 `8f9f39d3dac99508d9587792c58cec88cc60332bf12c0119dd0bb583e1763de0`. 502 lines, 483 mods, 19 categories, 0 parse errors (441 ModDB / 42 GitHub). **459/483 include MD5 + archive name**; only **24 GitHub URLs lack MD5**. Matches pinned `maker.txt` across all 483 rows (only col 0–3 diff is a trailing space on row 232 col 1). Archive formats: **279 `.zip`, 133 `.7z`, 46 `.rar`, 0 multipart**. |
| `Grokitach/Stalker_GAMMA` (`91ad3917...`) | **Metadata verified; overlay unvalidated** | `Validated = false` (corrected). `.gitattributes` confirms **no Git LFS** (`*.xml` windows-1251, `*.ltx` INI, `*.script` Lua). `G.A.M.M.A_definition_version.txt` = `920`. |
| `Grokitach/gamma_setup` (`cb58077b...`) | **Root layout verified; overlay unvalidated** | Contains **both** `modpack_addons/` (10 folders) **and** `modpack_patches/` (`appdata/`, `bin/`, `gamedata/`). Added `GammaSetupPatches` overlay spec. |
| `Grokitach/gamma_large_files_v2` (`d83de011...`) | **Root layout verified; overlay unvalidated** | Contains 9 mod folders (incl. `G.A.M.M.A. Large Files`, `Retrogue's Additional Weapons`, `Boomsticks and Sharpsticks 2022 Guns`) + `LICENSE`/`README.md` (`DirectoriesOnly = true` excludes root files). |
| `Grokitach/teivaz_anomaly_gunslinger` (`d31ed61d...`) | **Root layout verified; targets unvalidated** | Does **NOT** have a root `gamedata/` folder; contains 8 weapon folders (`AEK`, `Groza`, `MP5TACO, MP5, MP5SD`, `P90`, `PISTOL PACK SERIES REPLACER`, `PM,PB,PMM, APS`, `SIG550`, `TOZ`). |
| `ModOrganizer2/modorganizer` `v2.5.2` | **Asset confirmed; SHA-256 unpinned** | `Mod.Organizer-2.5.2.7z` = `149,660,212` bytes. GitHub release API publishes an empty `digest` field for this release. SHA-256 must be pinned from an authorized download. |

### Breakdown of the 15 exact-case unmatched MO2 profile entries

1. **Case-only mismatch (1)**: `#497- Better Upgrade Tooltips - verdatim` (`Verdatim` in `modlist.txt`).
2. **Provided by `gamma_large_files_v2` (3, placeholder ModDB URL `222467`)**: `#271` (`G.A.M.M.A. Large Files`), `#314` (`Retrogue's Additional Weapons`), `#365` (`Boomsticks and Sharpsticks 2022 Guns`).
3. **Known name aliases (3)**: `#76` (`76- Boomsticks and Sharpsticks - Mich`), `#207` (`Anomaly Magazines Redux (need to disable GAMMA unjam reload same key)`), `#302` (`302- Minimalist companion UI - Kageeskl`).
4. **Absent from `modlist.txt` (8 — kept flagged, never auto-dropped)**: `#264`, `#387`, `#391`, `#398`, `#401`, `#402`, `#472`, `#488`.

## Verified vs remaining blockers

### Verified offline (local automated suite)
- `Build.ps1` and `Build.ps1 -TestBuild` compile cleanly (x64, .NET Framework 4.8, 0 errors, 0 warnings).
- **102 `PASS` checks** in `Offline.exe`, including `ArchiveOptions.ExpectedMd5`, `Cache` fast-path metadata skip + `forceRehash` tamper detection + per-SHA concurrency serialization, concurrent `PlanBuilder` + 4-tier recovery ladder, `InstallProfileRegistry` overlap checks, `Mo2ModManager` safe toggle with backup, `PreviewReShadeCleanup`, live TSV `ApiCatalog`, `DirectoriesOnly` overlay, `Cache.CollectProtectedHashes`, and `.rar` readiness gating.

### Remaining blockers before enabling live one-click install
- Pin `Mod.Organizer-2.5.2.7z` SHA-256 from an authorized download.
- Decide how to handle the **46 `.rar` archives** on clean Windows installs (bundle a licensed RAR-capable extractor vs require local `7z.exe` / manual extraction).
- Pin commits/digests for the **24 GitHub mod records** that have no published MD5 in the live API feed.
- Finalize explicit mappings for the **8 absent + 3 alias + 3 `gamma_large_files_v2`** maker entries and per-folder targets for `teivaz_anomaly_gunslinger` and `gamma_setup/modpack_patches`.
- Run an authorized clean Windows full install, verify MO2 portable config, `user.ltx`, MCM, DX11 launch, reach the main menu, and test interruption/update/repair.

## Third-party inventory

The project uses its existing UI and icon. `LICENSE.txt` and `NOTICE.txt` cover Microsoft dependencies from the prior WebView2 interface. Bundled `7zr.exe` 26.04 is documented as public domain (SHA-256 checked in CI). The GPL-3.0 `FaithBeam/stalker-gamma-cli` repository was used only as a technical format reference; no code is vendored or executed.
