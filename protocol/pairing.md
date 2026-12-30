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
| `pairingMode` | Optional. Windows sends `recover` for an explicit replacement. Ordinary QR codes omit the field. |
| `expiresAt` | UTC Unix seconds |
| `certificateFingerprint` | SHA-256 of the DER certificate, 64 lowercase hexadecimal characters |

The app first validates the payload, pins the leaf certificate and checks the server ID and protocol against `GET /api/v1/server/info`. It sends the short-lived token as `code` with `deviceName` to `POST /api/v1/pairing/verify`. The normal lifetime is five minutes and only one successful redemption is allowed. The response returns `deviceId` and a device bearer `token`. The QR carries no bearer credential.

Android saves the known endpoints and encrypted bearer token. Rescanning the same Windows identity can supply fresh addresses while preserving the current bearer and device identity. Revocation on Windows invalidates saved bearer credentials.

## Recovering a previous installation

The Windows operator selects an active pairing and verifies its profile and folder. Windows stores those choices in the short-lived session. The optional QR field `pairingMode` is an Android UI hint. No device selector or private profile or folder name is added to the QR. After explicit confirmation, Android performs a new pinned verification even if it already holds a usable token. Old clients without credentials can redeem the same code using the existing request. Older paired clients may just refresh their address.

Windows rechecks the active device, folder and profile inside the credential transaction. A successful recovery changes the token hash and last-seen time on the original row. It preserves the assigned device ID, name and folder. Subsequent requests with the previous credential fail. A revoked credential cannot be recovered, a stale session cannot create a replacement folder, and issuing a new QR invalidates the previous code. The Android-reported device name never authorizes access.

After pairing, load `GET /folders` before consuming location-specific backup cursors. A new installation begins at revision zero. With an explicit location ID, `GET /backup/manifest?locationId=…&allowCached=true` can return a page with `available=false` and `metadataOnly=true` for an offline drive. Keep those replicas offline, apply deletion tombstones and save the cursor with the page. Without opt-in or with an older server, an unavailable drive returns an empty page with an unchanged cursor. Reconcile against accessible originals after reconnecting.
