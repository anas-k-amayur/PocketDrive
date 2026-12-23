# QR pairing and trusted reconnect

The QR is a UTF-8 JSON object with the following fields.

| Field | Format |
| --- | --- |
| `protocolVersion` | Integer, currently 1 |
| `serverId` | Persistent server UUID |
| `serverName` | Display name |
| `endpoints` | Array of private or link-local IPv4 addresses |
| `port` | HTTPS TCP port |
| `pairingToken` | 24 lowercase hexadecimal characters |
| `expiresAt` | UTC Unix seconds |
| `certificateFingerprint` | SHA-256 of the DER certificate, 64 lowercase hexadecimal characters |

The app first validates the payload, pins the leaf certificate and checks the server ID and protocol against `GET /api/v1/server/info`. It sends the short-lived token as `code` with `deviceName` to `POST /api/v1/pairing/verify`. The normal lifetime is five minutes and only one successful redemption is allowed. The response returns `deviceId` and a device bearer `token`. The QR carries no bearer credential.

Android saves the known endpoints and encrypted bearer token. Rescanning the same Windows identity can supply fresh addresses while preserving the current bearer and device identity. Revocation on Windows invalidates saved bearer credentials.
