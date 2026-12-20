# GAMMA Setup · independent installer development

**This branch implements the independent installer backend, maintenance services, and offline verification pipeline, but live one-click installation remains gated until upstream live blockers are validated.** Offline tests exercise synthetic installations and HTTP/archive fixtures; they do not claim a verified playable GAMMA install.

The previous official archive wizard remains on [main](https://github.com/Huunguyen25/Gamma-Setup-Executable/tree/main). Neither the old launcher nor any external CLI is invoked by this branch.

## Implemented capabilities (offline-tested)

- **Source & catalog layer**: pinned `Stalker_GAMMA` maker/profile parser, archive deduplication keys, `SpecialRepos` descriptors/overlays (including wrapped `Stalker_GAMMA-<sha>/` folders), `ApiCatalog` JSON comparison (pending live schema capture), `ModDbResolver` (challenge detection → manual fallback), and `GitHubResolver` (pinned commit URLs, release assets, rate-limit headers).
- **Archive security**: native `7zr.exe` extraction for `.7z`, built-in managed `.zip` extraction (`ZipArchive`), optional discovered full `7z.exe` support for RAR/multipart, symlink/reparse/traversal/duplicate/compression-ratio checks, and top-level prefix stripping.
- **Resilient downloader & cache**: HTTP `Range`/`206` resume with `ETag`/`Last-Modified` and `Content-Range` validation, `416`/changed-validator restarts, authorized-HTTPS redirect checks, exponential backoff + `Retry-After`, concurrency gates, bandwidth throttling, `Standard`/`Minimal` cache modes, and confirmed safe cache pruning.
- **Config, journal, repair & updates**: `user.ltx` fresh/merge/backup/corrupt-reset handling, MCM/settings backup & restore, portable `ModOrganizer.ini` & `Play (MO2)` gating, persistent `InstallJournal` with crash reconciliation, patch-aware `tools/checksums.md5` integrity classification, targeted repair with rollback, confirmed shader cache cleanup, incremental `UpdateDiff` preserving custom mods, offline bundle export/import, per-volume storage preflight, and redacted diagnostic export.
- **WinForms GUI**: dark wizard shell with separate cache folder picker, `Standard`/`Minimal` mode toggle, per-volume free/peak space readout, `Verify / Repair`, `Maintenance…` screen, `Export logs`, and `Play (MO2)` (enabled only when a verified receipt and portable MO2 layout exist).

## Build and test

CI pins x64 .NET SDK `10.0.100` (local builds fall back to any installed SDK with a warning). Target remains Windows .NET Framework 4.8 WinForms.

```powershell
./Build.ps1
./Build.ps1 -TestBuild
./Offline.exe "$PWD\7zr.exe"
```

## Remaining live blockers

- Pin the official Mod Organizer 2 `v2.5.2` archive SHA-256 (`Mod.Organizer-2.5.2.7z`, `149,660,212` B; GitHub API publishes no digest).
- Resolve the 24 GitHub mod records lacking published MD5 digests in the live TSV API feed (`459/483` now have MD5 + archive name).
- Decide on `.rar` extraction support on clean Windows installs (`46` of `459` named archives are `.rar`; `279` `.zip`, `133` `.7z`, `0` multipart).
- Finalize overlay/target mappings for `gamma_setup` (`modpack_addons` + `modpack_patches`), `gamma_large_files_v2`, `teivaz_anomaly_gunslinger`, and the remaining unmatched profile entries.
- Run an authorized clean Windows full install, DX11 MO2 launch, and main-menu play test.

See [docs/independent.md](docs/independent.md) for module details, verified checks, blockers, and third-party inventory.
