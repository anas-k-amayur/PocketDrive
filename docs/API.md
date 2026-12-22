# Phase 0 API

The [OpenAPI document](../protocol/openapi.yaml) describes the implemented Kestrel surface. The default port is TCP 47821. Requests use a specific IPv4 interface, HTTPS and the leaf certificate fingerprint shown on Windows. Public endpoints return server identity and health. Echo and transfer endpoints require `Authorization: Bearer <token>`.

Errors use HTTP problem details with a status and a short title. The transfer protocol uses a byte count from the authoritative server manifest. See [pairing](../protocol/pairing.md) and [transfers](../protocol/transfer.md) for sequencing. Production file, storage and backup routes are pending in the [roadmap](DEVELOPMENT_ROADMAP.md).
