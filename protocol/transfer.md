# Phase 0 transfer protocol

1. Compute the selected file's SHA-256 digest and exact size. Create a transfer with `POST /api/v1/transfers` and JSON `size` and `sha256`. Retain the returned ID.
2. Send sequential `PUT /api/v1/transfers/{id}/chunks/{index}` calls with binary bodies and an exact `Content-Length`. Indices are zero-based. Each chunk is 4 MiB except the final chunk.
3. Reconnect and read `GET /api/v1/transfers/{id}` after an interruption or an ambiguous response. Resume from the returned `receivedBytes`. A partially received chunk remains uncommitted. A zero-byte file goes straight to completion.
4. Call `POST /api/v1/transfers/{id}/complete`. The server streams SHA-256 over the temporary upload and finalizes it in its state directory if the size and hash match. The endpoint is idempotent after completion. A digest mismatch returns 422 and leaves the file unavailable for download.
5. Get `GET /api/v1/transfers/{id}/download` for a completed transfer. A supported byte range returns 206, and an unsatisfiable range returns 416. The client compares the final download digest against the transfer digest before allowing export.
6. To abandon an incomplete job, send `POST /api/v1/transfers/{id}/cancel`. Windows removes its staged bytes. A completed test file can be inspected by the Windows user in the private state directory.

The server derives its paths exclusively from generated transfer IDs. Every transfer belongs to the device token that created it. PoC files have a 16 GiB limit.
