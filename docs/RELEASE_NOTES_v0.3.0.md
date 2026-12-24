# PocketDrive v0.3.0

Adds a desktop **Gallery View**, independent **User Profiles & Device Folders**, **SQLite metadata & persistent thumbnail caching**, **hybrid removable-drive tracking**, **resumable SHA-256-verified cross-location backup copies**, and **Android multi-location tracking with an offline Backup Library**.

> **Validation note:** Automated Windows and Android test suites and builds passed. Physical Windows + Android verification (router-free hotspot pairing/transfer, real removable USB disk removal and drive-letter reassignment, and on-device UI/upgrade checks) remains pending per [TESTING.md](TESTING.md) and [DEVELOPMENT_ROADMAP.md](DEVELOPMENT_ROADMAP.md).

## What's New

### Windows Desktop (EXE)
- **Gallery View & Media Viewer:** Browse backed-up media across all profiles, device folders, albums, and storage locations in a paged 60-item thumbnail grid with filters for status (`Available`, `Offline`, `Missing`), type (`Photos`, `Videos`), and search. Open items in the Media Viewer to inspect all backup locations, view cached previews when drives are offline, verify SHA-256 on disk, reveal files in Explorer, or open externally.
- **User Profiles & Device Folders:** Manage named user profiles and separate device folders independently. Create, rename, move folders across profiles, override preferred locations or year/month grouping, and archive folders without moving or deleting files on disk.
- **Devices & Pairing:** Link newly paired phones to a new folder in a chosen profile or directly to an existing folder (prevents orphaning backups on re-pairing). Rename devices, reassign folders, persist last-seen timestamps, and revoke individual devices without affecting others.
- **Storage Locations & Removable-Drive Tracking:** Identifies disks using Windows volume GUIDs plus an on-disk verification marker (`PocketDrive\Metadata\destination.json`) rather than drive letters alone. Enriches records with volume label, serial, filesystem, and last mount path. Distinguishes `available`, `disconnected`, `folder_missing`, `marker_mismatch`, `io_error`, and `unconfigured` states. Replaces 2-second disk polling with a debounced Win32 `WM_DEVICECHANGE` listener.
- **Cross-Location Copy Jobs:** Preview pre-flight copy plans (already present, duplicate-content links, space checks with 256 MiB reserve), queue resumable copies from one location to another (1 MiB streaming buffer, 4 MiB checkpoints, full SHA-256 verification before atomic finalization), pause/resume/cancel jobs, and automatically resume `waiting_for_source` jobs on reconnect. Source backups are never modified or deleted automatically.
- **SQLite Engine & Non-Destructive Migration:** Moves metadata to `%LocalAppData%\PocketDrive\pocketdrive.db` (`Microsoft.Data.Sqlite` `10.0.0` + `SQLitePCLRaw.bundle_e_sqlite3` `3.0.5`, clearing `GHSA-2m69-gcr7-jv3q` / `NU1903`). Copies legacy `Phase0` state non-destructively (leaving `Phase0` intact as a rollback backup) and snapshots JSON files before import. Fresh desktop launches start unconfigured rather than creating an internal full media copy.
- **Persistent Thumbnail Cache:** Stores 256 px thumbnails under `%LocalAppData%\PocketDrive\thumbnails\` (bounded 512 MiB LRU) so previews remain viewable when all external drives are disconnected.

### Android (APK)
- **Multi-Location SQLite Index (`v1 -> v2`):** Non-destructive transactional upgrade adds `servers`, `storage_locations`, `authorized_folders`, and `remote_replicas` tables while preserving existing `backup`, `manifest`, and `manifest_cursor` records.
- **Offline Backup Library & Thumbnail Cache:** Browse cached backups across all known storage locations even when the PC or external drive is offline, backed by a bounded 100 MiB disk cache in internal app storage (`filesDir/thumbnails/`).
- **Clear Offline vs. Missing States:** Adds `backed_up_offline` (`◈`, amber — never triggers automatic re-upload to a disconnected disk) and `missing_on_destination` (`⚠`, red — file absent on a mounted, verified disk). Fixes offline capacity display so unavailable drives show last-seen or unavailable capacity instead of `0 B available of 0 B`.
- **Copy to New Active Location:** Offers a manual action to copy offline-backed items to a newly active available location. **Free Up Space** continues to require live-verified copies on an available destination (`POST /api/v1/backup/verify`) and Android deletion consent.

### Wire Contract (`protocol/openapi.yaml`)
- Added paginated `GET /api/v1/storage/locations`, `GET /api/v1/folders`, `GET /api/v1/media/{id}/locations`, and folder-scoped `GET /api/v1/storage/copy-jobs`.
- Added additive fields to `GET /api/v1/storage` (`health`, `volumeLabel`, `lastMountPath`, `filesystem`), `GET /api/v1/backup/status` (`health`, `offline`), `GET /api/v1/backup/history`, `TransferStatus.destinationId`, and optional `folderId`/`locationId`/`includeOffline` on `GET /api/v1/media`.
- Returns `409 Conflict` when an upload targets a location that is no longer active (distinguishing destination switch from `503` offline disk).

## Migration & Compatibility
- **Windows:** Existing `%LocalAppData%\PocketDrive\Phase0` metadata is copied non-destructively into `%LocalAppData%\PocketDrive\pocketdrive.db` on first launch; legacy folders on disk stay in place (`Device_…`) with zero file moves, and `destination.json` is written lazily on first mount.
- **Android:** Upgrading from `v0.2.0` migrates `media-backup.db` from schema v1 to v2 transactionally and seeds previously stored destinations so they remain visible offline.
- **Older servers:** Android gracefully handles `404` responses from new multi-location endpoints when paired with an older Windows host.

## Automated Verification & Artifacts
- **Windows regression suite (`PocketDrive.Tests`):** PASS (0 warnings, 0 errors) — Phase 0, `MediaRegression`, `MultiLocationRegression`, and `CopyJobRegression` (incl. `Phase0` → SQLite migration, schema `v1 -> v2`, offline gallery/thumbnails, marker mismatch, re-pair dedup, cross-location copy/resume/corrupt-source rejection, download fallback, and per-device revoke).
- **Android JVM unit tests (`:app:testDebugUnitTest`):** PASS — 15/15 (`LocationModelsTest`: 6, `PairingQrTest`: 3, `PocketDriveApiTest`: 6).
- **Windows `win-x64` single-file publish:** PASS (0 warnings, 0 errors; verified SQLite native extraction and HTTPS startup against a temporary `--data` directory).

### Package Checksums (`artifacts/gallery/`)
| Artifact | SHA-256 |
| --- | --- |
| `PocketDrive-debug.apk` | `0f30f1c1b4f0eecb8aeeed96dced4b94a4a92e0c2ac9ef3df07c95cd90914740` |
| `PocketDrive.Desktop-win-x64/PocketDrive.Desktop.exe` | `04cc6fe73d5e4b0c3420b9bd27de08bebd2b57f50a55151f953f00c686ac8bc3` |
| `PocketDrive.Desktop-win-x64.zip` | `6355075731ebdcd64be691bd35b9683df6ea13220967ebc87c40e6f74d3d5f49` |

*(Note: `win-arm64` was not rebuilt for this release; the local `artifacts/gallery` ARM64 files are from an earlier commit. The optional `--large` 4 GiB+ loopback run was not re-run in this pass.)*

## Remaining Manual Validation
- Physical Windows + Android pairing, transfer, disconnect/reconnect, and interrupted chunk recovery over Wi-Fi and a router-free OS hotspot.
- Physical removable USB disk unplug/reconnect with drive-letter change (`WM_DEVICECHANGE` updates, no duplicate re-upload, mid-copy resume across real `X:` → `Y:` drives).
- Interactive EXE Gallery/Viewer/Folders/Storage UI check and on-device Android upgrade, offline library, and Free Up Space consent check.
