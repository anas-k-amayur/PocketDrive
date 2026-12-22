# Phase 0 discovery

The Windows UI selects native Wi-Fi Direct or its legacy access point. Android tests peer discovery and group formation with `WifiP2pManager`, or requests the legacy WPA2 network through `WifiNetworkSpecifier`. Use the group-owner address or the discovered gateway when available and verify it against the concrete Windows endpoint shown in the desktop. Manual IPv4 remains available.

On an existing local link, Windows advertises `_pocketdrive._tcp.local` via native DNS-SD on the selected interface. The SRV record carries the port. TXT fields `version=1` and `id=<server GUID>` identify the discovery format and the Windows test instance. Android uses NSD for this service type.

Experimental BLE advertising uses manufacturer data company identifier `0xfffe` for the PoC. Its payload is ASCII `PocketDrive`, the byte `0x01` and the first eight lowercase hexadecimal digits of the server GUID in ASCII. Treat this as an untrusted availability hint. Pairing and transfer use HTTPS over Wi-Fi. See the [connectivity report](../docs/CONNECTIVITY.md) for the validation status and operating-system constraints.
