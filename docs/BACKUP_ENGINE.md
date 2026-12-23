# Backup engine

Android indexes accessible MediaStore records using volume, ID, size, dates and modification generation where available. Backup records and manifest cursors are scoped to the paired server and destination. Android caches SHA-256 for unchanged media and uses it to verify content matches even when names differ. The Windows index is restricted to the authenticated device.

The server stages media on the selected volume, commits upload offsets in 4 MiB chunks and verifies SHA-256 before atomic finalization. An operation ID makes a retried upload creation recover the same transfer. Files stay in ordinary formats under `PocketDrive/Backups/Device_…/album/year/month` by default. Turn off **Use year and month folders** in the Windows destination settings to place future backups directly in their album folders. The server retains older content records and disambiguates colliding filenames. Verified duplicate content can share a stored copy.

A reconnect requests manifest changes since the last revision. Windows checks presence, size and filesystem modification stamps and rehashes changed files. If the destination goes offline, Android preserves the previous index. Files missing from an available destination return to the pending set. Android uses a fresh content verification on both sides for Free Up Space and obtains the platform deletion confirmation. Removing local media has no effect on the Windows backup.

Automatic backup is opt-in. While the app is open it can start when a trusted server is reachable. WorkManager schedules best-effort periodic work subject to Android network, charging and execution restrictions. Saved offsets allow another run to continue an interrupted transfer.
