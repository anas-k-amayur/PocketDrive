# Development roadmap

## Phase 0 · Connectivity validation

**Software proof of concept built. Physical validation pending.** The initial workspace held only IDE settings. The development host has Windows 11 x64 and no detected physical WLAN or Bluetooth adapter. Android Debug Bridge listed zero handsets.

1. Research and host inventory are recorded in [connectivity](CONNECTIVITY.md) and [compatibility](COMPATIBILITY.md).
2. The native diagnostic apps implement WinRT group-owner Wi-Fi Direct, the legacy AP, Android peer and local-only network requests, BLE beacon discovery, LAN discovery and manual address entry. The hardware procedure covers Windows Mobile Hotspot separately.
3. The transport test uses a pinned certificate, one-time pairing code and device credential for HTTPS echo and test upload and download. Windows persists committed upload offsets across restarts.
4. The Windows and Android builds and automated tests are recorded in [testing](TESTING.md). Run the physical matrix on a suitable Windows device and Android phone before closing the phase. Record results by hardware, driver and OS version.

The gate is a reproducible router-free run covering discovery, pairing, echo, upload, download, SHA-256 equality, disconnect, reconnect, interrupted transfer recovery and a recorded cellular-retention outcome. LAN results are controls for isolating transfer failures.

## Later phases

| Phase | Status | Scope |
| --- | --- | --- |
| 1 · Core storage | Pending Phase 0 | Configured shares, volume identity, production pairing and permissions, browsing, upload and download |
| 2 · Backup | Pending | Android source selection, incremental indexing, deduplication, retention, restore and crash recovery |
| 3 · Automatic connectivity | Pending | Trusted-device reconnection, BLE-assisted negotiation, background backup and Windows tray/startup |
| 4 · Advanced features | Pending | Preview and streaming, thumbnails, free-up-space, versioning, quotas and recycle bin |
| 5 · Production readiness | Pending | Security review, hardware compatibility, benchmark regression suite, signed distribution and documentation |
