# Offline Maps

## Switch the base map

Open **Map → Base map** on Windows or Android. The choice leaves photo filters and the viewport in place. Windows saves it per gallery profile. Android saves it locally for the app.

* **Automatic** uses available regional packages over the built-in map.
* **Natural Earth** uses only the bundled map. From zoom 4, the map shows more detailed country and administrative boundaries, lakes and populated places. Major roads appear at zoom 5, rivers at 6 and additional roads at 7. This generalized data is useful for orientation. It lacks neighborhood detail and can be inaccurate at high zoom.
* Select an **installed package** to limit the overlay to that file. If an exact tile is missing, both apps look up to five levels farther out and enlarge the matching part of a local tile. **Magnified tiles** indicates this fallback. Enlargement preserves context without adding detail. Automatic mode checks all eligible maps at the current zoom before using a coarser tile. A specific map selection limits the search to that package. The built-in map shows through where no tile is available. Removing the selected file returns the view to Natural Earth. A successful local replacement follows the new package identity.

Use **Settings → Offline Maps** or **Add offline map** to install a region. Select **Show coverage** to center on an installed region at a supported zoom. There is no request to an external service for the visible area. Neither Google nor Bing is integrated.

## Street maps from OpenStreetMap

Both apps can draw a street map from a small local OpenStreetMap extract. You can do this directly on the phone without a PC or a paired connection. PocketDrive has no built-in street database.

1. Obtain a small licensed **.osm** or **.osm.gz** file from storage you control, such as a USB drive. Use standard OSM XML with nodes before ways. The builder does not accept .osm.pbf, ZIP files or map website URLs. It makes no requests to a tile server. If you separately visit a website to request an extract, that website may learn the requested region. A pre-existing local extract avoids this disclosure.
2. On Android open **Settings → Offline Maps → Build from local OpenStreetMap XML**. Choose the file on the phone, enter a name and version, and review the tile count, zoom range and space estimate. Confirm and keep the app open while it draws and verifies the map. The new map opens automatically. **Cancel** during rendering discards the unfinished work.
3. On Windows open **Offline Maps → Build street map from local OpenStreetMap XML**. Choose the file, review the tile count, zoom range and storage estimate, give the map a name and version, then choose **Build and install**. The PC draws PNG tiles locally. Only the resulting map is installed. It starts private.
4. In the installed maps list select **Show coverage on map**. Zoom in within the listed range. Roads and streams appear where included, with additional names at zoom 14 and buildings at 15. The importer handles simple ways, some land and water features and place labels. It omits unsupported tags, relations, incomplete ways and missing tiles. It does not provide navigation or a complete street directory.
5. To copy a Windows map to the phone, follow **Download a map from a paired PC** below. Open **Base map** on the phone to choose it. No location-sync setting is required to receive a map. Only share a file if you have redistribution rights and the file contains no private edits.

Use a neighborhood extract. Limits apply to compressed files and expanded XML. For Android use UTF-8 and keep individual XML tags and text spans under 64 KiB.

| Maximum | Android | Windows |
|---|---:|---:|
| File | 24 MiB | 128 MiB |
| Expanded XML | 24 MiB | 128 Mi characters |
| Nodes | 60,000 | 300,000 |
| References | 150,000 | 800,000 |
| Nodes per way | 8,000 | 12,000 |
| Displayed features | 20,000 | 60,000 |
| Tiles | 384 | 1,800 |

The zoom range starts at 11 for line and place features and reaches up to 17 when the rendering budget permits. Building-only extracts start at 15. Long roads and dense areas can hit the drawing limit before reaching these file limits. Try a smaller extract for more detail. For larger areas use a prepared, licensed raster MBTiles package.

## Install an existing region

Use **Import** and select a trusted, self-contained .mbtiles file from local storage, USB or the Android system document picker. Allow space for the new file in addition to any previous version. Choose an installed package to inspect version, size, credits, coverage and zoom, show coverage, verify SHA-256, replace from file or remove. Map removal is separate from media and location records. Do not import archives or database files requiring sidecar WAL files.

