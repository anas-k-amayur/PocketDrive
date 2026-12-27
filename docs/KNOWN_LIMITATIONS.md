# Known limitations

- QR addresses are private IPv4. When all stored addresses change, scan a fresh QR code. mDNS rediscovery is not implemented.
- Gallery visibility follows Android media permissions, including selected-photo access. Original media backup requires the media location permission so that Android can supply unredacted bytes. [Android MediaStore reference](https://developer.android.com/reference/android/provider/MediaStore#EXTRA_ACCEPT_ORIGINAL_MEDIA_FORMAT)
- Windows thumbnail generation depends on installed codecs. An original can remain available for download even when a preview is unavailable.
- The destination filesystem and available disk space determine the maximum media size. Legacy diagnostic transfers are capped at 16 GiB.
- Android schedules background backup opportunistically. Batch Free Up Space is available on Android 11 and newer, with a maximum of 500 candidates per verification pass.
- Batch backup deletion accepts up to 200 explicit `(replicaId, locationId)` targets per request and requires each target drive to be connected and marker-verified.
- Physical network, removable-drive, Android gallery performance and device-specific background behavior remain unverified.
