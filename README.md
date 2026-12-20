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

- Capture and validate the live GAMMA API schema (`stalker-gamma.com/api/client/v1/mods/list`).
- Resolve 465 mod records lacking published digests and 15 unmatched MO2 profile folder names.
- Confirm layouts/LFS behavior and pin commits for `gamma_setup`, `gamma_large_files_v2`, and `teivaz_anomaly_gunslinger`.
- Pin the official Mod Organizer 2 v2.5.2 release archive SHA-256.
- Run an authorized clean Windows full install, DX11 MO2 launch, and main-menu play test.

See [docs/independent.md](docs/independent.md) for module details, verified checks, blockers, and third-party inventory.
