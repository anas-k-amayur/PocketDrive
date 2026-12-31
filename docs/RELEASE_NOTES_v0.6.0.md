# PocketDrive V0.6.0 — Android gallery and swipe navigation

This Android update gives photos more room on screen and adds swipe navigation to the gallery and local media viewer. It works with the V0.5.0 Windows app. The Windows server, wire protocol and database schemas are unchanged.

## What's new

- **Gallery** — Light and dark themes now use indigo accents, rounded thumbnails and icon badges for backup status. Photos and Albums remember your scroll position when you switch tabs.
- **Navigation** — Swipe left or right to change tabs, or tap an icon in the bottom bar. Swiping on the map still pans it. Use the bottom bar to switch tabs from Map. Swiping through filters, adjusting switches or selecting photos keeps you on the current tab.
- **Local viewer** — Swipe sideways to browse photos and videos, or down to close. Drag a zoomed photo to pan and double-tap to fit it again. The arrow and close buttons remain available.
- **Backup and Settings** — Tap the connection indicator or open **Backup** for QR scanning, reconnection and phone recovery. The dashboard groups storage, transfer controls and backup management. Settings groups gallery and privacy controls separately from automatic backup.

## Media and backup safety

Deleting a copy still requires an explicit action. The viewer distinguishes the phone original from an eligible Windows backup, and Android deletion consent remains in place. A disconnected backup drive and a missing file on an available drive keep separate status indicators.

## Build and verification

- The Android debug APK and instrumentation test APK built successfully. The debug APK signature verified. Android package metadata remains at version name `0.2.0` and version code `2`. The Git release tag is `V0.6.0`.
- All 50 Android JVM unit tests passed. The swipe fixture passed under Robolectric on Android 10 and 14 (API 29 and 34). Android lint reported 0 errors and 54 warnings.
- Physical phone and radio tests remain pending, including video playback gestures, map panning, hotspot pairing and interrupted transfer recovery. Phase 0 remains open.

The evaluation build `PocketDrive-debug.apk` is 19,532,532 bytes. Its SHA-256 digest is `217406f6bffaac59eb42a4801c3bf0feec07fb14de57cf2df19b8f37fea0aea7`.

[Changes since V0.5.0](https://github.com/anas-k-amayur/PocketDrive/compare/V0.5.0...V0.6.0) · [Physical test procedure](https://github.com/anas-k-amayur/PocketDrive/blob/V0.6.0/docs/TESTING.md)
