# PocketDrive Places preview report

## 1. Executive summary

This workspace contains an integrated Windows and Android preview spanning all three phases. The executable, portable packages and APKs are for evaluation. Use disposable profiles and generated media. The release acceptance gate remains open. There was no attached handset or emulator, no external-network isolation exercise, no physical drive swap and no authorized Android release signing configuration. Physical Phase 0 is still pending.

## 2–5. Architecture, versions, formats and licensing

The [architecture](PLACES_ARCHITECTURE.md) describes the two native renderers. WPF DrawingContext on .NET 10 and Android Canvas on the existing API 29 minimum consume the same built-in geographic data and regional raster packages. No third-party map SDK, account, online fallback, remote font, tile API key or map server is used. The project targets Android SDK 36. MetadataExtractor 2.10.0 and XmpCore 6.1.10.1 support Windows extraction. Android uses AndroidX ExifInterface 1.4.2 and MediaMetadataRetriever. The existing WorkManager 2.10.0, SQLite, HTTPS, pairing and verification code remain in use.

Both platforms bundle 177 Natural Earth 5.1.2 country features and 7,342 populated places. The [public-domain data notices](MAP_DATA_LICENSES.md) include the source links and reproduction command. Both converted datasets reproduced byte for byte from the upstream GeoJSON. The approximate town label is limited to 15 km. Separately imported versioned UTF-8 boundary polygons support state through locality, with holes and Unicode names. State, district and city filters use containment. Imported flat PNG/JPEG MBTiles use TMS at zoom 0–22. There are no included street maps. [Offline Maps](OFFLINE_MAPS.md) describes the subset, limits, local XYZ builder, licensing checks, download and recovery. [Software notices](../THIRD_PARTY_LICENSES.md) describe redistribution. Package owners must confirm rights before sharing. There is no automatic license determination.

## 6–10. Phase and platform matrix

Status applies to the scope in each row. A passing fixture is evidence only for its specific paths.

| Phase and scope | Status | Evidence and limits |
|---|---|---|
| 1 · GPS parsing, coordinate validation, spatial queries and schema upgrades | COMPLETED AND VERIFIED | Synthetic GPS, missing and malformed values, zero, hemisphere signs, date line, multiple identities and manual projections. Every vendor-specific codec remains outside this evidence. |
| 1 · Windows navigation, opt-in indexing of verified assets, previews and gallery | IMPLEMENTED BUT NOT PHYSICALLY VERIFIED | WPF rendering, zoom, fit, profile clearing, worker and loopback checks passed. Real removable media and packaged interactive viewer flows need acceptance. |
| 1 · Android navigation, permission handling, local discovery, markers and sheet | IMPLEMENTED BUT NOT PHYSICALLY VERIFIED | Host tests exercise Canvas, AndroidX, native SQLite, scoped filters and data migration. Actual MediaStore decisions, rotation, background jobs and viewer navigation need a device. |
| 2 · World and regional adapters | COMPLETED AND VERIFIED | Local files, PNG, TMS addressing, missing tile handling, package validation and failed replacement tested on host. This does not establish disconnected application behavior. |
| 2 · Package manager and sharing | PARTIALLY IMPLEMENTED | Local import, PC builder, export, deletion, replacement, integrity, authorized catalog, byte ranges and Android manual resume. No hosted catalog or automatic updates. |
| 2 · Source and date filters, backup-only view, Free Up Space and restore | IMPLEMENTED BUT NOT PHYSICALLY VERIFIED | Projection and verified replica selection tested. Phone-to-PC restore, permission state and badge transitions still need device testing. |
| 2 · Optional location synchronization | PARTIALLY IMPLEMENTED | Versioned scoped changes, durable cursor, local pending edits, compare-and-set, suppression and conflict review. A complete interrupted multi-device exchange has not been demonstrated. |
| 3 · Heat, search, groups and travel timeline | IMPLEMENTED BUT NOT PHYSICALLY VERIFIED | Host aggregation, regional hierarchy, day selection and chronology checks. Approximate sequence windows are bounded and cannot describe roads. |
| 3 · Manual assignments, saved points, trips and privacy | IMPLEMENTED BUT NOT PHYSICALLY VERIFIED | Transactional edits, hide, clear, retention, trip rules, saved-radius filtering and rebuild tests. Bulk confirmation and concurrent device interactions need interactive checks. |
| 3 · Undo history, polygon selection and direct reverse map upload | NOT IMPLEMENTED | Rectangular selection, manual corrections and export/import are available. |
| Packaging, debug and unsigned outputs | COMPLETED AND VERIFIED | Build and package inspections below. |
| Signed Android release, physical acceptance, handset performance and offline acceptance | BLOCKED | See sections 22–24 and the physical test matrix. |

