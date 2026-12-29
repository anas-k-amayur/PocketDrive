# Offline Maps

The bundled overview shows Natural Earth countries. At high zoom its outlines can differ from detailed tiles. A blank patch outside package coverage is expected. No online tile fallback exists. Use **Settings → Offline Maps** or open Offline Maps inside Map.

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
