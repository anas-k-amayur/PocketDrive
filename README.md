# PocketDrive

PocketDrive is an Android photo and video gallery with private backup to a Windows computer. Photos and Albums work offline. Connect the phone and PC to the same Wi-Fi or operating system hotspot, then scan the desktop QR code from Android. The apps communicate over the local network.

1. Start PocketDrive on Windows and choose an existing folder on the disk you want to use for backups.
2. Open PocketDrive on Android and grant access to the media you want to see. Scan the desktop QR code.
3. Select media in Photos or open Backup to start a backup. Automatic backup is off by default and can be enabled in Settings.

Windows stores original files under the selected folder in `PocketDrive/Backups`. The destination can organize future backups by device and album, with optional year and month folders. Android displays offline backup indicators using its local index, supports folder inclusion/exclusion across **Backup Now**, **Backup Folder**, and automatic backup, and offers **Select All** / **Deselect All** multi-selection inside each folder view. Use **Offline Backup Library** to browse cached thumbnails, see disconnected vs. missing warnings, restore saved media with **Download to Mobile**, or explicitly delete Windows backup copies without deleting Android originals. Free Up Space requests Android confirmation only after verifying the server copies.

Build the apps with `powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\Build-Phase0.ps1`. See [build prerequisites](docs/BUILD.md), the [roadmap](docs/DEVELOPMENT_ROADMAP.md) and the [test procedure](docs/TESTING.md).

The Windows and Android physical acceptance matrix is pending.

## PocketDrive Places

Open **Map** and choose whether to index coordinates embedded in your media. On Android allow photo location metadata when prompted. On Windows select the profile first. Use **Settings → Offline Maps** for a regional raster package and **Privacy → Photo Locations** for separate sharing and indexing choices. Use **Map → Base map** to switch between Automatic, Natural Earth and individual installed maps. Zoom in to see the bundled regional roads, rivers, lakes, boundaries and towns. For streets and buildings, use [Windows Offline Maps](docs/OFFLINE_MAPS.md) to turn a small local OpenStreetMap XML extract into a private map, or import a licensed raster MBTiles package on either platform. No online tile provider, external geocoding or API key is configured.

Read the [user guide](docs/PLACES_GUIDE.md), [offline map formats](docs/OFFLINE_MAPS.md), [location privacy](docs/LOCATION_PRIVACY.md), [implementation log](docs/PLACES_IMPLEMENTATION.md), [preview report and limitations](docs/PLACES_REPORT.md) and [pending acceptance tests](docs/PLACES_TEST_MATRIX.md) before relying on Places during travel.