## 11–13. Data, wire contract and permissions

* Both stores migrate through version 4 to version 5 in the existing installers. They keep a logical identity distinct from a file digest. Windows uses a per-asset projection, per-profile preferences, revision triggers, optional R-tree and indexed fallback. Android links a verified manifest identity to its source or explicit restore relationship and caches remote and manual evidence separately. Version 5 adds indexed administrative attributes and invalidates stale derived labels. See [database notes](DATABASE.md).
* Five optional authenticated routes under /api/v1 add GET places/capabilities, GET places/changes, POST places/media/{assetId}/location, GET maps/packages and GET maps/packages/{id}/content. [OpenAPI](../protocol/openapi.yaml) and [API notes](API.md) describe cursor scope, range requests and validation. Photo metadata is assignment-scoped. Explicitly shared map files are visible to all paired devices. A 404 on capabilities leaves legacy backup services usable.
* Android reuses existing read grants, selected-media support and ACCESS_MEDIA_LOCATION. There is no live or background GPS permission. Backup representation, file hashing and Android deletion approval are unchanged. Reads and manual overrides do not rewrite media. See [location privacy](LOCATION_PRIVACY.md).


## 14. Added files

* `android/app/src/androidTest/java/com/pocketdrive/mobile/places/PlacesDeviceTest.kt`
* `android/app/src/main/assets/Apache-2.0.txt`
* `android/app/src/main/assets/towns.tsv`
* `android/app/src/main/assets/world.tsv`
* `android/app/src/main/java/com/pocketdrive/mobile/places/AtlasView.kt`
* `android/app/src/main/java/com/pocketdrive/mobile/places/Boundaries.kt`
* `android/app/src/main/java/com/pocketdrive/mobile/places/LocationIndex.kt`
* `android/app/src/main/java/com/pocketdrive/mobile/places/LocationReader.kt`
* `android/app/src/main/java/com/pocketdrive/mobile/places/MapBrowse.kt`
* `android/app/src/main/java/com/pocketdrive/mobile/places/MapControls.kt`
* `android/app/src/main/java/com/pocketdrive/mobile/places/MapPackages.kt`
* `android/app/src/main/java/com/pocketdrive/mobile/places/MapPanel.kt`
* `android/app/src/main/java/com/pocketdrive/mobile/places/MapSheet.kt`
* `android/app/src/main/java/com/pocketdrive/mobile/places/MapState.kt`
* `android/app/src/main/java/com/pocketdrive/mobile/places/PhotoQuery.kt`
* `android/app/src/main/java/com/pocketdrive/mobile/places/PlaceSchema.kt`
* `android/app/src/main/java/com/pocketdrive/mobile/places/PlaceSync.kt`
* `android/app/src/main/java/com/pocketdrive/mobile/places/PlaceWorker.kt`
* `android/app/src/main/java/com/pocketdrive/mobile/places/Places.kt`
* `android/app/src/main/java/com/pocketdrive/mobile/places/PlacesModels.kt`
* `android/app/src/main/java/com/pocketdrive/mobile/places/RasterStore.kt`
* `android/app/src/main/java/com/pocketdrive/mobile/places/Trips.kt`
* `android/app/src/main/java/com/pocketdrive/mobile/places/World.kt`
* `android/app/src/main/res/values/map.xml`
* `android/app/src/main/res/values/map_choices.xml`
* `android/app/src/main/res/values/places.xml`
* `android/app/src/test/java/com/pocketdrive/mobile/places/PlacesTest.kt`
* `android/app/src/test/resources/robolectric.properties`
* `docs/DATABASE.md`
* `docs/LOCATION_PRIVACY.md`
* `docs/MAP_DATA_LICENSES.md`
* `docs/OFFLINE_MAPS.md`
* `docs/PLACES_ARCHITECTURE.md`
* `docs/PLACES_GUIDE.md`
* `docs/PLACES_IMPLEMENTATION.md`
* `docs/PLACES_REPORT.md`
* `docs/PLACES_TEST_MATRIX.md`
* `docs/RELEASE_NOTES_PLACES.md`
* `licenses/Apache-2.0.txt`
* `licenses/XMP-BSD-3-Clause.txt`
* `scripts/Convert-World.ps1`
* `windows/PocketDrive.Desktop.Tests/PocketDrive.Desktop.Tests.csproj`
* `windows/PocketDrive.Desktop.Tests/Program.cs`
* `windows/PocketDrive.Desktop/OfflineMapsWindow.cs`
* `windows/PocketDrive.Desktop/Places/LocationPrivacy.cs`
* `windows/PocketDrive.Desktop/Places/MapFilters.cs`
* `windows/PocketDrive.Desktop/Places/MapForm.cs`
* `windows/PocketDrive.Desktop/Places/MapPhotos.cs`
* `windows/PocketDrive.Desktop/Places/MapSurface.cs`
* `windows/PocketDrive.Desktop/Places/MapTiles.cs`
* `windows/PocketDrive.Desktop/Places/MapTrips.cs`
* `windows/PocketDrive.Desktop/Places/PhotoPanel.cs`
* `windows/PocketDrive.Desktop/Places/PlacesView.xaml`
* `windows/PocketDrive.Desktop/Places/PlacesView.xaml.cs`
* `windows/PocketDrive.Desktop/Places/Viewport.cs`
* `windows/PocketDrive.Server/OfflineMaps.cs`
* `windows/PocketDrive.Server/Places/Boundaries.cs`
* `windows/PocketDrive.Server/Places/LocationEdits.cs`
* `windows/PocketDrive.Server/Places/LocationIndexer.cs`
* `windows/PocketDrive.Server/Places/LocationReader.cs`
* `windows/PocketDrive.Server/Places/LocationSync.cs`
* `windows/PocketDrive.Server/Places/Models.cs`
* `windows/PocketDrive.Server/Places/PlacesSchema.cs`
* `windows/PocketDrive.Server/Places/PlacesService.cs`
* `windows/PocketDrive.Server/Places/SpatialQueries.cs`
* `windows/PocketDrive.Server/Places/TripDetection.cs`
* `windows/PocketDrive.Server/RegionBuilder.cs`
* `windows/PocketDrive.Server/World.cs`
* `windows/PocketDrive.Tests/MapRegression.cs`
* `windows/PocketDrive.Tests/PlacesRegression.cs`