Both platforms support the same subset of [MBTiles 1.3](https://github.com/mapbox/mbtiles-spec/blob/master/1.3/spec.md).

* Flat SQLite tables metadata(name,value) and tiles(zoom_level,tile_column,tile_row,tile_data) with a unique index on the three integer tile coordinates recommended. No views, triggers or virtual tables. Maximum 32 GiB per file, 256 metadata rows.
* Provide name, format (png, jpg or jpeg), plain-text attribution, bounds in west,south,east,north order and preferably version. Split regions crossing ±180° into two packages. Use TMS scheme with Web Mercator tiles at zoom 0–22. Each tile must be a square 256 or 512 pixel PNG or JPEG no larger than 1 MiB. The adapter inverts XYZ rows using 2^zoom − 1 − y. Vector PBF, style files, external fonts and sprites are not interpreted.
* The importer checks structure, SQLite quick check, metadata, coordinate and blob limits and a sample raster. Raster dimensions are checked on read. This is not proof of origin or a guarantee that every tile decodes. Obtain maps from trusted sources and compare a publisher checksum independently when supplied.

## Build from local XYZ tiles

On Windows use **Build from a local XYZ tile folder** and select the parent of the zoom directories. For instance a file at 2/3/1.png is column 3 and XYZ row 1 at zoom 2. Use one raster format throughout. Enter a name, version and attribution, review size and confirm. The builder skips links, enumerates deterministically, converts rows to TMS and computes coverage from tile edges. It builds in a temporary database, then installs through the standard importer. Allow space for two copies plus database overhead. The loopback suite generates and verifies a synthetic input entirely in a temporary directory.

## Download a map from a paired PC

1. Only for a redistributable package, select **Share with paired devices** and confirm the rights. This grants access to every paired device, independent of the gallery profile. Use **Stop sharing** to withdraw future downloads. An update resets sharing. Export copies a licensed file to a new filename.
2. Connect the phone through the existing trusted connection. On Android open **Offline Maps → Download or resume from paired PC**. Wi-Fi only is enabled by default. For a phone acting as the hotspot, Android may not classify its own connection as Wi-Fi. Review that preference if the local connection is rejected.
3. Choose a map and confirm its size. Pause leaves the partial bytes. To resume select the same map again. Cancel discards the partial transfer. A full response restarts a range request safely. The final size, hash and database must pass before installation. For a replacement from the PC with another ID, remove the old version once the new one is verified.
4. After installing, open **Show coverage** and zoom into a supported level. Test with all networking disabled before travel. See [data licenses](MAP_DATA_LICENSES.md).

There is no hosted download catalog, automatic update service or direct phone upload route. For transfer back to a PC use Android Export through a document provider and import that file on Windows. Pausing applies to paired downloads. The Android activity owns transfers and surviving partial files require manual resume after process death.


## Optional regional boundaries

Install one small, licensed UTF-8 TSV dataset on each device from **Offline Maps → Regional place boundaries** (Windows uses **Import regional place boundaries**). The same dataset applies to all profiles locally. It is separate from raster packages. Replacing it invalidates place labels. Enable identification and indexing to repopulate them. The file replaces earlier regional data, so combine non-overlapping regions before import. Transfer it manually using storage you control. No regional boundary dataset is bundled beyond the country overview.

The first line contains plain-text version and attribution, up to 240 characters. Each following record is a level, a Unicode name (up to 120 characters), then one or more closed rings. Separate fields with tabs and coordinate pairs with a single space. Each pair is longitude,latitude in decimal degrees. Example synthetic test data follows.

```text
Synthetic example 1.0
state	Example state	0,0 4,0 4,4 0,4 0,0
district	Example district	0,0 3,0 3,3 0,3 0,0	1,1 2,1 2,2 1,2 1,1
```

Supported levels in increasing detail are state, district, city, town, village and locality. Interior rings exclude holes via even-odd containment. Within a level the first matching polygon by ascending bounding-box area wins. Labels list matches from specific to general. Search by a name fragment to find indexed photos. Shared borders use the half-open crossing rule and are inherently ambiguous. Split shapes at the date line. Limits are 4 MiB, 4,096 polygons, 120,000 coordinates, 262,144 characters per line and at most 180 degrees of longitude per polygon. Use small simplified regional extracts. This format is independent of MBTiles and does not request addresses from a provider.
