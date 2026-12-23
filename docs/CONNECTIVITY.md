# Local network connection

Join an existing private Wi-Fi network or enable an Android or Windows hotspot through system settings. Use a network that allows its clients to reach one another. Windows Mobile Hotspot availability depends on the PC and Windows configuration.

PocketDrive on Windows starts its local HTTPS listener and displays active private IPv4 addresses. The desktop QR code includes the Windows server identity, certificate fingerprint, candidate addresses and an expiring one-use pairing token. The Android scanner tries the supplied addresses and verifies the certificate and server ID before using the token. Normal pairing does not require entering an IP address.

Android remembers the addresses and attempts to reconnect in the background. If every saved endpoint changes, scan a fresh QR code. When the certificate and server ID still match, Android reuses the existing credential and retains its destination history.

When a route fails, confirm the devices are on the same network segment or have a permitted private route and that Windows Firewall allows the listener. WLAN client isolation can prevent peer traffic. See the [physical test procedure](TESTING.md).