## 15. Modified files

* `README.md`
* `THIRD_PARTY_LICENSES.md`
* `android/app/build.gradle.kts`
* `android/app/src/main/java/com/pocketdrive/mobile/BackupPanel.kt`
* `android/app/src/main/java/com/pocketdrive/mobile/MainActivity.kt`
* `android/app/src/main/java/com/pocketdrive/mobile/backup/BackupStore.kt`
* `android/app/src/main/java/com/pocketdrive/mobile/backup/RemoteLibrary.kt`
* `android/app/src/main/java/com/pocketdrive/mobile/gallery/MediaCatalog.kt`
* `android/app/src/main/java/com/pocketdrive/mobile/transport/PocketDriveApi.kt`
* `android/app/src/test/java/com/pocketdrive/mobile/transport/PocketDriveApiTest.kt`
* `docs/API.md`
* `docs/ARCHITECTURE.md`
* `docs/BUILD.md`
* `docs/DEVELOPMENT_ROADMAP.md`
* `docs/SECURITY.md`
* `docs/TESTING.md`
* `protocol/openapi.yaml`
* `scripts/Build-Phase0.ps1`
* `windows/PocketDrive.Desktop/App.xaml.cs`
* `windows/PocketDrive.Desktop/MainWindow.xaml`
* `windows/PocketDrive.Desktop/MainWindow.xaml.cs`
* `windows/PocketDrive.Desktop/PocketDrive.Desktop.csproj`
* `windows/PocketDrive.Desktop/Views/GalleryView.xaml.cs`
* `windows/PocketDrive.Server/LocalDatabase.cs`
* `windows/PocketDrive.Server/MediaBackups.cs`
* `windows/PocketDrive.Server/PhaseZeroServer.cs`
* `windows/PocketDrive.Server/PocketDrive.Server.csproj`
* `windows/PocketDrive.Server/StorageDestination.cs`
* `windows/PocketDrive.Tests/Program.cs`

