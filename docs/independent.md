# Independent installer development notes

## Baseline and scope

Branched from main at 13cb928d84544a17ce797b9cc076407ebaa0582f. The other existing branch at 5f4d125 used a third-party installer. The new workflow has read-only repository permissions and has no publishing step. No game content is checked in.

## Data flow and boundaries

- GammaSetup.cs owns the WinForms shell, system prerequisite checks, folder validation, cancellation and progress. Source review reports disk capacity. A production live installation still needs a per-volume staging estimate and free-space gate.
- src/Review.cs and src/Catalog.cs bind three SHA-256 values to Stalker_GAMMA commit 91ad3917ee9d13ddc43e734fc85c4c895206ad21. The values were computed locally from the pinned Git blobs and checked against their Git object IDs. They are not publisher signatures. The Anomaly 1.5.3 SHA-256 comes from the existing installer and installation guide. The wizard does not fetch the base archive.
- src/Cache.cs admits only those three pinned URLs for remote metadata. Redirects are disabled. Retryable responses and transport failures get up to three requests. Long Retry-After requests stop the operation. Downloads stay in unique partial files until SHA-256 matches. Offline mode constructs no HTTP client. Downloads restart from scratch after interruption. There is no resumable byte transfer yet.
- src/Archive.cs checks a trusted 7z input under a read lock, inspects native listings, bounds expanded sizes and checks resulting file sizes and links. Extraction is restricted to the test pipeline. Listing inspection is not a sandbox. More adversarial native tests are required before processing arbitrary third-party archives. ZIP, RAR, split archives and unreviewed binary plugins are unsupported.
- src/InstallJob.cs accepts a resolved in-memory plan. Only the offline harness builds one today. It uses a sibling staging directory and exclusive lock. The fixture expands source trees, verifies matching maker list, profile and defaults, applies selected mod folders in order, overlays addons and patches, and generates portable MO2 files. It records final hashes after overlays, then renames the complete folder into place. No existing installation is modified. The profile, overwrite directory, appdata and MO2 INI are excluded from managed-file verification. Receipt hashes detect changes relative to local state and are not authenticated. No repair, update or backup transaction exists yet.
- tests/Offline.cs and tests/HttpFixtures.cs exercise synthetic installations, errors and HTTP responses. Smoke.cs opens the wizard on Windows. No tests launch the actual game or Mod Organizer.

## Upstream evidence and blockers

The pinned maker list contains 19 category headings and 483 records. Category rows affect numbering. The parser supports four through seven fields, including two six-field variants, plus colon-separated selections. Of 483 records, 18 contain MD5 values and 465 have no digest. MD5 is useful for comparing metadata only. The profile has 773 entries. Fifteen generated folder names have no exact match. Some can be intentional aliases or special packages. Do not disable, drop or rename them automatically.

The [live API](https://stalker-gamma.com/api/client/v1/mods/list) was inaccessible during this audit. Capture an authorized response and validate a separate parser and equivalence rules before using it. Verify the remaining archive identities and instructions against the same revision. Never combine a changing branch archive with an unrelated digest. Preserve ModDB browser challenges and manual file selection.

Observed candidate commits, not a validated release set

| Repository | Observed main | Mapping to validate |
| --- | --- | --- |
| Grokitach/gamma_setup | cb58077bb9aca5c485702a63821b3381abc8722e | modpack_addons into mods |
| Grokitach/gamma_large_files_v2 | d83de0111c6060edfe7ae27e2102288ed0555aa2 | root into mods |
| Grokitach/teivaz_anomaly_gunslinger | d31ed61d91629329dec67c81706959ec8b2fd642 | selected gamedata subtree into its profile mod |

Confirm the actual repository roots, overlay order, LFS behavior and executable provenance. The real Stalker_GAMMA archive will need explicit handling for its revision-prefixed top folder. The fixture starts directly at G.A.M.M.A. [MO2 v2.5.2](https://github.com/ModOrganizer2/modorganizer/releases/tag/v2.5.2) is a candidate. Validate release digest, required plugins, Qt path encoding, executable selection and first-start behavior before enabling installation.

## Recovery and next tests

For a hash mismatch keep the original file and compare its revision, filename and byte encoding. For a damaged cache, use a fresh folder. No automatic deletion of user archives occurs. If another instance holds a lock, close it and retry. A crash may leave staging or partial files. Keep these for diagnosis. Resume and orphan cleanup are pending.

Before enabling Play, run an authorized clean Windows installation with controlled downloads. Test a short path and a non-ASCII path with spaces, insufficient space, linked folders, loss of network, interruption, and a populated destination. Confirm MO2 opens portable with the right game and G.A.M.M.A profile, no selection dialog, correct load order and working DX11 launch. Confirm first-run settings, reach the main menu, and test saves, MCM and custom settings on a separate copy before any update workflow. Until then no live installation or update is supported.

## Third-party inventory

The project uses its existing UI and icon. No project-wide license was identified in the reviewed root files. LICENSE.txt and NOTICE.txt cover Microsoft dependencies from the prior WebView2 interface. Those files remain in the repository but are not linked into the new wizard. The bundled [7zr](https://7-zip.org/download.html) 26.04 reduced extractor by Igor Pavlov is documented as public domain in the baseline. CI checks its SHA-256 before use. The GPL-3.0 [reference project](https://github.com/FaithBeam/stalker-gamma-cli) informed format research only. No source was vendored from it and it is never executed. Consult the [upstream installation guide](https://github.com/Grokitach/Stalker_GAMMA/wiki/Installing-GAMMA) for game prerequisites and authorized downloads.
