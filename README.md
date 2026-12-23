# PocketDrive

PocketDrive is an Android photo and video gallery with private backup to a Windows computer. Photos and Albums work offline. Connect the phone and PC to the same Wi-Fi or operating system hotspot, then scan the desktop QR code from Android. The apps communicate over the local network.

1. Start PocketDrive on Windows and choose an existing folder on the disk you want to use for backups.
2. Open PocketDrive on Android and grant access to the media you want to see. Scan the desktop QR code.
3. Select media in Photos or open Backup to start a backup. Automatic backup is off by default and can be enabled in Settings.

Windows stores original files under the selected folder in `PocketDrive/Backups`. The destination can organize future backups by device and album, with optional year and month folders. Android displays offline backup indicators using its local index. Use Backup Library to view or restore saved media. Free Up Space requests Android confirmation only after verifying the server copies.

Build the apps with `powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\Build-Phase0.ps1`. See [build prerequisites](docs/BUILD.md), the [roadmap](docs/DEVELOPMENT_ROADMAP.md) and the [test procedure](docs/TESTING.md).

The Windows and Android physical acceptance matrix is pending.
