# Phase 0 security

- Confirm the Windows screen's full SHA-256 leaf certificate fingerprint on Android. The client validates the pinned certificate and its validity period before sending any pairing code or bearer token. Discovery addresses only help find an endpoint.
- Windows generates a 96-bit pairing code with system cryptographic randomness. It accepts the latest code once within five minutes and limits attempts. Device credentials use 256-bit random bearer tokens. Windows keeps SHA-256 token digests and protects the certificate private key with current-user DPAPI. Android encrypts remembered credentials with an Android Keystore key.
- Kestrel uses one selected private, link-local or loopback IPv4 address. The desktop starts on loopback by default. Follow the [physical test procedure](TESTING.md) for an interface-scoped Windows Firewall rule if needed.
- Transfers are scoped to their authenticated owner and use generated names in a dedicated fixed-volume test directory. The server rejects reparse paths in that directory, checks storage reserve, limits test jobs and verifies uploads before completion.
- Android disables app backup and excludes its private files and preferences from cloud backup and device-to-device extraction rules. [Android Auto Backup rules](https://developer.android.com/identity/data/autobackup)

Use a state directory controlled by the Windows account running PocketDrive. A local process with access to the directory can read verified test files and alter transfer metadata. Keep the development build and its test state on devices you control. Review the [known limitations](KNOWN_LIMITATIONS.md) before using a physical test setup.
