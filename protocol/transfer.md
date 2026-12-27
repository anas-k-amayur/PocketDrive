# Verified transfers

A trusted device creates an upload with size and SHA-256. Media backups include media metadata, a destination ID and a persistent operation ID. Repeating the same operation recovers the original transfer and committed offset. Diagnostic clients may omit media metadata and use the loopback transfer paths.

Send chunks in sequence using the status-provided chunk size, currently 4 MiB. The server accepts exactly the next chunk and commits its offset after flushing the bytes. A retry inspects or recreates by operation ID and continues from the returned offset. The server checks space before accepting chunks and returns temporary unavailability while the requested destination is offline.

Complete the transfer after all chunks commit. Windows hashes the full staged media and finalizes it on the same volume only after the digest matches. Android updates its status only after a completed response or a verified manifest match. Immutable prior versions remain available in the media index. Original download and streaming support byte ranges. Backup destination health and file verification are available through the manifest and verification endpoints.

See [OpenAPI](openapi.yaml) for endpoint and data definitions.

Backup deletion uses explicit `(replicaId, locationId)` pairs via `POST /api/v1/backup/delete`, scoped strictly to the authenticated device's authorized folder. Disconnected or marker-mismatched drives return `unavailable` without changing records. Shared deduplicated files remain on disk until the last referencing replica is deleted. Deleted replicas emit `state: "deleted"` tombstones in `/api/v1/backup/manifest` so clients stay synchronized without deleting Android originals.
