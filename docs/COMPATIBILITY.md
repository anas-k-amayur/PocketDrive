# Physical compatibility

The gallery release uses QR pairing over an existing private IPv4 route. Camera permission is needed for Android scanning. Photos, videos and albums depend on the media access granted by Android. Windows hotspot support depends on the system, radio and driver.

| Topology | Physical result |
| --- | --- |
| Existing Wi-Fi or private LAN | Pending Android handset test |
| Android mobile hotspot, without upstream internet | Pending |
| Windows Mobile Hotspot, where available | Pending |
| Windows external drive removal and drive-letter change | Pending |
| Windows ARM64 desktop | Cross-publication only |

The development Windows machine can run HTTPS loopback tests. ADB listed no attached handset for this release. The earlier Wi-Fi Direct and Bluetooth proof-of-concept measurements do not apply to this gallery build.

Record device model, OS and driver versions with each trial in the [physical test procedure](TESTING.md).
