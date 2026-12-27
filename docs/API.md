# Local API

See the [OpenAPI contract](../protocol/openapi.yaml) and [QR pairing format](../protocol/pairing.md). HTTP requests use pinned HTTPS. Device bearer authentication protects storage, manifest, media and transfer routes.

| Route | Purpose |
| --- | --- |
| `GET /api/v1/storage` | Current stable destination ID, availability, health (`available`, `disconnected`, `folder_missing`, `marker_mismatch`, `io_error`, `unconfigured`), volume metadata and capacity |
| `GET /api/v1/storage/locations` | Paginated list of all registered storage locations, including disconnected disks |
| `GET /api/v1/storage/copy-jobs` | Cross-location copy job summary and recent jobs scoped to the device's authorized folder |
| `GET /api/v1/folders` | Paginated list of profile/device folders authorized for the paired device |
| `GET /api/v1/backup/manifest` | Paginated revision changes (optional `locationId`), including `missing` records and `deleted` tombstones |
| `GET /api/v1/backup/status` and `/backup/history` | Counts (including offline replicas) and recent folder backup entries |
| `POST /api/v1/backup/verify` | Rehash an existing backup before freeing local space |
| `POST /api/v1/backup/delete` | Delete explicit `(replicaId, locationId)` backup copies in the authorized folder without affecting other replicas or Android originals |
| `POST /api/v1/transfers` | Create or resume a media upload by operation ID (`409` if the active destination changed, `503` if unavailable) |
| `GET /api/v1/media` | Paginated library (optional `folderId`, `locationId`, `includeOffline`, `includeMissing`) |
| `GET /api/v1/media/{id}/locations` | All storage locations holding replicas for the specified media item |
| `GET /api/v1/media/{id}/thumbnail`, `/download`, `/stream` | Cached or OS-generated thumbnail (works offline when cached) or original pinned/range-enabled content |

Manifest cursors belong to a server and destination. Persist a page and its cursor together. If availability is false, keep the previous entries and cursor. For the first request of each sync, enable filesystem reconciliation. Pages within that sync may skip the rescan using `reconcile=false`.