## 16. Automated checks

| Check | Result on this host |
|---|---|
| Existing Windows Release loopback and Places suite | Passed using temporary stores and generated images. Includes migrations, HTTPS pairing, authorization, uploads, backup verification, multiple storage locations, deletion, manifest and copy recovery, GPS, manual edits, tombstones, trip logic, profile scope, regional labels and package Range. |
| Extra large loopback run | Passed with 4 GiB + 1 MiB uploaded and downloaded, matching digest and a 64-bit Range offset. This run preceded the administrative cache migration. The regular suite ran again after it. |
| WPF tests | Passed. Includes dispatcher, profile changes, clearing selections, bitmap output, wrapping, zoom and bounds. |
| Regular Android JVM tests | 48 passed. Includes synthetic SQLite queries, permissions projected into query inputs, selected versus full access, identity, replicas, date line, conflicts, trip logic, DMS and HTTP requests. |
| Optional Android host framework run | 12 passed. Six fixtures on each of API 29 and 34 under Robolectric. Includes AndroidX JPEG write/read on generated bytes, SQLite configuration, migration, rollback, activity state, native cluster projection, Canvas, map installation, interrupted stream resume, tampered checksum and duplicate rejection. These are separate runs of Android test sources. |
| Android lint | 0 errors, 60 warnings. Remaining recommendations include storage space accounting, plural resources, and existing application warnings. |
| Android instrumentation | Test APK assembled. ADB reported no connected device or emulator. No device run. |
| Contract and packaging | OpenAPI 3.1 YAML parses with 29 paths. Five authenticated additions. Git whitespace check passed. See artifact checks below. |

## 17. Synthetic performance

The Windows reference host used an Intel Core i5-12400 with 12 logical processors. Each run used 100,000 generated rows. The runs below include the new administrative fields. Other build jobs were active during these measurements. They are observations from single runs.

| Workload | Time |
|---|---|
| WPF warm profile selection until the map reports matching counts | 1,930 ms |
| Windows Release, SQLite global clustering including replica availability | 2,057 ms |
| Windows, 20 bounded viewport queries | 9.9 ms median, 12.5 ms p95 |
| JVM, in-memory SQLite JDBC local-only count and global clusters | 477.316 ms |
| JVM, 20 bounded viewport queries | 2.9242 ms median, 4.5343 ms p95 |

The measured viewport queries are within the 200 ms target. The whole-world SQL workload exceeded two seconds. The WPF metric measures count display, excludes complete preview loading and does not establish cold startup or the interaction target across machines. The JVM workload cannot predict phone latency. No 500,000-item test, memory profile, battery benchmark, cold packaged startup or continuous backup contention measurement was performed. See [build commands](BUILD.md) for reproduction.

## 18–21. Builds, packages and size

The repository's Build-Phase0.ps1 ran with local SDK paths, WindowsOnly plus Arm64 and AndroidOnly for the final publication. Windows .NET SDK 10.0.405 built Debug and self-contained Release targets. Gradle 8.13 with JDK 17 produced the debug, test and unsigned release APKs. App release numbers were retained. Paths are relative to the workspace.

| Artifact | Bytes | Change from earlier workspace artifact |
|---|---:|---:|
| artifacts/gallery/PocketDrive.Desktop-win-x64/PocketDrive.Desktop.exe | 231,172,094 | +1,851,100 |
| artifacts/gallery/PocketDrive.Desktop-win-x64.zip | 89,704,374 | No comparison |
| artifacts/gallery/PocketDrive.Desktop-win-arm64/PocketDrive.Desktop.exe | 247,945,091 | +4,345,996 |
| artifacts/gallery/PocketDrive.Desktop-win-arm64.zip | 84,341,503 | No comparison |
| artifacts/gallery/PocketDrive-debug.apk | 11,428,596 | +1,077,190 |
| android/app/build/outputs/apk/release/app-release-unsigned.apk | 9,200,508 | No comparison |
| android/app/build/outputs/apk/androidTest/debug/app-debug-androidTest.apk | 864,894 | New test fixture |

