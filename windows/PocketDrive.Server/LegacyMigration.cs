using System.Runtime.Versioning;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace PocketDrive.Server;

[SupportedOSPlatform("windows")]
internal static class LegacyMigration
{
    public static MigrationReport RunIfNeeded(LocalState state, LocalDatabase db, bool copiedFromPhase0)
    {
        var existing = LocalDatabase.GetMeta(db.Read(c => c), null, "legacy_migrated");
        if (existing is not null)
        {
            var migratedAt = long.TryParse(existing, out var ts) ? ts : (long?)null;
            return new MigrationReport(false, db.GetMeta("legacy_snapshot_dir"), 0, 0, 0, 0, 0, 0, 0,
                copiedFromPhase0 || state.HasFile("migrated-from-phase0.json"), migratedAt);
        }

        var hasDestinations = state.HasFile("backup-destinations.json");
        var hasDevices = state.HasFile("devices.json");
        var mediaFiles = state.List("*.media.json");
        var mediaTransferFiles = state.List("*.media-transfer.json");
        var diagTransferFiles = state.List("*.transfer.json");

        if (!hasDestinations && !hasDevices && mediaFiles.Count == 0 &&
            mediaTransferFiles.Count == 0 && diagTransferFiles.Count == 0)
        {
            return new MigrationReport(false, null, 0, 0, 0, 0, 0, 0, 0,
                copiedFromPhase0 || state.HasFile("migrated-from-phase0.json"), null);
        }

        var legacyDestinations = hasDestinations
            ? state.Read<LegacySettings>("backup-destinations.json") ?? new LegacySettings(Guid.Empty, [])
            : new LegacySettings(Guid.Empty, []);
        var legacyDevices = hasDevices
            ? state.Read<List<LegacyDevice>>("devices.json") ?? []
            : [];
        var legacyMedia = mediaFiles
            .Select(path => state.Read<LegacyIndexedMedia>(Path.GetFileName(path))!)
            .ToArray();
        var legacyTransfers = mediaTransferFiles
            .Concat(diagTransferFiles)
            .Select(path => state.Read<LegacyJob>(Path.GetFileName(path))!)
            .ToArray();

        // Snapshot all legacy JSON metadata before altering the database. Originals are left untouched.
        var stamp = DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss");
        var snapshotName = $"migration-backup-{stamp}";
        var snapshotDir = state.SubdirectoryPath(snapshotName);
        Directory.CreateDirectory(snapshotDir);
        var filesToSnapshot = new List<string>();
        if (hasDestinations) filesToSnapshot.Add(state.PathFor("backup-destinations.json"));
        if (hasDevices) filesToSnapshot.Add(state.PathFor("devices.json"));
        if (state.HasFile("server.json")) filesToSnapshot.Add(state.PathFor("server.json"));
        filesToSnapshot.AddRange(mediaFiles);
        filesToSnapshot.AddRange(mediaTransferFiles);
        filesToSnapshot.AddRange(diagTransferFiles);
        foreach (var source in filesToSnapshot)
        {
            var dest = Path.Combine(snapshotDir, Path.GetFileName(source));
            File.Copy(source, dest, overwrite: true);
            if (new FileInfo(source).Length != new FileInfo(dest).Length)
                throw new IOException($"Snapshot verification failed for {Path.GetFileName(source)}.");
        }

        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var defaultProfileId = Guid.NewGuid();
        var locationsImported = 0;
        var foldersImported = 0;
        var devicesImported = 0;
        var assetsImported = 0;
        var replicasImported = 0;
        var transfersImported = 0;

        db.Write((conn, tx) =>
        {
            // Ensure default profile exists for migrated device folders.
            using (var profileCmd = conn.CreateCommand())
            {
                profileCmd.Transaction = tx;
                profileCmd.CommandText = """
                    INSERT INTO user_profiles(profile_id, display_name, slug, preferred_location_id, group_by_date, created_at, archived)
                    VALUES ($id, $name, $slug, NULL, 1, $now, 0);
                    """;
                profileCmd.Parameters.AddWithValue("$id", defaultProfileId.ToString("D"));
                profileCmd.Parameters.AddWithValue("$name", "Default Profile");
                profileCmd.Parameters.AddWithValue("$slug", "default");
                profileCmd.Parameters.AddWithValue("$now", now);
                profileCmd.ExecuteNonQuery();
            }

            var knownLocations = new HashSet<Guid>();
            foreach (var dest in legacyDestinations.Destinations)
            {
                var kind = dest.Volume.StartsWith(@"\\?\Volume", StringComparison.OrdinalIgnoreCase)
                    ? "fixed_disk" : "unknown";
                InsertLocation(conn, tx, dest.Id, dest.Name, kind, dest.Volume, dest.RelativePath,
                    dest.GroupByDate ?? true, dest.Id == legacyDestinations.Selected, now);
                knownLocations.Add(dest.Id);
                locationsImported++;
            }

            // Ensure any orphaned destination referenced by a media record is preserved.
            foreach (var orphanDestId in legacyMedia.Select(m => m.DestinationId).Distinct())
            {
                if (knownLocations.Contains(orphanDestId))
                    continue;
                InsertLocation(conn, tx, orphanDestId, $"Previous destination ({orphanDestId.ToString("N")[..8]})",
                    "unknown", "unknown:" + orphanDestId.ToString("N"), ".", true, false, now);
                knownLocations.Add(orphanDestId);
                locationsImported++;
            }

            var ownerToFolder = new Dictionary<Guid, Guid>();
            var deviceNames = legacyDevices.ToDictionary(d => d.Id, d => d.Name);
            var distinctOwners = legacyDevices.Select(d => d.Id)
                .Concat(legacyMedia.Select(m => m.Owner))
                .Concat(legacyTransfers.Select(t => t.Owner))
                .Where(id => id != Guid.Empty)
                .Distinct()
                .ToArray();

            foreach (var owner in distinctOwners)
            {
                var folderId = owner; // Preserve deterministic mapping from legacy owner GUID.
                var displayName = deviceNames.TryGetValue(owner, out var devName) && !string.IsNullOrWhiteSpace(devName)
                    ? devName.Trim()
                    : $"Device {owner.ToString("N")[..8]}";
                var diskFolderName = "Device_" + owner.ToString("N")[..12];
                using var folderCmd = conn.CreateCommand();
                folderCmd.Transaction = tx;
                folderCmd.CommandText = """
                    INSERT INTO user_folders(folder_id, profile_id, display_name, disk_folder_name, kind,
                        origin_device_id, preferred_location_id, group_by_date, created_at, archived)
                    VALUES ($id, $profile, $name, $disk, 'device_linked', $origin, NULL, NULL, $now, 0);
                    """;
                folderCmd.Parameters.AddWithValue("$id", folderId.ToString("D"));
                folderCmd.Parameters.AddWithValue("$profile", defaultProfileId.ToString("D"));
                folderCmd.Parameters.AddWithValue("$name", displayName);
                folderCmd.Parameters.AddWithValue("$disk", diskFolderName);
                folderCmd.Parameters.AddWithValue("$origin", owner.ToString("D"));
                folderCmd.Parameters.AddWithValue("$now", now);
                folderCmd.ExecuteNonQuery();
                ownerToFolder[owner] = folderId;
                foldersImported++;
            }

            foreach (var device in legacyDevices)
            {
                using var devCmd = conn.CreateCommand();
                devCmd.Transaction = tx;
                devCmd.CommandText = """
                    INSERT INTO paired_devices(device_id, name, token_hash, active_folder_id, last_seen_at, revoked_at, created_at)
                    VALUES ($id, $name, $hash, $folder, NULL, NULL, $now);
                    """;
                devCmd.Parameters.AddWithValue("$id", device.Id.ToString("D"));
                devCmd.Parameters.AddWithValue("$name", device.Name);
                devCmd.Parameters.AddWithValue("$hash", device.TokenHash);
                devCmd.Parameters.AddWithValue("$folder", ownerToFolder[device.Id].ToString("D"));
                devCmd.Parameters.AddWithValue("$now", now);
                devCmd.ExecuteNonQuery();
                devicesImported++;
            }

            // Detect shared dedup files (oldest backed_up_at owns the physical path).
            var primaryByFile = legacyMedia
                .GroupBy(m => (m.DestinationId, Path: m.FilePath.ToLowerInvariant(), Sha: m.Entry.Sha256.ToLowerInvariant()))
                .ToDictionary(
                    g => g.Key,
                    g => g.OrderBy(x => x.Entry.BackedUpAt == 0 ? x.Entry.VerifiedAt : x.Entry.BackedUpAt).First().Entry.Id);

            long maxRevision = 0;
            foreach (var item in legacyMedia.OrderBy(m => m.Revision))
            {
                var entry = item.Entry;
                var backedUpAt = entry.BackedUpAt == 0 ? entry.VerifiedAt : entry.BackedUpAt;
                var folderId = ownerToFolder[item.Owner];
                var sha = entry.Sha256.ToLowerInvariant();
                var primaryReplicaId = primaryByFile[(item.DestinationId, item.FilePath.ToLowerInvariant(), sha)];
                var sharedFrom = primaryReplicaId == entry.Id ? (Guid?)null : primaryReplicaId;

                using (var assetCmd = conn.CreateCommand())
                {
                    assetCmd.Transaction = tx;
                    assetCmd.CommandText = """
                        INSERT INTO media_assets(asset_id, profile_id, folder_id, origin_device_id, source_key,
                            name, relative_path, album, mime_type, size, sha256, captured_at, modified_at,
                            width, height, duration_ms, thumb_rel_path, created_at)
                        VALUES ($id, $profile, $folder, $origin, $key, $name, $rel, $album, $mime,
                            $size, $sha, $captured, $modified, NULL, NULL, NULL, NULL, $created);
                        """;
                    assetCmd.Parameters.AddWithValue("$id", entry.Id.ToString("D"));
                    assetCmd.Parameters.AddWithValue("$profile", defaultProfileId.ToString("D"));
                    assetCmd.Parameters.AddWithValue("$folder", folderId.ToString("D"));
                    assetCmd.Parameters.AddWithValue("$origin", item.Owner.ToString("D"));
                    assetCmd.Parameters.AddWithValue("$key", entry.Key);
                    assetCmd.Parameters.AddWithValue("$name", entry.Name);
                    assetCmd.Parameters.AddWithValue("$rel", entry.RelativePath);
                    assetCmd.Parameters.AddWithValue("$album", entry.Album);
                    assetCmd.Parameters.AddWithValue("$mime", entry.MimeType);
                    assetCmd.Parameters.AddWithValue("$size", entry.Size);
                    assetCmd.Parameters.AddWithValue("$sha", sha);
                    assetCmd.Parameters.AddWithValue("$captured", entry.CapturedAt);
                    assetCmd.Parameters.AddWithValue("$modified", entry.ModifiedAt);
                    assetCmd.Parameters.AddWithValue("$created", backedUpAt);
                    assetCmd.ExecuteNonQuery();
                    assetsImported++;
                }

                using (var repCmd = conn.CreateCommand())
                {
                    repCmd.Transaction = tx;
                    repCmd.CommandText = """
                        INSERT INTO media_replicas(replica_id, asset_id, location_id, file_path, write_stamp,
                            state, backed_up_at, verified_at, revision, shared_from_replica_id)
                        VALUES ($rid, $aid, $loc, $path, $stamp, $state, $backed, $verified, $rev, $shared);
                        """;
                    repCmd.Parameters.AddWithValue("$rid", entry.Id.ToString("D"));
                    repCmd.Parameters.AddWithValue("$aid", entry.Id.ToString("D"));
                    repCmd.Parameters.AddWithValue("$loc", item.DestinationId.ToString("D"));
                    repCmd.Parameters.AddWithValue("$path", item.FilePath);
                    repCmd.Parameters.AddWithValue("$stamp", item.WriteStamp);
                    repCmd.Parameters.AddWithValue("$state", entry.State);
                    repCmd.Parameters.AddWithValue("$backed", backedUpAt);
                    repCmd.Parameters.AddWithValue("$verified", entry.VerifiedAt);
                    repCmd.Parameters.AddWithValue("$rev", item.Revision);
                    repCmd.Parameters.AddWithValue("$shared", LocalDatabase.DbValue(sharedFrom?.ToString("D")));
                    repCmd.ExecuteNonQuery();
                    replicasImported++;
                }
                maxRevision = Math.Max(maxRevision, item.Revision);
            }

            foreach (var job in legacyTransfers)
            {
                var sourceJson = job.Source is null ? null : JsonSerializer.Serialize(job.Source);
                var folderId = job.Source is not null && ownerToFolder.TryGetValue(job.Owner, out var fid) ? fid : (Guid?)null;
                var locationId = job.Source?.DestinationId;
                using var txCmd = conn.CreateCommand();
                txCmd.Transaction = tx;
                txCmd.CommandText = """
                    INSERT OR IGNORE INTO transfer_jobs(job_id, owner_device_id, folder_id, location_id,
                        size, sha256, received_bytes, state, source_json, final_path, reused, group_by_date, updated_at)
                    VALUES ($id, $owner, $folder, $loc, $size, $sha, $recv, $state, $src, $final, $reused, $group, $now);
                    """;
                txCmd.Parameters.AddWithValue("$id", job.Id.ToString("D"));
                txCmd.Parameters.AddWithValue("$owner", job.Owner.ToString("D"));
                txCmd.Parameters.AddWithValue("$folder", LocalDatabase.DbValue(folderId?.ToString("D")));
                txCmd.Parameters.AddWithValue("$loc", LocalDatabase.DbValue(locationId?.ToString("D")));
                txCmd.Parameters.AddWithValue("$size", job.Size);
                txCmd.Parameters.AddWithValue("$sha", job.Sha256.ToLowerInvariant());
                txCmd.Parameters.AddWithValue("$recv", job.ReceivedBytes);
                txCmd.Parameters.AddWithValue("$state", job.State);
                txCmd.Parameters.AddWithValue("$src", LocalDatabase.DbValue(sourceJson));
                txCmd.Parameters.AddWithValue("$final", LocalDatabase.DbValue(job.FinalPath));
                txCmd.Parameters.AddWithValue("$reused", job.Reused ? 1 : 0);
                txCmd.Parameters.AddWithValue("$group", LocalDatabase.DbValue(job.GroupByDate is bool g ? (g ? 1 : 0) : null));
                txCmd.Parameters.AddWithValue("$now", now);
                txCmd.ExecuteNonQuery();
                transfersImported++;
            }

            if (assetsImported != legacyMedia.Length || replicasImported != legacyMedia.Length ||
                devicesImported != legacyDevices.Count)
            {
                throw new InvalidOperationException("Legacy migration count check failed; rolling back transaction.");
            }

            LocalDatabase.SetLastRevisionAtLeast(conn, tx, maxRevision);
            LocalDatabase.SetMeta(conn, tx, "legacy_migrated", now.ToString());
            LocalDatabase.SetMeta(conn, tx, "legacy_snapshot_dir", snapshotName);
        });

        return new MigrationReport(true, snapshotName, 1, foldersImported, devicesImported, locationsImported,
            assetsImported, replicasImported, transfersImported,
            copiedFromPhase0 || state.HasFile("migrated-from-phase0.json"), now);
    }

