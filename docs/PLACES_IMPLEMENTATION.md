# Places implementation log

## M1 · Repository review and rendering
Android uses native Views, a single activity, MediaStore, BackupPanel sessions, SQLite BackupStore v3, gallery and remote thumbnail caches, a separate remote viewer and verified restore. ACCESS_MEDIA_LOCATION already supports original-media uploads. Windows uses WPF GalleryView and MediaViewerWindow, Kestrel PhaseZeroServer with a trusted route group, SQLite v3 assets and replicas, drive markers, post-finalization callbacks and a bounded thumbnail cache. Folder authorization comes from pairing. Review covered the migration roadmap, backup engine, existing OpenAPI routes, synthetic loopback suite, JVM tests and Build-Phase0 script. Physical Phase 0 remains pending.

Selected WPF DrawingContext and Android Canvas on the existing .NET 10 and Android API 29+ targets. They use the same Natural Earth data and flat SQLite raster MBTiles. WPF rendering tests exercise a bitmap. Android Canvas renders to a bitmap under Robolectric on API 29 and 34. Real display checks remain pending. Mapsui and MapLibre would add packaging, native rendering or style configuration for functions covered by these platform APIs. No runtime Python, mapping SDK, downloadable glyphs or paid service. No compatibility claim for those alternative SDKs.

## M2 · Persistence
Transactional schema version 4 adds the location projection and version 5 indexes individual administrative levels on each platform. MetadataExtractor 2.10.0 on Windows and AndroidX ExifInterface 1.4.2 with MediaMetadataRetriever on Android. Pending rows are persistent work records. Desktop uses SQLite R-tree where available with bounding-box post-filtering. Android uses indexed columns. No original-byte, checksum, pinning or Android deletion changes.

## M3 · Gallery integration
WPF Map navigation, WPF map and profile switching tests. Android tab, touch map and paged selection sheet. Existing thumbnail caches and viewers are reused. Indexing and sync require separate consent. Windows settings and Android Settings expose local controls.

## M4 · Offline packages
Natural Earth world and towns packaged on both targets. Raster import and inspection, Windows XYZ builder, license-confirmed sharing, authenticated catalog and ranged content. Android streams from the paired PC with private partial files. Tests cover synthetic PNG/TMS addressing, build, integrity, failed update, authorized Range and deletion. See OFFLINE_MAPS.md.

## M5 · Library and synchronization
Folder-authorized revision feed and compare-and-set edit endpoint. The Android client matches source identity plus verified content or a restore mapping. Server logical assets aggregate replicas. Review protocol/openapi.yaml and API.md for privacy and tombstone semantics.

## M6–M7 · Browsing and edits
Heat, offline lookup, search, filters, estimated towns, date and place groups, editable trips, saved points, manual overrides and privacy controls. One local versioned TSV dataset per installation can supply state, district, city, town, village and locality boundaries. It supports holes and overlapping levels. Dedicated state, district and city browsing requires imported data. No public download catalog is configured. The tests use synthetic locations. No handset was attached.

## M8 · Validation
Early integration passed Android debug compilation and JVM tests. Android platform tests later exposed an existing database startup failure when PRAGMA busy_timeout returned a result set. BackupStore now reads the returned row. Additional tests cover selected-access bounds, restoration of filters within the same authorization scope, and collisions between locally edited and remotely hidden locations. WPF load and rendering tests and Windows loopback passed. Tests were run at integration points during parallel development, not independently after every milestone. The first Release benchmark exposed a 4,810.2 ms median viewport query at 100,000 records. Starting the bounded join with media_location reduced median to 6.6 ms and p95 to 7.9 ms. The whole-world cluster query took 1,395 ms. JVM SQLite measured 231.66 ms for count and world clusters and 2.61 ms median, 3.46 ms p95 across 20 viewports. Both on a Core i5-12400 Windows host, synthetic data, no thumbnail or UI time. These tests differ in schema and storage and cannot predict phone timing. Set POCKETDRIVE_PLACES_BENCHMARK=1 to reproduce. See PLACES_TEST_MATRIX.md before any acceptance claim.


## Final preview checks

The final v5 builds passed the regular Windows loopback suite, isolated WPF tests, 48 JVM tests and 12 Robolectric checks. The separate earlier 4 GiB + 1 MiB loopback test passed in both directions. Lint reports zero errors and 60 warnings. The new Android runtime tests reproduced and fixed the existing SQLite configuration issue. Windows x64 and ARM64 were published. Android debug and unsigned release APKs and an instrumentation test APK were assembled. Checksums, license files, embedded geographic assets and debug signing were checked. ADB found no devices. The instrumentation and all physical scenarios remain pending. External network access was not disabled during host testing.

With the final regional cache columns the synthetic Windows SQL run measured 2,057 ms globally, 9.9 ms viewport median and 12.5 ms p95. WPF warm selection to counts measured 1,930 ms. The JVM values were 477.316 ms globally, 2.9242 ms median and 4.5343 ms p95. These runs overlapped other build work. See the [implementation report](PLACES_REPORT.md) for the full inventory, artifact sizes, status matrix, incomplete features and the early WPF test startup isolation issue. Use the [acceptance checklist](PLACES_TEST_MATRIX.md) before release.

## Offline detail and map selection follow-up

Windows and Android now share a 7,280,144-byte Natural Earth regional atlas. Zoom 4 and above draws the visible cells with more detailed borders, water, roads and labels beneath the regional tile layer. Users can select automatic coverage, the built-in map alone, or an individual offline package. Windows profiles retain their own selection. The Windows manager builds private attributed raster packages from small local OSM XML extracts for use on both platforms. See [installation and coverage limits](OFFLINE_MAPS.md) and the [data and reproduction notes](MAP_DATA_LICENSES.md). No external tile, photo, geocoding or viewport endpoint was added.

The Windows suite and isolated WPF tests passed, including synthetic OSM XML parsing, local rendering, private package installation, checksum verification, rejection of XML document type declarations and profile switching. The 48 JVM tests and Android host framework fixtures passed. Lint reported 0 errors and 60 warnings on the completed toolbar. A structural pass decoded the full atlas directory and all cells and verified 7,342 labels. The extra physical and network isolation checks in [the matrix](PLACES_TEST_MATRIX.md) remain pending. The earlier preview report records the original build before this follow-up.

## Local street map import and magnification

Android now builds attributed raster packages from local .osm or .osm.gz documents. It requests local storage in the system picker, bounds file size, geometry and rendering work, and installs through the existing private package verifier. Both apps focus the most detailed level of newly built street maps. They prefer exact tiles across eligible packages, then crop shared parent images for up to five levels inside package bounds. The map signals magnification and uses the built-in layer outside coverage. See [Offline Maps](OFFLINE_MAPS.md) for limits.

Windows loopback and isolated WPF regressions passed with new coverage, magnification, priority and wrapping cases. Android passed 48 JVM tests and 16 Robolectric checks on API 29 and 34 including generated street pixels, rejected inputs, cancellation cleanup and package boundaries. Android debug, unsigned release and instrumentation APKs assembled. Lint reported zero errors and 60 warnings. No physical device or isolated network run was available.
