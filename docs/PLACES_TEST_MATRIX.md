# Places physical acceptance

Run with disposable profiles, temporary destinations and synthetic media. Use several explicit GPS positions including 0,0, nearby duplicates, opposite sides of the date line and a no-GPS item. Before testing transfer, verify the generated source file hashes privately. Never attach device identifiers, pairing secrets or personal photos to reports. Record installed build, device class, OS, network topology and timing. These are separate from the Phase 0 radio tests in TESTING.md.

| # | Preconditions | Steps | Expected | Actual | Status |
|---|---|---|---|---|---|
|1|PC with indexed backups|Disable internet before launching Windows. Open Map, pan, zoom, open a preview.|Overview, pins and local viewer work without external addresses.|Not run|Pending|
|2|Phone with synthetic photos|Enable airplane mode. Opt in to indexing. Allow original photo metadata and open Map.|Authorized local pins, names and previews appear with no connection.|Not run|Pending|
|3|Paired phone and PC on LAN without WAN|Enable Wi-Fi only. Reconnect and view backup-only media.|Local pinned HTTPS works without validated internet.|Not run|Pending|
|4|Router off, clean pairing|Join the PC or phone hotspot. Scan QR. Back up a tagged image, enable sync on both, reconnect.|Only assigned folder receives data. SHA-256 agrees and map displays one asset.|Not run|Pending|
|5|Paired PC, removable destination and cached thumbnail|Eject drive safely, reconnect the phone and select the pin.|Drive-offline status and cached metadata remain. Restore unavailable unless another verified replica exists.|Not run|Pending|
|6|Same disk from 5|Reconnect with changed drive letter. Refresh storage, open the pin.|Volume and marker locate the disk. No duplicate or missing flag.|Not run|Pending|
|7|Phone with unindexed library, sufficient battery|Start indexing, lock for ten minutes, unlock and inspect progress.|Scheduled work completes or resumes within OS limits. No lost edits.|Not run|Pending|
|8|Active large verified upload|Enable indexing, lock during transfer, interrupt network and reconnect.|Existing screen-off workflow, resume offset and final checksum remain correct.|Not run|Pending|
|9|Large shared region|Start PC download, lock the phone, unlock and resume if interrupted.|No partial installation. Final size and SHA-256 agree.|Not run|Pending|
|10|Both indexers busy|Close applications normally and reopen.|Durable jobs continue without processing all completed images again.|Not run|Pending|
|11|Windows actively indexing|Restart Windows, reopen and select profile.|Pending records recover. Manual locations and progress remain.|Not run|Pending|
|12|Several pages of authorized changes|Terminate Android process during sync and reopen.|Page and cursor commit together. No duplicate pins, lost conflicts or resurrected tombstones.|Not run|Pending|
|13|Android 14+ with Map open|Restrict access to selected photos, revoke metadata permission, then regrant one image.|Unauthorized previews disappear. Gallery and backup controls remain. Independently authorized remote records remain scoped.|Not run|Pending|
|14|Licensed flat package on USB|Import via Windows picker and Android document provider. Eject USB. Try a corrupt replacement.|Original map remains after failed update. Tiles work from app storage.|Not run|Pending|
|15|Private regional package on PC|Confirm redistribution rights and enable sharing. Download from paired phone. Pause, reconnect, resume and verify.|Only paired requests succeed. Completed file matches package ID. Private maps never appear.|Not run|Pending|
|16|Region from 15|Close both apps, disconnect networks and restart. Zoom inside and outside coverage.|Tiles and attribution inside coverage, world fallback outside. Photos remain selectable.|Not run|Pending|
|17|Verified local upload with GPS and cached preview|Use Free Up Space with Android consent. Browse Backup only. Restore from Map.|One backup-only asset changes to local plus verified. Original checksum and location are intact.|Not run|Pending|
|18|Location sync enabled on both platforms|Edit offline on phone, reconnect. Edit on both sides concurrently, resolve, hide and resync.|Matching edits converge, conflicts remain until resolved. Deleted and hidden locations stay off the map.|Not run|Pending|
|19|100,000 synthetic locations in disposable profile|Measure warm time to interactive map and 20 small viewport queries. Pan rapidly, switch profile, open dense cluster.|Target about 2 s and under 200 ms respectively. No stale results, cross-profile images or unbounded grids.|Not run|Pending|
|20|Fresh app data on test machines only, all external access disabled|Install packaged builds. Open Map before connecting or importing anything. Enable Places.|Bundled overview appears. No cloud prompt, unrequested GPS read or network fallback.|Not run|Pending|

## Private base map follow-up

| Preconditions | Steps | Expected | Actual | Status |
|---|---|---|---|---|
| Test installation with no map packages, internet disabled | Zoom in from the world view to levels 4–9, change theme, move across the date line. | More detailed land, towns, roads and water appear locally. Marker interactions still work. | Not run | Pending |
| Windows with a small licensed local OSM XML extract | Build from XML, choose Show coverage, check the labels and compare a known street, park or building to the extract. | The source remains unchanged. The package is private, with OSM attribution. | Not run | Pending |
| Android in airplane mode with small local .osm and .osm.gz files and a previously installed region | Choose Build from local OpenStreetMap XML. Cancel during rendering, check the old region, then finish a build. Restart and use Show coverage. | Old map survives cancellation. Completed map opens at street scale with credits and labels. No location permission or PC is needed for building a map. | Not run | Pending |
| Both apps with an overview and an overlapping higher-resolution map, internet disabled | Switch between Automatic and the overview. Zoom 1–5 levels past the overview, then 6 levels past its maximum. Inspect a landmark and a photo by the tile boundary. | Automatic prefers actual detail. A selected overview magnifies only its own pixels with a visible indicator, then falls back to Natural Earth. Photo positions stay fixed. | Not run | Pending |
| Two overlapping regional maps with different styling | Select each by name, pan rapidly, change to Natural Earth and restart. Repeat after a profile change and after deleting the selected file. | No stale tiles from a different package. Windows remembers the choice per profile. Removal returns to Natural Earth. | Not run | Pending |
| PC and phone with local-only Wi-Fi | Share the generated package after reviewing rights. Download from PC on Android, disconnect, use Show coverage, then switch base maps. | Android displays the installed street tiles and credit. No third-party map, viewport or location requests. | Not run | Pending |

## Additional regression checks

Try imported maps with malformed schema and dimensions, insufficient storage, revoked document access, user cancellation and identical contents. Verify unsharing and device revocation prevent subsequent requests. Test rotation, tablet layouts, dark theme, large text, screen readers, connection loss and privacy clearing during a query. Exercise same-content distinct assets, replacement at the same MediaStore key, missing files on a mounted disk, multiple destinations, changing folder assignment, offline geotag conflicts and upgrading a v3 installation. These remain pending.