    private static void InsertLocation(SqliteConnection conn, SqliteTransaction tx, Guid id, string displayName,
        string kind, string volumeGuid, string relativePath, bool groupByDate, bool isSelected, long now)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO storage_locations(location_id, display_name, kind, volume_guid, volume_serial,
                volume_label, filesystem, last_mount_path, relative_path, marker_id, marker_pending,
                group_by_date, is_selected, last_health, last_seen_at, last_capacity_bytes, last_free_bytes, created_at)
            VALUES ($id, $name, $kind, $vol, NULL, NULL, NULL, NULL, $rel, $marker, 1,
                $group, $selected, 'unknown', NULL, NULL, NULL, $now);
            """;
        cmd.Parameters.AddWithValue("$id", id.ToString("D"));
        cmd.Parameters.AddWithValue("$name", string.IsNullOrWhiteSpace(displayName) ? "Backup location" : displayName);
        cmd.Parameters.AddWithValue("$kind", kind);
        cmd.Parameters.AddWithValue("$vol", volumeGuid);
        cmd.Parameters.AddWithValue("$rel", relativePath);
        cmd.Parameters.AddWithValue("$marker", Guid.NewGuid().ToString("D"));
        cmd.Parameters.AddWithValue("$group", groupByDate ? 1 : 0);
        cmd.Parameters.AddWithValue("$selected", isSelected ? 1 : 0);
        cmd.Parameters.AddWithValue("$now", now);
        cmd.ExecuteNonQuery();
    }

    private sealed record LegacyDestination(Guid Id, string Volume, string RelativePath, string Name, bool? GroupByDate = null);
    private sealed record LegacySettings(Guid Selected, List<LegacyDestination> Destinations);
    private sealed record LegacyDevice(Guid Id, string Name, byte[] TokenHash);
    private sealed record LegacyMediaEntry(Guid Id, string Key, string Name, string RelativePath, string Album, string MimeType,
        long CapturedAt, long ModifiedAt, long Size, string Sha256, long VerifiedAt, string State, long BackedUpAt);
    private sealed record LegacyIndexedMedia(Guid Owner, Guid DestinationId, LegacyMediaEntry Entry, string FilePath, long WriteStamp, long Revision);
    private sealed record LegacyJob(Guid Id, Guid Owner, long Size, string Sha256, long ReceivedBytes, string State,
        MediaSource? Source = null, string? FinalPath = null, bool Reused = false, bool? GroupByDate = null);
}
