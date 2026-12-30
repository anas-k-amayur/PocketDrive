# Places architecture

## Data flow

1. Windows discovers eligible media_assets through verified replicas. A database trigger queues assets on replica insertion. Completion wakes a single asynchronous reader. It checks current settings, original revision, profile/folder, drive marker and availability before retaining results. MetadataExtractor parses EXIF and recognized video location tags. Transient failures have bounded retry intervals. Cached state survives unavailable drives.
2. Android MediaCatalog streams authorized MediaStore rows into a batched SQLite projection. PlaceWorker uses battery-aware WorkManager jobs and respects the backup lock. Only pending, changed, retried or rebuilt records need original-file reads. ExifInterface and MediaMetadataRetriever consume read-only file descriptors. Backup uploads retain their own existing representation choices. Full-access and selected-access evidence are distinguished at query time.
3. [Database projections](DATABASE.md) separate edits from observed coordinates. The map, list, timeline and editing flows reuse filtered SQL. Availability is computed across replicas. Server-issued revision changes use [scoped APIs](API.md). A conflict stores the pending client edit while retaining the newer server row. Tombstones take priority over unacknowledged observations.
4. WPF MapSurface and Android AtlasView use normalized Web Mercator for display and clamp latitude only for projection. Stored points remain WGS84. Native text and raster decoding avoid provider-specific glyph/style protocols. Region packages and place boundaries use [documented file formats](OFFLINE_MAPS.md). Point containment is approximate for the bundled simplified countries. Imported polygons are tested by latitude band and bounding box before an even-odd crossing test. Haversine distance handles the short arc across the international date line.
5. Viewport updates are debounced and cancel prior SQLite work. Generation checks discard stale results. Aggregated markers carry a representative photo and counts. Desktop uses degree cells scaled with zoom. Android uses longitude and Mercator Y. Both coarsen crowded grids. Native drawing bounds the number of view objects. Selection opens a paginated gallery. WPF uses its MediaViewerWindow and Android uses MediaViewer or RemoteLibrary. Restore uses the existing verified pipeline.

## Technology decisions

The shared renderer contract is data plus tile addressing. Native drawing and existing SQLite libraries work with the project targets without installing another runtime, shader set, font bundle or internet-dependent style. Mapsui and MapLibre were considered but no integration was necessary for this raster-only scope. No claim is made about arbitrary MBTiles SDK compatibility. MetadataExtractor 2.10.0 targets a runtime compatible with .NET 10. AndroidX ExifInterface 1.4.2 builds on the project's API 29 floor. AndroidX WorkManager 2.10.0 and OkHttp 4.12.0 were already present. See [notices](../THIRD_PARTY_LICENSES.md).

## Local street layers

The optional XML builders use a bounded node-first pass, a per-zoom drawing budget and the native drawing API for each platform. They generate PNG tiles in a temporary directory and submit a flat TMS database to the normal installer. Android runs the picker workflow on the map manager worker, requests a local document and disables XML document type processing. Both builders skip incomplete ways. Only the rendering and package metadata are retained. The local extract is never used to query a network service.

For a missing raster, the viewport checks eligible packages at the requested resolution before trying parents in nearest-first order, up to five levels. Sibling cells share one source image. The low bits of the unwrapped XYZ cell select its north-origin crop. Only the SQLite lookup inverts the parent row to TMS. A package-specific choice never borrows a tile from a different package. Neither tile selection nor magnification changes photo coordinates, clustering or indexing.

## Boundaries of the implementation

Server consent is per profile and device folder. Maps for redistribution are explicitly shared globally with paired devices. Saved points, trip groupings, histories and regional boundary files remain local. Android settings are per installation. Desktop map preferences are per profile. Reassignment and revocation require a connection before the phone can know about the change. A disconnected device cannot provide a fresh verification. A geotag must never change backup eligibility or deletion consent.
