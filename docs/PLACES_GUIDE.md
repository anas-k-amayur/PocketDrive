# Using PocketDrive Places

## First use

Install the Windows build for your machine and the Android test APK following [BUILD.md](BUILD.md). The existing backup destination, pairing and restore procedures still apply. Use a temporary profile and generated photos for initial validation.

On **Windows**, choose **Map** in the sidebar and select a profile. Enable indexing for that profile. An existing backup must be verified before its original is eligible for extraction. The status area distinguishes pending inspection, no GPS and failures. To pause, rebuild, or exclude device folders, open **Privacy**.

On **Android**, open **Map** between Albums and Backup. Enable private indexing, grant access to your desired media and allow reading location metadata. If you decline you can use **Settings → Privacy · Photo Locations** and Android app permissions to change the decision. A battery constraint or an active backup can delay work. Choosing albums for automatic backup does not limit local browsing. Scroll the map toolbar sideways on small displays.

## Explore

* Choose **Base map** for automatic regional coverage, the built-in Natural Earth layers or one installed package. For street detail, [build a map from a local OpenStreetMap file](OFFLINE_MAPS.md#street-maps-from-openstreetmap) on Windows or Android, or import compatible raster MBTiles. **Show coverage** selects and centers an installed map. **Magnified tiles** means you are looking at an enlarged part of an existing tile. Zoom out for sharper labels.
* Drag to pan. Use the mouse wheel, pinch, double tap on Android or ± controls. Fit zooms to matching photos. Return to World or Reset to see the overview. The map uses latitude and longitude in that order for point entry.
* Select a marker to browse the matching rectangle. Zoom in to separate nearby points. Photos with identical coordinates stay together. Windows supports Shift-drag. On Android choose Draw area then drag, or choose Visible area. Use the sheet to page through dense groups.
* Android badges show D for local, ✓ for local and backed up, B for backup only, ! for offline, × for missing and ± for mixed. Windows shows ✓ for available, × for multiple available, – for offline, ! for missing and ± for mixed. Availability is the latest known state and can change between selecting and opening.
* Combine **Filters** with **Search**. Type part of a name, album, filename or a decimal coordinate pair. On Android choose the Photos result to filter the library, or a geographic suggestion to position the map. The ≈ prefix means a nearby town within 15 km. When you install a [regional boundary file](OFFLINE_MAPS.md#optional-regional-boundaries) and enable identification, browse by State, District and City. Those filters require containment in an imported boundary at that level. A nearby town estimate does not qualify. Combine the filters to distinguish similarly named places. Use Clear or Reset to remove filters.
* Select Heatmap in the desktop mode menu or Android **View**. The legend shows relative density for this view. Select a density area to browse its photos. Switch back to clusters for thumbnails.
* Use **Browse** for countries, named places, frequency, recency, years, months, days and trips. On Android choose **Places and timeline**. A dotted or connecting line only approximates the order of photographed points. It cannot show actual roads or continuous movement. Missing dates are not evidence for trips. Enable suggestions in Privacy and explicitly regenerate with your time, distance and size criteria. You can rename, split or merge groupings. Deleting a trip preserves its media.
* Select **Photos Without Location** to see inspected items without a usable position. Review Pending, permission or failure categories separately. For local videos, extraction depends on container support.

## Manage locations

On Android tap the photo in the sheet for details, or check multiple photos then use Actions. With no checkmarks **All matching** can span more than the current page. Review the count before proceeding. Enter coordinates, choose a saved point, search for a town, use a copied location, or select Pick on map and long press a point. Long pressing outside an edit can save a new place. On Windows use the photo panel to select photos and edit, or right-click a position. Saved places can include a radius. Select one to filter nearby photos.

Edits are metadata only. Restore original removes a manual override. Hide suppresses a location without changing the file. Read [privacy controls](LOCATION_PRIVACY.md) before clearing. Stopping indexing keeps observations unless explicitly cleared.

## Backups and offline access

1. Use the [offline maps guide](OFFLINE_MAPS.md) to import a region, build from a local XYZ directory or download a licensed package from the paired PC. There is no external map service. Test important regions with networking switched off before relying on them.
2. To share photo locations, opt into synchronization in both privacy panels. This is separate from sharing a map. The phone uses the trusted PC connection. Wait for manifest reconciliation and metadata sync. When the PC has no GPS evidence, eligible phone observations can fill it. Use Android **Browse → Sync conflicts** to review and resolve conflicting edits.
3. After Free Up Space, try **Filters → All photos → Backup only**. Android retains authorized locations and available cached previews. For an available original, tap its thumbnail and choose Open to use the existing remote viewer, or use the actions menu to restore selected backup-only items. Connect the PC and the correct destination if the app reports offline storage. Existing restore code verifies content before publishing the mobile copy.
4. Missing is different from disconnected. A verified replica on another connected destination can serve the original. A thumbnail or location is never evidence of an available copy.

This is a test build. [Physical acceptance](PLACES_TEST_MATRIX.md) is outstanding.
