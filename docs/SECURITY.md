# Security

The desktop QR code is the trust bootstrap. Scan it directly from the PC you intend to pair. It contains a short-lived, one-use random token and the SHA-256 fingerprint of that server's TLS certificate. The Android client verifies the exact certificate and server ID before transmitting a token and checks the same identity during trusted reconnection.

Windows stores its certificate in private app state and protects the private material with Windows DPAPI. It stores only a hash of each paired device bearer token. Android encrypts saved bearer tokens using a key in Android Keystore. Revoke credentials in Windows when a paired phone is no longer trusted. The API restricts media, manifests and transfers to their authenticated owners.

Files are staged on the destination and checked with SHA-256 before finalization. Free Up Space requires a live backup integrity check and Android deletion consent. Explicit backup deletion (`POST /api/v1/backup/delete`) is scoped strictly to the authenticated device's authorized folder, requires connected marker-verified storage, preserves shared deduplicated files, and never deletes original Android media. The server never deletes a Windows backup in response to a mobile deletion.

## Places permissions

[Photo Locations](LOCATION_PRIVACY.md) describes Android media grants, metadata consent, offline retention and optional local synchronization. All media-location routes belong to the authenticated group. Only distribute maps explicitly licensed for redistribution. Do not include private overlays or sensitive information in package metadata.
