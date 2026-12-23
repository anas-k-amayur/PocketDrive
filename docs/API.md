# Local API

See the [OpenAPI contract](../protocol/openapi.yaml) and [QR pairing format](../protocol/pairing.md). HTTP requests use pinned HTTPS. Device bearer authentication protects storage, manifest, media and transfer routes.

| Route | Purpose |
| --- | --- |
| `GET /api/v1/storage` | Current stable destination ID, availability and capacity |
| `GET /api/v1/backup/manifest` | Paginated revision changes, including missing records |
| `GET /api/v1/backup/status` and `/backup/history` | Counts and recent device backup entries |
| `POST /api/v1/backup/verify` | Rehash an existing backup before freeing local space |
| `POST /api/v1/transfers` | Create or resume a media upload by operation ID |
| `GET /api/v1/media` | Paginated verified library |
| `GET /api/v1/media/{id}/thumbnail`, `/download`, `/stream` | OS-generated thumbnail or original pinned/range-enabled content |

Manifest cursors belong to a server and destination. Persist a page and its cursor together. If availability is false, keep the previous entries and cursor. For the first request of each sync, enable filesystem reconciliation. Pages within that sync may skip the rescan using `reconcile=false`.
