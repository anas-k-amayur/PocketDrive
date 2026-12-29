# Architecture

| Component | Responsibility |
| --- | --- |
| Android gallery | Queries accessible MediaStore photos and videos, renders bounded thumbnails and opens local viewers without waiting for the server. |
| Android connection | Reads QR codes, verifies the Windows certificate and server identity, keeps bearer credentials encrypted by Android Keystore and retries saved addresses. |
| Android backup | Maintains SQLite v3 metadata (`servers`, `storage_locations`, `authorized_folders`, `remote_replicas`, enriched `manifest`) and cached remote thumbnails (pre-warmed on backup and during browsing), enforces unified folder inclusion/exclusion across manual, folder, and automatic backups, distinguishes offline-backed vs missing media, handles explicit replica deletion, reconciles per-location manifests, resumes scoped upload queues and schedules optional WorkManager runs. |
| Windows desktop | Provides a navigation shell with Overview/QR, offline-capable Gallery View, Media Viewer, User Profiles & Device Folders, Storage Locations (with cross-location copy jobs), Devices & Pairing, tray, `WM_DEVICECHANGE` watcher and power state. |
| Windows server | Authenticates paired devices with per-device soft-revoke, assigns devices to independent user folders, commits durable upload offsets, runs resumable SHA-256-verified cross-location copy jobs and exposes paginated multi-location APIs. |
| Windows storage | Stores metadata, history and bounded thumbnail cache in `%LocalAppData%\PocketDrive\pocketdrive.db` (non-destructively migrated from `Phase0`), identifies drives by volume GUID + `destination.json` marker and keeps full media only on explicitly selected storage locations. |

The network association is configured in the operating system. The Windows listener accepts local IPv4, including reachable private hotspot connections. Gallery queries and thumbnails run independently of the connection and backup work.

## Places

The opt-in [Places architecture](PLACES_ARCHITECTURE.md) extends both databases to version 5. Transfer finalization wakes indexing independently of thumbnail generation. Photos, gallery exclusion rules, deletion consent, and verified backup data retain their existing owners. The authenticated route group supports optional revision sync and paired map downloads. See [database notes](DATABASE.md), [privacy](LOCATION_PRIVACY.md) and the [Windows and Android guide](PLACES_GUIDE.md).
