# Independent installer development notes

## Baseline and scope

Branched from `main` at `13cb928d84544a17ce797b9cc076407ebaa0582f`. The other existing branch at `5f4d125` used a third-party installer. This branch implements an independent backend with no dependency on external CLIs, the RC3 archive, or automatic Anomaly launch. No game content is checked in, and nothing is merged to `main` or published without approval.

## Module architecture

- `src/Catalog.cs` — `Guard` path/hash/atomic-write utilities, `Catalog` maker/profile parser (pinned `Stalker_GAMMA` commit `91ad3917ee9d13ddc43e734fc85c4c895206ad21`), `Mod` deduplication keys & provider/digest provenance, `SpecialRepos` descriptors & overlay helpers, `ApiCatalog` JSON parser/comparison (schema not yet live-validated), and `ProfileMatcher`.
- `src/Archive.cs` — Native `7zr.exe` `.7z` extraction, built-in managed `.zip` extraction (`System.IO.Compression.ZipArchive`), optional discovered full `7z.exe` support for RAR/multipart archives (with clear errors when absent), compression-ratio guards, Unix/Windows symlink & reparse rejection, duplicate case-insensitive detection, and GitHub top-level prefix stripping.
- `src/Cache.cs` — `Cache` content-addressed storage with `cache-index.json`, `Standard`/`Minimal` cache modes, previewed & confirmed pruning (protects pinned, active, partial, and user-supplied files), global/per-host concurrency gates, optional bandwidth throttling, authorized-HTTPS redirect following (no downgrade/unapproved host), HTTP `Range`/`206` resume with `ETag`/`Last-Modified` and `Content-Range` validation, `416`/changed-validator clean restart, exponential backoff + jitter with `Retry-After`, and real speed/ETA progress (`null` ETA when total length is unknown).
- `src/Sources.cs` — `ModDbResolver` (safe HTML mirror link extraction and anti-bot/CAPTCHA detection returning `ManualFallbackRequired` without attempting any bypass), `GitHubResolver` (commit-pinned archive URLs, release asset JSON parsing, `X-RateLimit-Reset` parsing), and `ManifestResolver` live-readiness blocker evaluation.
- `src/Storage.cs` — Per-volume storage preflight (`Standard` vs `Minimal` peak/final estimates), overlapping-path rejection, and byte formatting.
- `src/Config.cs` — `UserLtx` parser/backup/merge/missing-restore/corrupt-reset (never silently overwrites), `McmBackup` backup/restore for `axr_options.ltx` / `user.ltx` / profile lists / MCM cache, and `Mo2Launcher` portable readiness checks + direct `ModOrganizer.exe` launch.
- `src/Journal.cs` — Schema-versioned `InstallJournal` with atomic writes, per-item lifecycle states, crash/restart disk reconciliation (never trusts stale `DownloadedVerified` markers), and `DiagnosticsLog` secret/user-profile redaction.
- `src/Repair.cs` — Patch-aware integrity verification (`Anomaly/tools/checksums.md5` + receipt SHA-256) classifying `StockValid`, `ExpectedGammaReplacement`, `UserOwned`, `GameGenerated`, `Missing`, `Corrupt`, and `ExtraUnknown`; targeted repair with backup & rollback; confirmed shader cache cleanup preview.
- `src/Updater.cs` — `UpdateDiff` (detects added, archive-changed, instruction-changed, removed-managed, and preserved-custom mods), transactional file replacement/removal with rollback (refuses user-owned paths), and offline bundle export/import (reports missing/corrupt archives without touching the network).
- `src/InstallJob.cs` — Staging orchestrator supporting wrapped `Stalker_GAMMA-<sha>/G.A.M.M.A/` archives, `AdditionalRepos` overlays, deduplicated archive extraction across logical mods, journal persistence, and detailed patch-aware verification.
- `src/Review.cs` — Source review report generator (Schema 2) including deduplication count, unmatched profile entries, storage preflight, and live blockers.
- `GammaSetup.cs` — WinForms wizard keeping the existing visual theme with separate cache folder selection, `Standard`/`Minimal` toggle, per-volume space readout, `Verify / Repair`, `Maintenance…` screen (shader cache cleanup, cache prune, settings backup, journal check, readiness check, redacted diagnostic export), and `Play (MO2)` gated on `Mo2Launcher.CanLaunch`.

## Verified vs blocked

### Verified offline (local automated suite)
- `Build.ps1` compiles `GammaSetup.exe` cleanly (x64, .NET Framework 4.8, zero warnings) and `Build.ps1 -TestBuild` builds `Offline.exe`.
- 88 `PASS` checks in `Offline.exe` covering: WinForms smoke check, strict metadata allowlist/retries, HTTP `206` Range resume, changed-ETag & `416` restarts, authorized HTTPS redirect vs unauthorized/downgrade block, unknown-length `null` ETA, native `7zr.exe` & managed ZIP extraction/security/stripTopLevel, multipart/RAR detection, compression-ratio bomb check, `user.ltx` merge/backup/corrupt handling, MCM backup/restore, patch-aware `tools/checksums.md5` classification, targeted repair + rollback, confirmed shader cache cleanup, journal crash recovery, deduplicated mod extraction + wrapped repo overlays, `Mo2Launcher` gating, update diff preserving custom mods, safe cache pruning, offline bundle export/import, storage overlap rejection, `ApiCatalog`, `ModDbResolver`, `GitHubResolver`, and diagnostic redaction.

### Still blocked or untested live
- Live GAMMA API schema (`https://stalker-gamma.com/api/client/v1/mods/list`) has not been captured and validated yet (`ApiCatalog.LiveSchemaValidated == false`).
- 465 of 483 records in the pinned maker list have no published digest.
- 15 generated folder names have no exact match in the pinned 773-entry MO2 profile.
- Candidate commits for `gamma_setup` (`cb58077bb9aca5c485702a63821b3381abc8722e`), `gamma_large_files_v2` (`d83de0111c6060edfe7ae27e2102288ed0555aa2`), and `teivaz_anomaly_gunslinger` (`d31ed61d91629329dec67c81706959ec8b2fd642`) still need live layout and LFS confirmation.
- `ModOrganizer2/modorganizer` v2.5.2 release archive SHA-256 is not yet pinned from an authorized download.
- No real full Anomaly + MO2 + GAMMA download, install, DX11 launch, or main-menu play test has been run.
- Live ModDB challenge flow, real-world third-party RAR/split archives, clean Windows VM deployment, and self-contained .NET 10 migration remain pending.

## Third-party inventory

The project uses its existing UI and icon. `LICENSE.txt` and `NOTICE.txt` cover Microsoft dependencies from the prior WebView2 interface. Bundled `7zr.exe` 26.04 is documented as public domain (SHA-256 checked in CI). The GPL-3.0 `FaithBeam/stalker-gamma-cli` repository was used only as a technical format reference; no code is vendored or executed.
