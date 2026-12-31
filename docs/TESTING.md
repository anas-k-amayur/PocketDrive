# PocketDrive validation

## Automated tests and packaging

Run on Windows from the repository root.

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\Build-Phase0.ps1
dotnet run --project .\windows\PocketDrive.Tests -c Release -- --large
```

The build script runs the Windows HTTPS loopback integration suite and the Android JVM tests, then publishes the Windows executable and Android debug APK. The Windows suite uses a temporary directory and synthetic bytes. It covers pin validation, one-use QR tokens, authentication, transfer retries, resumable chunks, completion and range downloads, destination availability, deduplication, file versions, manifest revisions, missing backups and fresh integrity verification. The optional large test verifies a round trip above 4 GiB. Android JVM tests exercise the pinned API client and QR parsing. Physical tests are recorded separately.

The gallery build passed the Windows HTTPS loopback suite, an x64 desktop launch and QR decode smoke test, and eight Android JVM tests. The extended transfer sent and received 4 GiB + 1 MiB, matched SHA-256 and returned the expected bytes from a range starting at 4 GiB. The Android debug APK signature verified. Android lint completed with zero errors and 32 warnings. Physical phone and radio-link tests remain pending.

The extended run reached all large-transfer assertions before a Windows file-sharing error interrupted a later synthetic folder-rename fixture. The default suite passed again after the fixture gained a bounded retry for the rename.

## Physical setup

Connect an Android handset by USB with USB debugging authorized. Use USB to install the APK and copy fixtures. Use Wi-Fi or a hotspot for PocketDrive traffic and leave USB tethering and ADB forwarding off. Select a disposable folder on a test drive and launch Windows with a temporary state directory. Use synthetic camera frames, screenshots and video clips. Do not use personal media.

```powershell
adb devices -l
adb install -r .\artifacts\gallery\PocketDrive-debug.apk
$PocketDriveRun = Join-Path ([IO.Path]::GetTempPath()) ('PocketDrive-gallery-' + [guid]::NewGuid().ToString('N'))
$PocketDriveExe = (Resolve-Path '.\artifacts\gallery\PocketDrive.Desktop-win-x64\PocketDrive.Desktop.exe').Path
Start-Process -FilePath $PocketDriveExe -ArgumentList "--data `"$PocketDriveRun`""
```

Run the scenarios with both devices on an existing Wi-Fi network and repeat pairing, upload, download and interruption recovery over an operating system hotspot with router and internet access disconnected. If one topology fails, distinguish hotspot provisioning, IP reachability, Windows Firewall and TLS identity. Keep OS firewall controls enabled and record any rule used.

| Scenario | What to verify on the devices |
| --- | --- |
| Disconnected gallery | Stop Windows. Open Android Photos and Albums, including after a phone restart. Confirm local viewing, filters and retained status and that local-only media remains visible. |
| Android navigation | Swipe between tabs and return to the same grid position. Pan the map, scroll the filters, adjust an album switch, pinch the grid and select items. None of these gestures should change tabs. Check portrait and landscape in both themes. |
| Local viewer gestures | Swipe between two synthetic photos and a video, including at the ends of the list. Check play and seek. Pan a zoomed photo, double-tap to fit it and swipe down to close. Confirm that no swipe opens a deletion prompt. |
| First connection | Launch Windows, scan its QR and verify storage and cached status refresh. Try an expired QR and an unreachable network. |
| First backup | Upload selected photos and videos. Compare synthetic originals against Windows files with SHA-256 and verify indicators only change after completion. |
| New offline media | Capture synthetic media while disconnected. Confirm it is pending and verified existing items retain their cached state. |
| Reconnect | Restart Windows and allow a trusted reconnect. Change one fixture and confirm the update is pending while unchanged fixtures are skipped. |
| Interrupted large upload | Disable Wi-Fi after the first chunks of a large synthetic video. Restore network and resume. Check the transfer progressed from a committed offset and that the destination has one correct final copy. |
| Unplug the configured disk | Remove the test disk safely. Verify that Android preserves statuses and disables backup. Reconnect the disk, including with a different drive letter where possible, and retry. |
| Missing backup | With the disk mounted, remove a synthetic backup using File Explorer. Reconnect and confirm only the affected item becomes pending. Back it up again. |
| IP address changes | Restart Windows on another address. Try a saved endpoint, then scan a fresh QR when needed. Verify the device history and prior backups stay associated. |
| Automatic backup | Enable selected albums and charging-only mode. Add a fixture on each album, then test with the app open, backgrounded, off charger and on charger. Record OS scheduling. |
| Server library and restore | With a verified synthetic backup, remove its mobile copy through Android. Confirm server-only labeling, thumbnail, range playback and SHA-256 on restored media. |
| Free Up Space | Try with Windows stopped, disk absent, and a corrupted or missing synthetic backup. Verify none can be deleted. For a valid copy, check the preview and deny consent once, then repeat and confirm. |
| Windows background | Minimize to the tray, confirm reconnect, re-open from the tray and verify backup activity and completion notification. Test opt-in startup and power state on the device. |

Record app build, OS version, device model, network topology, successful/failed/pending outcome and the fixture size and checksum. Keep QR data, device credentials, real device identifiers and personal files out of the report. Phase 0 remains pending until a physical Windows and Android run passes, including a router-free hotspot transfer and recovery.

## Places

See [Places acceptance](PLACES_TEST_MATRIX.md), [benchmark commands](BUILD.md) and [run results](PLACES_IMPLEMENTATION.md). The automated suite uses generated EXIF, arbitrary synthetic coordinates, a temporary SQLite database, a synthetic 256-pixel PNG and local loopback servers. No handset status is inferred from JVM test results.

## Reinstalled phone

The Windows loopback suite exercises credential replacement, two competing scans, revocation, stale folder and profile choices, restart, and offline manifest recovery. Android host fixtures exercise fresh SQLite state, verified matches across pages, authorization changes, transaction rollback, deletion of stale cache rows and upload selection. Use synthetic files and disposable app data only.

| Scenario | Procedure and expected result | Physical result |
|---|---|---|
| Fresh installation | Back up test media. Reinstall on a disposable phone, use [recovery](PHONE_RECOVERY.md) and grant original access. Verify one Windows device, the original folder and zero uploads of unchanged media. Add one file and change one. Only those two should need an ordinary upload. | Pending |
| Similar devices | Pair two same-model phones in separate profiles. Recover one, check the other remains authorized only for its own folder and the replaced token is refused. | Pending |
| Offline drive | Disconnect one destination, reinstall and recover. Offline copies stay labelled offline. Reconnect the drive and verify restore with the original hash. | Pending |
| Permissions and interruption | Pair without media access. Grant access later. Interrupt a manifest page and reconnect. Check the cursor resumes and matching files stay out of the queue. | Pending |
| Hotspot | Repeat on router-free Wi-Fi with internet disabled. Include a screen-off backup and verify QR expiration, cancellation and address changes. | Pending |