Earlier x64, ARM64 and debug APK outputs measured 229,320,994, 243,599,095 and 10,351,406 bytes. Differences include any toolchain or runtime variation. Five published hashes match artifacts/gallery/SHA256SUMS.txt. Checks verified PE architecture, embedded dataset and dependency names, Windows ZIP CRCs, notices and equality to the standalone executables. Both app APKs passed archive CRC checks. Their packaged map and license assets match the source and DEX contains ExifInterface. Android apksigner verified the v2 debug signature. The unsigned release cannot be installed as supplied. No clean-machine launch, ARM64 execution, signing of a production APK or public distribution was attempted.

## 22–24. Known issues, physical tests and incomplete work

* **Earlier test isolation issue.** An early WPF test harness instantiated the production App. Its startup handler could run before the disposable profile was ready. A benchmark process showed a startup dialog and was stopped. An earlier run might have opened or migrated the default local database. Whether it did so is unknown. The corrected test harness loads only application resources and creates a temporary loopback server. Do not infer anything about the state of an existing user database from these results.
* All 20 rows in the [physical matrix](PLACES_TEST_MATRIX.md) remain pending. The host had network access. Local bitmap and loopback tests cannot establish operation with external networking disabled. Real airplane mode, hotspot, changed drive letter, screen-off transfer, permission revocation, full backup-only restore and restart scenarios remain open. No signed production Android APK was produced because no authorized signing configuration was available.
* No licensed hosted regional catalog was configured. No standard tile server is scraped. Build or import maps locally and use paired PC downloads. Windows can share explicitly licensed packages. Reverse sharing uses the document picker and desktop import. No direct upload route, automatic version discovery or per-provider update feed exists. The Android activity owns transfers and surviving partial files need manual resume. A PC package with a different digest can coexist with the old version. There is no guaranteed screen-off continuation for map downloads.
* The bundled geography is a simplified country layer and nearest-town index. Finer administrative coverage requires a compatible dataset. One regional boundary file is active per installation. Severe generalization or ambiguous borders can give inaccurate labels. Date-line-crossing polygon data must be split at import. Raster validation samples a tile and checks dimensions on read. It cannot guarantee every image in the package is valid.
* Query aggregation, worker reads and sheet pages are bounded. Existing gallery and backup screens still maintain lists in memory. Android discovery can stream the MediaStore catalog again on resume, even when no original needs rereading. Free-text substring queries can scan matching rows. Full-text indexing, polygon selection, an edit undo stack and persistence of a checked multi-selection are absent. Android restores the viewport, mode and scoped filter where possible. Dialog selections are dismissed when permission or connection scope changes.
* Suggestions are explicitly regenerated with time, duration, count and consecutive-distance thresholds. Windows defaults are 48 hours, 100 km, three photos and 30 minutes. Android defaults are 36 hours, 500 km, three photos and 60 minutes. These local defaults and resulting groupings can differ. There is no continuous route or home inference. Capture offsets are used for calendar groups when supplied. Missing offsets and inaccurate device clocks can change grouping. Windows uses UTC as the fallback and Android uses local time. Approximate sequences are limited to a page on Windows and 500 photos on Android.
* Availability and authorization reflect the latest local knowledge. A disconnected device cannot detect a new revocation. Reconnect before relying on access or performing a restore. A cached preview cannot establish a usable original. The full format, performance, lifecycle, conflict, accessibility, theme, form factor and storage-pressure matrices have not been exercised. No claim is made that every requested acceptance condition passed.

## 25. Installing and testing

1. Review [build and distribution](BUILD.md), verify package hashes and use an isolated Windows account or disposable test environment. Keep a copy of existing application state before a schema upgrade. Extract the ZIP for the correct CPU, including licenses, and run PocketDrive.Desktop.exe.
2. Use an authorized Android 10 or later test phone with synthetic photos. Install the debug APK via `adb install -r artifacts/gallery/PocketDrive-debug.apk` only when compatible with the existing signing identity. Do not uninstall a real app to bypass a signing mismatch.
3. Follow the [user guide](PLACES_GUIDE.md) to enable Map, approve photo access, load a region and test markers, heat, dates, manual edits, trip grouping and privacy clearing. Test each application with external network access disabled. Use the existing QR flow on an isolated local network to test separate sync opt-ins, package transfer and verified restore.
4. Enter actual results in [PLACES_TEST_MATRIX.md](PLACES_TEST_MATRIX.md) and keep [Phase 0 checks](TESTING.md) separate. Treat these artifacts as a preview until those checks pass.
