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

## Optional Places services

All five additions require the same pinned connection and paired bearer as the media API. The existing protocol version and upload and download representations are unchanged. See the [wire schemas](../protocol/openapi.yaml).

| Method under /api/v1 | Semantics |
|---|---|
| GET /places/capabilities | Version 1, sharing consent and active profile/folder. A 404 indicates an older server. |
| GET /places/changes?after=0&limit=100 | Latest row per logical asset with revision greater than the cursor. Limit 1–200. Apply rows and next in one transaction and continue while hasMore. Never reuse a cursor between scope tuples. |
| POST /places/media/{assetId}/location | JSON up to 4,096 bytes. Send baseRevision and action. Supply finite latitude and longitude for manual or sync. Optional placeName is at most 120 characters without control characters. A stale base or prohibited GPS replacement yields 409. Preserve the local edit for review. |
| GET /maps/packages | Shared non-photo packages ordered by lowercase SHA-256. Use the last page's next value as after until null. At most 30 per page. |
| GET /maps/packages/{id}/content | Full MBTiles or single HTTP byte range. Reject wrong offsets, lengths and hashes. No filesystem paths accepted. |

The server rechecks device, active assignment, archived status, exclusions and consent before reading or updating location metadata. An asset outside the folder is unavailable. Disabled sync is 403. The original action projects native evidence or supplemental synced evidence, manual overrides it, hidden masks it, clear restores original preference, removed suppresses coordinates and deleted represents lost backup identity. The feed redacts coordinates and names on hidden, removed and deleted records. Incremental feeds coalesce intermediate edits. They are not an audit log. Maps are explicitly shared with all paired devices and have no photo association. Revoke sharing to prevent new downloads.
