using System.Globalization;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.Net.Http.Headers;

namespace PocketDrive.Server;

internal sealed record MediaSource(string Key, string Name, string RelativePath, string Album, string MimeType,
    long CapturedAt, long ModifiedAt, Guid DestinationId, Guid OperationId)
{
    public bool IsValid() => Field(Key, 240) && Field(Name, 255) && Field(RelativePath, 500, allowEmpty: true) &&
        Field(Album, 255) && Field(MimeType, 100) && DestinationId != Guid.Empty && OperationId != Guid.Empty &&
        CapturedAt is >= 0 and <= 253402300799999 && ModifiedAt is >= 0 and <= 253402300799999 &&
        (MimeType.StartsWith("image/", StringComparison.Ordinal) || MimeType.StartsWith("video/", StringComparison.Ordinal)) &&
        MimeType.AsSpan(6).Length > 0 && MimeType.AsSpan(6).ToString().All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '+' or '-');

    private static bool Field(string? value, int max, bool allowEmpty = false) =>
        value is not null && value.Length <= max && (allowEmpty || !string.IsNullOrWhiteSpace(value)) && !value.Any(char.IsControl);
}

internal sealed record MediaEntry(Guid Id, string Key, string Name, string RelativePath, string Album, string MimeType,
    long CapturedAt, long ModifiedAt, long Size, string Sha256, long VerifiedAt, string State, long BackedUpAt,
    Guid? AssetId = null, Guid? LocationId = null, string? LocationName = null, Guid? FolderId = null, long? DeletedAt = null);

[SupportedOSPlatform("windows")]
internal sealed class MediaBackups
{
    private readonly LocalDatabase db;
    private readonly SemaphoreSlim reconciliation = new(1);

    public MediaBackups(LocalDatabase db, StorageDestination destinations, UserFolders folders, ThumbnailCache thumbnails)
    {
        this.db = db;
        Destinations = destinations;
        Folders = folders;
        Thumbnails = thumbnails;
    }

    public StorageDestination Destinations { get; }
    public UserFolders Folders { get; }
    public ThumbnailCache Thumbnails { get; }

    public IReadOnlyList<BackupHistoryItem> Recent() => db.Read(conn =>
    {
        var list = new List<BackupHistoryItem>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT a.name, a.size, r.backed_up_at, f.display_name, l.display_name, l.location_id
            FROM media_replicas r
            JOIN media_assets a ON a.asset_id = r.asset_id
            JOIN user_folders f ON f.folder_id = a.folder_id
            JOIN storage_locations l ON l.location_id = r.location_id
            WHERE r.state NOT IN ('deleted', 'deleting')
            ORDER BY r.backed_up_at DESC
            LIMIT 10;
            """;
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new BackupHistoryItem(
                reader.GetString(0),
                reader.GetInt64(1),
                reader.GetInt64(2),
                reader.GetString(3),
                reader.GetString(4),
                LocalDatabase.ReadGuid(reader, 5)));
        }
        return list;
    });

    public IResult History(Guid folderId) => db.Read(conn =>
    {
        var entries = new List<object>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT r.replica_id, a.source_key, a.name, a.relative_path, a.album, a.mime_type,
                   a.captured_at, a.modified_at, a.size, a.sha256, r.verified_at, r.state, r.backed_up_at,
                   r.location_id, l.display_name, a.folder_id
            FROM media_replicas r
            JOIN media_assets a ON a.asset_id = r.asset_id
            JOIN storage_locations l ON l.location_id = r.location_id
            WHERE a.folder_id = $folder AND r.state NOT IN ('deleted', 'deleting')
            ORDER BY r.backed_up_at DESC
            LIMIT 50;
            """;
        cmd.Parameters.AddWithValue("$folder", folderId.ToString("D"));
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            entries.Add(new
            {
                id = LocalDatabase.ReadGuid(reader, 0),
                key = reader.GetString(1),
                name = reader.GetString(2),
                relativePath = reader.GetString(3),
                album = reader.GetString(4),
                mimeType = reader.GetString(5),
                capturedAt = reader.GetInt64(6),
                modifiedAt = reader.GetInt64(7),
                size = reader.GetInt64(8),
                sha256 = reader.GetString(9),
                verifiedAt = reader.GetInt64(10),
                state = reader.GetString(11),
                backedUpAt = reader.GetInt64(12),
                locationId = LocalDatabase.ReadGuid(reader, 13),
                locationName = reader.GetString(14),
                folderId = LocalDatabase.ReadGuid(reader, 15)
            });
        }
        return Results.Ok(new { entries });
    });

    public IResult Status(Guid folderId)
    {
        var (storage, _) = Destinations.Current();
        var healthMap = Destinations.CurrentHealthMap();
        return db.Read(conn =>
        {
            long verified = 0;
            long missing = 0;
            long? lastBackupAt = null;
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = """
                    SELECT r.state, r.backed_up_at
                    FROM media_replicas r
                    JOIN media_assets a ON a.asset_id = r.asset_id
                    WHERE a.folder_id = $folder AND r.location_id = $loc AND r.state NOT IN ('deleted', 'deleting');
                    """;
                cmd.Parameters.AddWithValue("$folder", folderId.ToString("D"));
                cmd.Parameters.AddWithValue("$loc", storage.Id.ToString("D"));
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    var state = reader.GetString(0);
                    if (state == "verified") verified++;
                    else if (state == "missing") missing++;
                    var ts = reader.GetInt64(1);
                    if (lastBackupAt is null || ts > lastBackupAt.Value) lastBackupAt = ts;
                }
            }

            long offline = 0;
            var assetAvail = new Dictionary<Guid, (bool HasAvail, bool HasOffline)>();
            using (var offCmd = conn.CreateCommand())
            {
                offCmd.CommandText = """
                    SELECT r.asset_id, r.location_id
                    FROM media_replicas r
                    JOIN media_assets a ON a.asset_id = r.asset_id
                    WHERE a.folder_id = $folder AND r.state = 'verified';
                    """;
                offCmd.Parameters.AddWithValue("$folder", folderId.ToString("D"));
                using var reader = offCmd.ExecuteReader();
                while (reader.Read())
                {
                    var assetId = LocalDatabase.ReadGuid(reader, 0);
                    var locId = LocalDatabase.ReadGuid(reader, 1);
                    var h = healthMap.TryGetValue(locId, out var found) ? found : LocationHealth.Disconnected;
                    assetAvail.TryGetValue(assetId, out var flags);
                    if (h == LocationHealth.Available) flags.HasAvail = true;
                    else flags.HasOffline = true;
                    assetAvail[assetId] = flags;
                }
            }
            foreach (var flags in assetAvail.Values)
            {
                if (!flags.HasAvail && flags.HasOffline)
                    offline++;
            }

            return Results.Ok(new
            {
                destinationId = storage.Id,
                storage.Available,
                storage.Health,
                verified,
                missing,
                offline,
                lastBackupAt
            });
        });
    }

    public async Task<IResult> Manifest(Guid folderId, long after, int limit, bool includeMissing, bool reconcile,
        CancellationToken cancellationToken, Guid? locationIdFilter = null, bool includeOffline = false, bool includeDeleted = true,
        bool allowCached = false)
    {
        if (after < 0 || limit is < 1 or > 1000)
            return Problem(400, "Use a nonnegative revision and a page size between 1 and 1000.");

        if (includeOffline)
        {
            var healthMap = Destinations.CurrentHealthMap();
            return db.Read(conn =>
            {
                var list = new List<object>();
                using var cmd = conn.CreateCommand();
                var locClause = locationIdFilter is { } lid ? "AND r.location_id = $loc" : "";
                var stateClause = includeMissing
                    ? (includeDeleted ? "AND r.state <> 'deleting'" : "AND r.state NOT IN ('deleted', 'deleting')")
                    : "AND r.state = 'verified'";
                cmd.CommandText = $"""
                    SELECT r.replica_id, a.source_key, a.name, a.relative_path, a.album, a.mime_type,
                           a.captured_at, a.modified_at, a.size, a.sha256, r.verified_at, r.state, r.backed_up_at,
                           r.revision, r.location_id, l.display_name, a.folder_id, a.asset_id, r.deleted_at
                    FROM media_replicas r
                    JOIN media_assets a ON a.asset_id = r.asset_id
                    JOIN storage_locations l ON l.location_id = r.location_id
                    WHERE a.folder_id = $folder AND r.revision > $after {locClause} {stateClause}
                    ORDER BY r.revision ASC
                    LIMIT $take;
                    """;
                cmd.Parameters.AddWithValue("$folder", folderId.ToString("D"));
                cmd.Parameters.AddWithValue("$after", after);
                if (locationIdFilter is { } lf)
                    cmd.Parameters.AddWithValue("$loc", lf.ToString("D"));
                cmd.Parameters.AddWithValue("$take", limit + 1);
                long lastRev = after;
                var totalRead = 0;
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    totalRead++;
                    if (totalRead > limit)
                        break;
                    var locId = LocalDatabase.ReadGuid(reader, 14);
                    var h = healthMap.TryGetValue(locId, out var found) ? found : LocationHealth.Disconnected;
                    lastRev = reader.GetInt64(13);
                    list.Add(new
                    {
                        id = LocalDatabase.ReadGuid(reader, 0),
                        key = reader.GetString(1),
                        name = reader.GetString(2),
                        relativePath = reader.GetString(3),
                        album = reader.GetString(4),
                        mimeType = reader.GetString(5),
                        capturedAt = reader.GetInt64(6),
                        modifiedAt = reader.GetInt64(7),
                        size = reader.GetInt64(8),
                        sha256 = reader.GetString(9),
                        verifiedAt = reader.GetInt64(10),
                        state = reader.GetString(11),
                        backedUpAt = reader.GetInt64(12),
                        locationId = locId,
                        locationName = reader.GetString(15),
                        locationHealth = h.ToWire(),
                        folderId = LocalDatabase.ReadGuid(reader, 16),
                        assetId = LocalDatabase.ReadGuid(reader, 17),
                        deletedAt = LocalDatabase.ReadNullableInt64(reader, 18)
                    });
                }
                return Results.Ok(new
                {
                    destinationId = locationIdFilter ?? Destinations.Current().Storage.Id,
                    available = true,
                    nextRevision = list.Count > 0 ? lastRev : after,
                    hasMore = totalRead > limit,
                    entries = list
                });
            });
        }

        Guid targetLocId;
        string? root;
        if (locationIdFilter is { } explicitLoc)
        {
            var (info, resolvedRoot) = Destinations.ResolveLocation(explicitLoc);
            targetLocId = explicitLoc;
            root = info?.Health == LocationHealth.Available ? resolvedRoot : null;
        }
        else
        {
            var (storage, currentRoot) = Destinations.Current();
            targetLocId = storage.Id;
            root = storage.Available ? currentRoot : null;
        }

        var available = root is not null && (!reconcile || await Reconcile(folderId, targetLocId, root, cancellationToken));
        // Reinstalled apps can recover the last verified index for an unplugged
        // drive. This never changes availability or authorizes an original read.
        if (!available && !allowCached)
            return Results.Ok(new { destinationId = targetLocId, available = false, nextRevision = after, hasMore = false, entries = Array.Empty<MediaEntry>() });

        return db.Read(conn =>
        {
            var page = new List<(MediaEntry Entry, long Revision)>();
            using var cmd = conn.CreateCommand();
            var stateClause = includeMissing
                ? (includeDeleted ? "AND r.state <> 'deleting'" : "AND r.state NOT IN ('deleted', 'deleting')")
                : "AND r.state = 'verified'";
            cmd.CommandText = $"""
                SELECT r.replica_id, a.source_key, a.name, a.relative_path, a.album, a.mime_type,
                       a.captured_at, a.modified_at, a.size, a.sha256, r.verified_at, r.state, r.backed_up_at,
                       r.revision, a.asset_id, r.location_id, l.display_name, a.folder_id, r.deleted_at
                FROM media_replicas r
                JOIN media_assets a ON a.asset_id = r.asset_id
                JOIN storage_locations l ON l.location_id = r.location_id
                WHERE a.folder_id = $folder AND r.location_id = $loc AND r.revision > $after {stateClause}
                ORDER BY r.revision ASC
                LIMIT $take;
                """;
            cmd.Parameters.AddWithValue("$folder", folderId.ToString("D"));
            cmd.Parameters.AddWithValue("$loc", targetLocId.ToString("D"));
            cmd.Parameters.AddWithValue("$after", after);
            cmd.Parameters.AddWithValue("$take", limit + 1);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                page.Add((new MediaEntry(
                    LocalDatabase.ReadGuid(reader, 0),
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.GetString(3),
                    reader.GetString(4),
                    reader.GetString(5),
                    reader.GetInt64(6),
                    reader.GetInt64(7),
                    reader.GetInt64(8),
                    reader.GetString(9),
                    reader.GetInt64(10),
                    reader.GetString(11),
                    reader.GetInt64(12),
                    LocalDatabase.ReadGuid(reader, 14),
                    LocalDatabase.ReadGuid(reader, 15),
                    reader.GetString(16),
                    LocalDatabase.ReadGuid(reader, 17),
                    LocalDatabase.ReadNullableInt64(reader, 18)), reader.GetInt64(13)));
            }
            var hasMore = page.Count > limit;
            var result = page.Take(limit).ToArray();
            return Results.Ok(new
            {
                destinationId = targetLocId,
                available,
                metadataOnly = !available,
                nextRevision = result.Length > 0 ? result[^1].Revision : after,
                hasMore,
                entries = result.Select(x => x.Entry).ToArray()
            });
        });
    }

    public async Task<(string FilePath, Guid PrimaryReplicaId)?> FindDuplicate(Guid folderId, Guid locationId, string root,
        long size, string sha256, CancellationToken cancellationToken)
    {
        var candidates = db.Read(conn =>
        {
            var list = new List<ReplicaCheckRow>();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT r.replica_id, r.file_path, a.size, a.sha256, r.write_stamp, r.state, r.revision, r.shared_from_replica_id
                FROM media_replicas r
                JOIN media_assets a ON a.asset_id = r.asset_id
                WHERE a.folder_id = $folder AND r.location_id = $loc AND a.size = $size AND a.sha256 = $sha AND r.state = 'verified';
                """;
            cmd.Parameters.AddWithValue("$folder", folderId.ToString("D"));
            cmd.Parameters.AddWithValue("$loc", locationId.ToString("D"));
            cmd.Parameters.AddWithValue("$size", size);
            cmd.Parameters.AddWithValue("$sha", sha256);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                list.Add(new ReplicaCheckRow(
                    LocalDatabase.ReadGuid(reader, 0),
                    reader.GetString(1),
                    reader.GetInt64(2),
                    reader.GetString(3),
                    reader.GetInt64(4),
                    reader.GetString(5),
                    reader.GetInt64(6),
                    LocalDatabase.ReadNullableGuid(reader, 7)));
            }
            return list;
        });

        foreach (var item in candidates)
        {
            if (await CheckFile(root, item.FilePath, item.Size, item.Sha256, item.WriteStamp, rehash: true, cancellationToken) is not null)
                return (item.FilePath, item.SharedFromReplicaId ?? item.ReplicaId);
        }
        return null;
    }

    public BackupHistoryItem? Record(Guid ownerDeviceId, Guid folderId, Guid id, MediaSource source, string path,
        long size, string sha256, string root, Guid? sharedFromReplicaId)
    {
        var file = new FileInfo(StorageDestination.FilePath(root, path));
        if (file.Length != size)
            throw new IOException("The verified backup file has changed size.");

        var folder = Folders.GetFolder(folderId) ?? throw new IOException("The target folder no longer exists.");
        var locationName = Destinations.GetLocationInfo(source.DestinationId)?.DisplayName;
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        var inserted = db.Write((conn, tx) =>
        {
            using var exists = conn.CreateCommand();
            exists.Transaction = tx;
            exists.CommandText = "SELECT COUNT(*) FROM media_replicas WHERE replica_id = $id;";
            exists.Parameters.AddWithValue("$id", id.ToString("D"));
            if (Convert.ToInt32(exists.ExecuteScalar()) > 0)
                return false;

            var revision = LocalDatabase.NextRevision(conn, tx);
            using (var assetCmd = conn.CreateCommand())
            {
                assetCmd.Transaction = tx;
                assetCmd.CommandText = """
                    INSERT INTO media_assets(asset_id, profile_id, folder_id, origin_device_id, source_key,
                        name, relative_path, album, mime_type, size, sha256, captured_at, modified_at,
                        width, height, duration_ms, thumb_rel_path, created_at)
                    VALUES ($id, $profile, $folder, $origin, $key, $name, $rel, $album, $mime,
                        $size, $sha, $captured, $modified, NULL, NULL, NULL, NULL, $now);
                    """;
                assetCmd.Parameters.AddWithValue("$id", id.ToString("D"));
                assetCmd.Parameters.AddWithValue("$profile", folder.ProfileId.ToString("D"));
                assetCmd.Parameters.AddWithValue("$folder", folder.FolderId.ToString("D"));
                assetCmd.Parameters.AddWithValue("$origin", ownerDeviceId.ToString("D"));
                assetCmd.Parameters.AddWithValue("$key", source.Key);
                assetCmd.Parameters.AddWithValue("$name", source.Name);
                assetCmd.Parameters.AddWithValue("$rel", source.RelativePath);
                assetCmd.Parameters.AddWithValue("$album", source.Album);
                assetCmd.Parameters.AddWithValue("$mime", source.MimeType);
                assetCmd.Parameters.AddWithValue("$size", size);
                assetCmd.Parameters.AddWithValue("$sha", sha256);
                assetCmd.Parameters.AddWithValue("$captured", source.CapturedAt);
                assetCmd.Parameters.AddWithValue("$modified", source.ModifiedAt);
                assetCmd.Parameters.AddWithValue("$now", now);
                assetCmd.ExecuteNonQuery();
            }

            using (var repCmd = conn.CreateCommand())
            {
                repCmd.Transaction = tx;
                repCmd.CommandText = """
                    INSERT INTO media_replicas(replica_id, asset_id, location_id, file_path, write_stamp,
                        state, backed_up_at, verified_at, revision, shared_from_replica_id)
                    VALUES ($rid, $aid, $loc, $path, $stamp, 'verified', $now, $now, $rev, $shared);
                    """;
                repCmd.Parameters.AddWithValue("$rid", id.ToString("D"));
                repCmd.Parameters.AddWithValue("$aid", id.ToString("D"));
                repCmd.Parameters.AddWithValue("$loc", source.DestinationId.ToString("D"));
                repCmd.Parameters.AddWithValue("$path", path);
                repCmd.Parameters.AddWithValue("$stamp", file.LastWriteTimeUtc.Ticks);
                repCmd.Parameters.AddWithValue("$now", now);
                repCmd.Parameters.AddWithValue("$rev", revision);
                repCmd.Parameters.AddWithValue("$shared", LocalDatabase.DbValue(sharedFromReplicaId?.ToString("D")));
                repCmd.ExecuteNonQuery();
            }
            return true;
        });

        return inserted ? new BackupHistoryItem(source.Name, size, now, folder.DisplayName, locationName, source.DestinationId) : null;
    }

    public BackupHistoryItem? RecordReplica(Guid assetId, Guid replicaId, Guid locationId, string relativeFilePath,
        long expectedSize, string root, Guid? sharedFromReplicaId)
    {
        var file = new FileInfo(StorageDestination.FilePath(root, relativeFilePath));
        if (file.Length != expectedSize)
            throw new IOException("The copied backup file has changed size.");

        var locationName = Destinations.GetLocationInfo(locationId)?.DisplayName;
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        string? assetName = null;
        string? folderName = null;

        var inserted = db.Write((conn, tx) =>
        {
            string? existingState = null;
            using (var existing = conn.CreateCommand())
            {
                existing.Transaction = tx;
                existing.CommandText = "SELECT state FROM media_replicas WHERE asset_id = $aid AND location_id = $loc;";
                existing.Parameters.AddWithValue("$aid", assetId.ToString("D"));
                existing.Parameters.AddWithValue("$loc", locationId.ToString("D"));
                existingState = existing.ExecuteScalar() as string;
            }
            if (existingState is not null && existingState != "deleted")
                return false;

            using (var info = conn.CreateCommand())
            {
                info.Transaction = tx;
                info.CommandText = """
                    SELECT a.name, f.display_name
                    FROM media_assets a
                    JOIN user_folders f ON f.folder_id = a.folder_id
                    WHERE a.asset_id = $aid;
                    """;
                info.Parameters.AddWithValue("$aid", assetId.ToString("D"));
                using var reader = info.ExecuteReader();
                if (!reader.Read())
                    throw new IOException("Media asset was not found for replica registration.");
                assetName = reader.GetString(0);
                folderName = reader.GetString(1);
            }

            var revision = LocalDatabase.NextRevision(conn, tx);
            using var repCmd = conn.CreateCommand();
            repCmd.Transaction = tx;
            if (existingState == "deleted")
            {
                repCmd.CommandText = """
                    UPDATE media_replicas
                    SET replica_id = $rid, file_path = $path, write_stamp = $stamp, state = 'verified',
                        backed_up_at = $now, verified_at = $now, revision = $rev,
                        shared_from_replica_id = $shared, deleted_at = NULL, previous_state = NULL
                    WHERE asset_id = $aid AND location_id = $loc;
                    """;
            }
            else
            {
                repCmd.CommandText = """
                    INSERT INTO media_replicas(replica_id, asset_id, location_id, file_path, write_stamp,
                        state, backed_up_at, verified_at, revision, shared_from_replica_id, deleted_at, previous_state)
                    VALUES ($rid, $aid, $loc, $path, $stamp, 'verified', $now, $now, $rev, $shared, NULL, NULL);
                    """;
            }
            repCmd.Parameters.AddWithValue("$rid", replicaId.ToString("D"));
            repCmd.Parameters.AddWithValue("$aid", assetId.ToString("D"));
            repCmd.Parameters.AddWithValue("$loc", locationId.ToString("D"));
            repCmd.Parameters.AddWithValue("$path", relativeFilePath);
            repCmd.Parameters.AddWithValue("$stamp", file.LastWriteTimeUtc.Ticks);
            repCmd.Parameters.AddWithValue("$now", now);
            repCmd.Parameters.AddWithValue("$rev", revision);
            repCmd.Parameters.AddWithValue("$shared", LocalDatabase.DbValue(sharedFromReplicaId?.ToString("D")));
            repCmd.ExecuteNonQuery();
            return true;
        });

        return inserted ? new BackupHistoryItem(assetName!, expectedSize, now, folderName, locationName, locationId) : null;
    }

    public async Task<IResult> Verify(Guid folderId, Guid id, Guid destinationId, CancellationToken cancellationToken)
    {
        var (info, root) = Destinations.ResolveLocation(destinationId);
        if (root is null || info?.Health != LocationHealth.Available)
            return Problem(503, "The backup destination is unavailable.");
        var item = FindReplica(folderId, id, destinationId);
        if (item is null)
            return Problem(404, "Backup media was not found.");
        try
        {
            var stamp = await CheckFile(root, item.FilePath, item.Size, item.Sha256, item.WriteStamp, rehash: true, cancellationToken);
            if (!StillMounted(destinationId, root))
                return Problem(503, "The backup destination is unavailable.");
            var updated = UpdateReplicaState(item, stamp, verifiedNow: true);
            return stamp is not null && updated.State == "verified"
                ? Results.Ok(ToMediaEntry(updated))
                : Problem(409, "The backup file is missing or its integrity check failed.");
        }
        catch (IOException) { return Problem(503, "The backup file could not be read."); }
        catch (UnauthorizedAccessException) { return Problem(503, "The backup file could not be read."); }
    }

    public IResult Download(Guid folderId, Guid id, bool attachment)
    {
        var active = Destinations.Current();
        var candidates = FindReplicasForDownload(folderId, id, active.Storage.Id);
        if (candidates.Count == 0)
        {
            if (active.Root is null)
                return Problem(503, "The backup destination is unavailable.");
            return Problem(404, "Verified backup media was not found.");
        }

        ReplicaVerifyRow? chosen = null;
        string? chosenRoot = null;
        var sawUnavailable = false;
        var sawMismatch = false;
        var sawMissing = false;
        foreach (var candidate in candidates.Where(c => c.State == "verified"))
        {
            var (locInfo, root) = candidate.LocationId == active.Storage.Id
                ? (null, active.Root)
                : Destinations.ResolveLocation(candidate.LocationId);
            if (root is null || (locInfo is not null && locInfo.Health != LocationHealth.Available))
            {
                sawUnavailable = true;
                continue;
            }
            try
            {
                var path = ReadablePath(root, candidate.FilePath, candidate.Size, candidate.WriteStamp);
                if (path is null)
                {
                    var fullPath = StorageDestination.FilePath(root, candidate.FilePath);
                    if (!File.Exists(fullPath) && StillMounted(candidate.LocationId, root))
                    {
                        UpdateReplicaState(candidate, stamp: null, verifiedNow: false);
                        sawMissing = true;
                    }
                    else
                    {
                        sawMismatch = true;
                    }
                    continue;
                }
                chosen = candidate;
                chosenRoot = path;
                break;
            }
            catch (IOException) { sawUnavailable = true; }
            catch (UnauthorizedAccessException) { sawUnavailable = true; }
        }

        if (chosen is not null && chosenRoot is not null)
        {
            try
            {
                var stream = Open(chosenRoot);
                return Results.File(stream, chosen.MimeType, attachment ? chosen.Name : null,
                    enableRangeProcessing: true, entityTag: new EntityTagHeaderValue($"\"{chosen.Sha256}\""));
            }
            catch (IOException) { return Problem(503, "The backup file could not be read."); }
            catch (UnauthorizedAccessException) { return Problem(503, "The backup file could not be read."); }
        }

        if (sawUnavailable)
            return Problem(503, "The backup destination is unavailable.");
        if (sawMismatch)
            return Problem(409, "The backup file needs to be verified again.");
        if (sawMissing)
            return Problem(404, "The backup file is missing from the connected storage location.");
        return Problem(404, "Verified backup media was not found.");
    }

    public async Task<IResult> Thumbnail(Guid folderId, Guid id,
        Func<string, CancellationToken, Task<BackupThumbnail?>>? provider, CancellationToken cancellationToken)
    {
        var item = FindAnyReplicaForFolder(folderId, id);
        if (item is null)
            return Problem(404, "No thumbnail is available for this media.");

        // Serve cached thumbnail even when all external storage locations are disconnected.
        if (Thumbnails.TryGet(item.Sha256) is { } cached)
            return Results.File(cached.Bytes, cached.ContentType,
                entityTag: new EntityTagHeaderValue($"\"{item.Sha256}-thumbnail\""));

        if (provider is null)
            return Problem(404, "No thumbnail is available for this media.");

        var livePath = ResolveReadableLivePath(item.AssetId);
        if (livePath is null)
            return Problem(503, "The backup destination is unavailable.");

        try
        {
            var thumbnail = await provider(livePath, cancellationToken);
            if (thumbnail is null)
                return Problem(404, "No thumbnail is available for this media.");
            var rel = Thumbnails.Save(item.Sha256, thumbnail);
            if (rel is not null)
                SaveThumbnailPath(item.Sha256, rel);
            return Results.File(thumbnail.Bytes, thumbnail.ContentType,
                entityTag: new EntityTagHeaderValue($"\"{item.Sha256}-thumbnail\""));
        }
        catch (IOException) { return Problem(503, "The backup file could not be read."); }
        catch (UnauthorizedAccessException) { return Problem(503, "The backup file could not be read."); }
    }

    public IResult AssetLocations(Guid folderId, Guid id)
    {
        var replicas = db.Read(conn =>
        {
            Guid? assetId = null;
            using (var find = conn.CreateCommand())
            {
                find.CommandText = """
                    SELECT a.asset_id FROM media_assets a
                    JOIN media_replicas r ON r.asset_id = a.asset_id
                    WHERE a.folder_id = $folder AND (a.asset_id = $id OR r.replica_id = $id)
                      AND r.state NOT IN ('deleted', 'deleting')
                    LIMIT 1;
                    """;
                find.Parameters.AddWithValue("$folder", folderId.ToString("D"));
                find.Parameters.AddWithValue("$id", id.ToString("D"));
                assetId = find.ExecuteScalar() is string s ? Guid.Parse(s) : null;
            }
            if (assetId is null)
                return (Guid?)null;
            return assetId;
        });

        if (replicas is null)
            return Problem(404, "Media record was not found.");

        var health = Destinations.CurrentHealthMap();
        var list = LoadReplicasForAssets([replicas.Value], health);
        return Results.Ok(new
        {
            assetId = replicas.Value,
            locations = list.Select(r => new
            {
                replicaId = r.ReplicaId,
                locationId = r.LocationId,
                locationName = r.LocationName,
                lastMountPath = r.LastMountPath,
                volumeLabel = r.VolumeLabel,
                locationHealth = r.LocationHealth.ToWire(),
                state = r.State,
                backedUpAt = r.BackedUpAt,
                verifiedAt = r.VerifiedAt
            }).ToArray()
        });
    }

    public GalleryPage QueryGallery(GalleryQuery query)
    {
        var health = Destinations.CurrentHealthMap();
        var offset = Math.Max(0, query.Offset);
        var limit = Math.Clamp(query.Limit, 1, 500);

        return db.Read(conn =>
        {
            var filters = new List<string>();
            using var cmd = conn.CreateCommand();
            if (query.ProfileId is { } pid)
            {
                filters.Add("a.profile_id = $pid");
                cmd.Parameters.AddWithValue("$pid", pid.ToString("D"));
            }
            if (query.FolderId is { } fid)
            {
                filters.Add("a.folder_id = $fid");
                cmd.Parameters.AddWithValue("$fid", fid.ToString("D"));
            }
            if (!string.IsNullOrWhiteSpace(query.Album))
            {
                filters.Add("a.album = $album");
                cmd.Parameters.AddWithValue("$album", query.Album);
            }
            if (query.MediaType == "image")
                filters.Add("a.mime_type LIKE 'image/%'");
            else if (query.MediaType == "video")
                filters.Add("a.mime_type LIKE 'video/%'");
            if (!string.IsNullOrWhiteSpace(query.Search))
            {
                filters.Add("(a.name LIKE $search ESCAPE '\\' OR a.album LIKE $search ESCAPE '\\')");
                var escaped = query.Search.Trim().Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");
                cmd.Parameters.AddWithValue("$search", $"%{escaped}%");
            }
            if (query.LocationId is { } lid)
            {
                filters.Add("EXISTS (SELECT 1 FROM media_replicas rf WHERE rf.asset_id = a.asset_id AND rf.location_id = $lid AND rf.state NOT IN ('deleted', 'deleting'))");
                cmd.Parameters.AddWithValue("$lid", lid.ToString("D"));
            }

            var where = filters.Count == 0 ? "" : "WHERE " + string.Join(" AND ", filters);
            cmd.CommandText = $"""
                SELECT a.asset_id, a.profile_id, p.display_name, a.folder_id, f.display_name,
                       a.origin_device_id, d.name, a.name, a.relative_path, a.album, a.mime_type,
                       a.size, a.sha256, a.captured_at, a.modified_at, a.thumb_rel_path
                FROM media_assets a
                JOIN user_profiles p ON p.profile_id = a.profile_id
                JOIN user_folders f ON f.folder_id = a.folder_id
                LEFT JOIN paired_devices d ON d.device_id = a.origin_device_id
                {where}
                ORDER BY a.captured_at DESC, a.created_at DESC;
                """;

            var rawAssets = new List<RawAssetRow>();
            using (var reader = cmd.ExecuteReader())
            {
                while (reader.Read())
                {
                    rawAssets.Add(new RawAssetRow(
                        LocalDatabase.ReadGuid(reader, 0),
                        LocalDatabase.ReadGuid(reader, 1),
                        reader.GetString(2),
                        LocalDatabase.ReadGuid(reader, 3),
                        reader.GetString(4),
                        LocalDatabase.ReadNullableGuid(reader, 5),
                        LocalDatabase.ReadNullableString(reader, 6),
                        reader.GetString(7),
                        reader.GetString(8),
                        reader.GetString(9),
                        reader.GetString(10),
                        reader.GetInt64(11),
                        reader.GetString(12),
                        reader.GetInt64(13),
                        reader.GetInt64(14),
                        LocalDatabase.ReadNullableString(reader, 15)));
                }
            }

            var replicaMap = LoadReplicaMap(conn, rawAssets.Select(a => a.AssetId).ToArray(), health);
            long totalAssets = 0, availAssets = 0, offlineAssets = 0, missingAssets = 0, totalBytes = 0;
            var matched = new List<GalleryItemView>();
            foreach (var asset in rawAssets)
            {
                var reps = replicaMap.TryGetValue(asset.AssetId, out var rlist) ? rlist : [];
                if (reps.Count == 0)
                    continue;
                var computed = ComputeStatus(reps);
                totalAssets++;
                totalBytes += asset.Size;
                if (computed == "available") availAssets++;
                else if (computed == "offline") offlineAssets++;
                else missingAssets++;

                if (query.Availability is not ("all" or "") && computed != query.Availability)
                    continue;

                var primaryReplica = reps.FirstOrDefault(r => r.State == "verified" && r.LocationHealth == LocationHealth.Available)
                    ?? reps.FirstOrDefault(r => r.State == "verified")
                    ?? reps.FirstOrDefault();

                matched.Add(new GalleryItemView(
                    asset.AssetId,
                    primaryReplica?.ReplicaId ?? asset.AssetId,
                    asset.ProfileId,
                    asset.ProfileName,
                    asset.FolderId,
                    asset.FolderName,
                    asset.OriginDeviceId,
                    asset.OriginDeviceName,
                    asset.Name,
                    asset.RelativePath,
                    asset.Album,
                    asset.MimeType,
                    asset.Size,
                    asset.Sha256,
                    asset.CapturedAt,
                    asset.ModifiedAt,
                    asset.ThumbRelPath is not null || Thumbnails.Exists(asset.Sha256),
                    computed,
                    reps));
            }

            var page = matched.Skip(offset).Take(limit).ToArray();
            return new GalleryPage(page, matched.Count, offset, limit,
                new GallerySummary(totalAssets, availAssets, offlineAssets, missingAssets, totalBytes));
        });
    }

    public GalleryItemView? GetAssetDetail(Guid assetId)
    {
        var health = Destinations.CurrentHealthMap();
        return db.Read(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT a.asset_id, a.profile_id, p.display_name, a.folder_id, f.display_name,
                       a.origin_device_id, d.name, a.name, a.relative_path, a.album, a.mime_type,
                       a.size, a.sha256, a.captured_at, a.modified_at, a.thumb_rel_path
                FROM media_assets a
                JOIN user_profiles p ON p.profile_id = a.profile_id
                JOIN user_folders f ON f.folder_id = a.folder_id
                LEFT JOIN paired_devices d ON d.device_id = a.origin_device_id
                WHERE a.asset_id = $aid;
                """;
            cmd.Parameters.AddWithValue("$aid", assetId.ToString("D"));
            using var reader = cmd.ExecuteReader();
            if (!reader.Read())
                return null;
            var asset = new RawAssetRow(
                LocalDatabase.ReadGuid(reader, 0),
                LocalDatabase.ReadGuid(reader, 1),
                reader.GetString(2),
                LocalDatabase.ReadGuid(reader, 3),
                reader.GetString(4),
                LocalDatabase.ReadNullableGuid(reader, 5),
                LocalDatabase.ReadNullableString(reader, 6),
                reader.GetString(7),
                reader.GetString(8),
                reader.GetString(9),
                reader.GetString(10),
                reader.GetInt64(11),
                reader.GetString(12),
                reader.GetInt64(13),
                reader.GetInt64(14),
                LocalDatabase.ReadNullableString(reader, 15));
            var reps = LoadReplicasForAssets([asset.AssetId], health);
            if (reps.Count == 0)
                return null;
            var primary = reps.FirstOrDefault(r => r.State == "verified" && r.LocationHealth == LocationHealth.Available)
                ?? reps.FirstOrDefault(r => r.State == "verified")
                ?? reps.FirstOrDefault();
            return new GalleryItemView(
                asset.AssetId,
                primary?.ReplicaId ?? asset.AssetId,
                asset.ProfileId,
                asset.ProfileName,
                asset.FolderId,
                asset.FolderName,
                asset.OriginDeviceId,
                asset.OriginDeviceName,
                asset.Name,
                asset.RelativePath,
                asset.Album,
                asset.MimeType,
                asset.Size,
                asset.Sha256,
                asset.CapturedAt,
                asset.ModifiedAt,
                asset.ThumbRelPath is not null || Thumbnails.Exists(asset.Sha256),
                ComputeStatus(reps),
                reps);
        });
    }

    public IReadOnlyList<string> ListAlbums(Guid? profileId = null, Guid? folderId = null) => db.Read(conn =>
    {
        var list = new List<string>();
        using var cmd = conn.CreateCommand();
        var filters = new List<string>
        {
            "EXISTS (SELECT 1 FROM media_replicas r WHERE r.asset_id = media_assets.asset_id AND r.state NOT IN ('deleted', 'deleting'))"
        };
        if (profileId is { } pid)
        {
            filters.Add("profile_id = $pid");
            cmd.Parameters.AddWithValue("$pid", pid.ToString("D"));
        }
        if (folderId is { } fid)
        {
            filters.Add("folder_id = $fid");
            cmd.Parameters.AddWithValue("$fid", fid.ToString("D"));
        }
        var where = "WHERE " + string.Join(" AND ", filters);
        cmd.CommandText = $"SELECT DISTINCT album FROM media_assets {where} ORDER BY album COLLATE NOCASE ASC;";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            list.Add(reader.GetString(0));
        return list;
    });

    public async Task<BackupThumbnail?> GetAssetThumbnailAsync(Guid assetId,
        Func<string, CancellationToken, Task<BackupThumbnail?>>? provider, CancellationToken cancellationToken)
    {
        var sha = db.Read(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT sha256 FROM media_assets WHERE asset_id = $id;";
            cmd.Parameters.AddWithValue("$id", assetId.ToString("D"));
            return cmd.ExecuteScalar() as string;
        });
        if (sha is null)
            return null;

        if (Thumbnails.TryGet(sha) is { } cached)
            return cached;

        if (provider is null)
            return null;

        var livePath = ResolveReadableLivePath(assetId);
        if (livePath is null)
            return null;

        try
        {
            var generated = await provider(livePath, cancellationToken);
            if (generated is null)
                return null;
            var rel = Thumbnails.Save(sha, generated);
            if (rel is not null)
                SaveThumbnailPath(sha, rel);
            return generated;
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    public string? GetLiveFilePath(Guid replicaId)
    {
        var row = db.Read(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT r.location_id, r.file_path, a.size, r.write_stamp, r.state
                FROM media_replicas r
                JOIN media_assets a ON a.asset_id = r.asset_id
                WHERE r.replica_id = $id;
                """;
            cmd.Parameters.AddWithValue("$id", replicaId.ToString("D"));
            using var reader = cmd.ExecuteReader();
            return reader.Read()
                ? ((Guid LocationId, string FilePath, long Size, long WriteStamp, string State)?)(
                    LocalDatabase.ReadGuid(reader, 0), reader.GetString(1),
                    reader.GetInt64(2), reader.GetInt64(3), reader.GetString(4))
                : null;
        });
        if (row is null || row.Value.State != "verified")
            return null;
        var (info, root) = Destinations.ResolveLocation(row.Value.LocationId);
        if (root is null || info?.Health != LocationHealth.Available)
            return null;
        try
        {
            return ReadablePath(root, row.Value.FilePath, row.Value.Size, row.Value.WriteStamp);
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    public async Task<(bool Ok, string Message, ReplicaInfo? Updated)> VerifyReplicaNowAsync(Guid replicaId,
        CancellationToken cancellationToken)
    {
        var row = db.Read(conn => LoadSingleReplicaForVerify(conn, replicaId));
        if (row is null || row.State is "deleted" or "deleting")
            return (false, "Backup record not found.", null);
        var (info, root) = Destinations.ResolveLocation(row.LocationId);
        if (root is null || info?.Health != LocationHealth.Available)
            return (false, $"Storage location is {info?.Health.ToDisplayLabel().ToLowerInvariant() ?? "unavailable"}.", null);
        try
        {
            var stamp = await CheckFile(root, row.FilePath, row.Size, row.Sha256, row.WriteStamp, rehash: true, cancellationToken);
            if (!StillMounted(row.LocationId, root))
                return (false, "Storage location disconnected during verification.", null);
            UpdateReplicaState(row, stamp, verifiedNow: true);
            var health = Destinations.CurrentHealthMap();
            var updated = LoadReplicasForAssets([row.AssetId], health).FirstOrDefault(r => r.ReplicaId == replicaId);
            return stamp is not null
                ? (true, "SHA-256 verified successfully.", updated)
                : (false, "File is missing or failed SHA-256 verification.", updated);
        }
        catch (IOException ex) { return (false, $"Could not read file: {ex.Message}", null); }
        catch (UnauthorizedAccessException ex) { return (false, $"Access denied: {ex.Message}", null); }
    }

    public async Task WarmThumbnailAsync(Guid assetId, string livePath, string sha256,
        Func<string, CancellationToken, Task<BackupThumbnail?>>? provider, CancellationToken cancellationToken)
    {
        if (provider is null || Thumbnails.Exists(sha256))
            return;
        try
        {
            var thumb = await provider(livePath, cancellationToken);
            if (thumb is null)
                return;
            var rel = Thumbnails.Save(sha256, thumb);
            if (rel is not null)
                SaveThumbnailPath(sha256, rel);
        }
        catch { }
    }

    internal string? ResolveReadableLivePath(Guid assetId, bool forIndex = false)
    {
        var candidates = db.Read(conn =>
        {
            var list = new List<(Guid LocationId, string FilePath, long Size, long WriteStamp)>();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT r.location_id, r.file_path, a.size, r.write_stamp
                FROM media_replicas r
                JOIN media_assets a ON a.asset_id = r.asset_id
                WHERE r.asset_id = $aid AND r.state = 'verified';
                """;
            cmd.Parameters.AddWithValue("$aid", assetId.ToString("D"));
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                list.Add((LocalDatabase.ReadGuid(reader, 0), reader.GetString(1), reader.GetInt64(2), reader.GetInt64(3)));
            return list;
        });
        foreach (var c in candidates)
        {
            var root = forIndex ? Destinations.ResolveIndexRoot(c.LocationId) : Destinations.ResolveLocation(c.LocationId).Root;
            if (root is null)
                continue;
            try
            {
                if (ReadablePath(root, c.FilePath, c.Size, c.WriteStamp) is { } validPath)
                    return validPath;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return null;
    }

    private async Task<bool> Reconcile(Guid folderId, Guid locationId, string root, CancellationToken cancellationToken)
    {
        await reconciliation.WaitAsync(cancellationToken);
        try
        {
            var items = db.Read(conn =>
            {
                var list = new List<ReplicaVerifyRow>();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    SELECT r.replica_id, r.asset_id, r.location_id, a.source_key, a.name, a.relative_path,
                           a.album, a.mime_type, a.captured_at, a.modified_at, a.size, a.sha256,
                           r.file_path, r.write_stamp, r.state, r.backed_up_at, r.verified_at, r.revision
                    FROM media_replicas r
                    JOIN media_assets a ON a.asset_id = r.asset_id
                    WHERE a.folder_id = $folder AND r.location_id = $loc AND r.state NOT IN ('deleted', 'deleting');
                    """;
                cmd.Parameters.AddWithValue("$folder", folderId.ToString("D"));
                cmd.Parameters.AddWithValue("$loc", locationId.ToString("D"));
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                    list.Add(ReadVerifyRow(reader));
                return list;
            });

            var changes = new List<(ReplicaVerifyRow Item, long? Stamp)>();
            var observed = new Dictionary<(string Path, long Size, string Digest, long Stamp, bool Rehash), long?>();
            foreach (var item in items)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var rehash = item.State != "verified";
                var key = (item.FilePath, item.Size, item.Sha256, item.WriteStamp, rehash);
                if (!observed.TryGetValue(key, out var stamp))
                {
                    stamp = await CheckFile(root, item.FilePath, item.Size, item.Sha256, item.WriteStamp, rehash, cancellationToken);
                    observed.Add(key, stamp);
                }
                if (stamp is null ? item.State != "missing" : item.State != "verified" || item.WriteStamp != stamp.Value)
                    changes.Add((item, stamp));
            }

            if (!StillMounted(locationId, root))
                return false;

            if (changes.Count > 0)
            {
                db.Write((conn, tx) =>
                {
                    foreach (var (item, stamp) in changes)
                        UpdateReplicaStateInTransaction(conn, tx, item, stamp, verifiedNow: false);
                });
            }
            return true;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
        finally { reconciliation.Release(); }
    }

    private bool StillMounted(Guid locationId, string root)
    {
        var (info, active) = Destinations.ResolveLocation(locationId);
        return info?.Health == LocationHealth.Available && active is not null &&
            root.Equals(active, StringComparison.OrdinalIgnoreCase);
    }

    private ReplicaVerifyRow? FindReplica(Guid folderId, Guid replicaId, Guid locationId) => db.Read(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT r.replica_id, r.asset_id, r.location_id, a.source_key, a.name, a.relative_path,
                   a.album, a.mime_type, a.captured_at, a.modified_at, a.size, a.sha256,
                   r.file_path, r.write_stamp, r.state, r.backed_up_at, r.verified_at, r.revision
            FROM media_replicas r
            JOIN media_assets a ON a.asset_id = r.asset_id
            WHERE r.replica_id = $id AND a.folder_id = $folder AND r.location_id = $loc AND r.state NOT IN ('deleted', 'deleting');
            """;
        cmd.Parameters.AddWithValue("$id", replicaId.ToString("D"));
        cmd.Parameters.AddWithValue("$folder", folderId.ToString("D"));
        cmd.Parameters.AddWithValue("$loc", locationId.ToString("D"));
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? ReadVerifyRow(reader) : null;
    });

    private List<ReplicaVerifyRow> FindReplicasForDownload(Guid folderId, Guid id, Guid preferredLocationId) => db.Read(conn =>
    {
        var list = new List<ReplicaVerifyRow>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT r.replica_id, r.asset_id, r.location_id, a.source_key, a.name, a.relative_path,
                   a.album, a.mime_type, a.captured_at, a.modified_at, a.size, a.sha256,
                   r.file_path, r.write_stamp, r.state, r.backed_up_at, r.verified_at, r.revision
            FROM media_replicas r
            JOIN media_assets a ON a.asset_id = r.asset_id
            WHERE a.folder_id = $folder AND (r.replica_id = $id OR r.asset_id = $id)
            ORDER BY CASE WHEN r.state = 'verified' THEN 0 ELSE 1 END,
                     CASE WHEN r.location_id = $pref THEN 0 ELSE 1 END;
            """;
        cmd.Parameters.AddWithValue("$folder", folderId.ToString("D"));
        cmd.Parameters.AddWithValue("$id", id.ToString("D"));
        cmd.Parameters.AddWithValue("$pref", preferredLocationId.ToString("D"));
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            list.Add(ReadVerifyRow(reader));
        return list;
    });

    private ReplicaVerifyRow? FindAnyReplicaForFolder(Guid folderId, Guid id) => db.Read(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT r.replica_id, r.asset_id, r.location_id, a.source_key, a.name, a.relative_path,
                   a.album, a.mime_type, a.captured_at, a.modified_at, a.size, a.sha256,
                   r.file_path, r.write_stamp, r.state, r.backed_up_at, r.verified_at, r.revision
            FROM media_replicas r
            JOIN media_assets a ON a.asset_id = r.asset_id
            WHERE a.folder_id = $folder AND (r.replica_id = $id OR r.asset_id = $id) AND r.state NOT IN ('deleted', 'deleting')
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$folder", folderId.ToString("D"));
        cmd.Parameters.AddWithValue("$id", id.ToString("D"));
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? ReadVerifyRow(reader) : null;
    });

    private static ReplicaVerifyRow? LoadSingleReplicaForVerify(SqliteConnection conn, Guid replicaId)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT r.replica_id, r.asset_id, r.location_id, a.source_key, a.name, a.relative_path,
                   a.album, a.mime_type, a.captured_at, a.modified_at, a.size, a.sha256,
                   r.file_path, r.write_stamp, r.state, r.backed_up_at, r.verified_at, r.revision
            FROM media_replicas r
            JOIN media_assets a ON a.asset_id = r.asset_id
            WHERE r.replica_id = $id;
            """;
        cmd.Parameters.AddWithValue("$id", replicaId.ToString("D"));
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? ReadVerifyRow(reader) : null;
    }

    private ReplicaVerifyRow UpdateReplicaState(ReplicaVerifyRow previous, long? stamp, bool verifiedNow) =>
        db.Write((conn, tx) => UpdateReplicaStateInTransaction(conn, tx, previous, stamp, verifiedNow));

    private static ReplicaVerifyRow UpdateReplicaStateInTransaction(SqliteConnection conn, SqliteTransaction tx,
        ReplicaVerifyRow previous, long? stamp, bool verifiedNow)
    {
        var current = LoadSingleReplicaForVerify(conn, previous.ReplicaId);
        if (current is null)
            return previous;
        var nextState = stamp is null ? "missing" : "verified";
        var nextVerifiedAt = verifiedNow && stamp is not null
            ? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            : current.VerifiedAt;
        var nextStamp = stamp ?? current.WriteStamp;

        if (current.State == nextState && current.VerifiedAt == nextVerifiedAt && current.WriteStamp == nextStamp)
            return current;

        var revision = LocalDatabase.NextRevision(conn, tx);
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            UPDATE media_replicas
            SET state = $state, verified_at = $verified, write_stamp = $stamp, revision = $rev
            WHERE replica_id = $id;
            """;
        cmd.Parameters.AddWithValue("$state", nextState);
        cmd.Parameters.AddWithValue("$verified", nextVerifiedAt);
        cmd.Parameters.AddWithValue("$stamp", nextStamp);
        cmd.Parameters.AddWithValue("$rev", revision);
        cmd.Parameters.AddWithValue("$id", current.ReplicaId.ToString("D"));
        cmd.ExecuteNonQuery();

        return current with { State = nextState, VerifiedAt = nextVerifiedAt, WriteStamp = nextStamp, Revision = revision };
    }

    private void SaveThumbnailPath(string sha256, string relPath)
    {
        db.Write((conn, tx) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "UPDATE media_assets SET thumb_rel_path = $rel WHERE sha256 = $sha;";
            cmd.Parameters.AddWithValue("$rel", relPath);
            cmd.Parameters.AddWithValue("$sha", sha256);
            cmd.ExecuteNonQuery();
        });
    }

    private List<ReplicaInfo> LoadReplicasForAssets(IReadOnlyList<Guid> assetIds,
        IReadOnlyDictionary<Guid, LocationHealth> health) => db.Read(conn =>
    {
        var map = LoadReplicaMap(conn, assetIds, health);
        return assetIds.SelectMany(id => map.TryGetValue(id, out var list) ? list : []).ToList();
    });

    private static Dictionary<Guid, List<ReplicaInfo>> LoadReplicaMap(SqliteConnection conn,
        IReadOnlyList<Guid> assetIds, IReadOnlyDictionary<Guid, LocationHealth> health)
    {
        var map = new Dictionary<Guid, List<ReplicaInfo>>();
        if (assetIds.Count == 0)
            return map;

        // Load in chunks to avoid SQLite parameter count limits on very large libraries.
        for (var i = 0; i < assetIds.Count; i += 400)
        {
            var chunk = assetIds.Skip(i).Take(400).ToArray();
            using var cmd = conn.CreateCommand();
            var placeholders = string.Join(",", chunk.Select((_, idx) => $"$p{idx}"));
            for (var idx = 0; idx < chunk.Length; idx++)
                cmd.Parameters.AddWithValue($"$p{idx}", chunk[idx].ToString("D"));
            cmd.CommandText = $"""
                SELECT r.replica_id, r.asset_id, r.location_id, l.display_name, l.last_mount_path, l.volume_label,
                       r.file_path, r.state, r.backed_up_at, r.verified_at, r.shared_from_replica_id
                FROM media_replicas r
                JOIN storage_locations l ON l.location_id = r.location_id
                WHERE r.asset_id IN ({placeholders}) AND r.state NOT IN ('deleted', 'deleting')
                ORDER BY r.backed_up_at ASC;
                """;
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var aid = LocalDatabase.ReadGuid(reader, 1);
                var locId = LocalDatabase.ReadGuid(reader, 2);
                var h = health.TryGetValue(locId, out var found) ? found : LocationHealth.Disconnected;
                if (!map.TryGetValue(aid, out var list))
                    map[aid] = list = [];
                list.Add(new ReplicaInfo(
                    LocalDatabase.ReadGuid(reader, 0),
                    aid,
                    locId,
                    reader.GetString(3),
                    LocalDatabase.ReadNullableString(reader, 4),
                    LocalDatabase.ReadNullableString(reader, 5),
                    h,
                    reader.GetString(6),
                    reader.GetString(7),
                    reader.GetInt64(8),
                    reader.GetInt64(9),
                    LocalDatabase.ReadNullableGuid(reader, 10)));
            }
        }
        return map;
    }

    private static string ComputeStatus(IReadOnlyList<ReplicaInfo> replicas)
    {
        if (replicas.Any(r => r.State == "verified" && r.LocationHealth == LocationHealth.Available))
            return "available";
        if (replicas.Any(r => r.State == "verified"))
            return "offline";
        return "missing";
    }

    private static async Task<long?> CheckFile(string root, string filePath, long expectedSize, string expectedSha256,
        long expectedWriteStamp, bool rehash, CancellationToken cancellationToken)
    {
        try
        {
            var path = StorageDestination.FilePath(root, filePath);
            if ((File.GetAttributes(path) & FileAttributes.Directory) != 0)
                return null;
            var file = new FileInfo(path);
            if (file.Length != expectedSize)
                return null;
            var stamp = file.LastWriteTimeUtc.Ticks;
            if (!rehash && stamp == expectedWriteStamp)
                return stamp;
            await using var stream = Open(path);
            var digest = await SHA256.HashDataAsync(stream, cancellationToken);
            return Convert.ToHexStringLower(digest) == expectedSha256 ? stamp : null;
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    public static string PlanPath(string root, string diskFolderName, Guid id, MediaSource source, bool groupByDate) =>
        PlanPath(root, diskFolderName, id, source.Album, source.Name, source.CapturedAt, source.ModifiedAt, groupByDate);

    public static string PlanPath(string root, string diskFolderName, Guid id, string album, string fileName,
        long capturedAt, long modifiedAt, bool groupByDate)
    {
        var parent = Path.Combine("PocketDrive", "Backups", SafeName(diskFolderName), SafeName(album));
        if (groupByDate)
        {
            var stamp = DateTimeOffset.FromUnixTimeMilliseconds(capturedAt > 0 ? capturedAt : modifiedAt);
            parent = Path.Combine(parent, stamp.ToString("yyyy", CultureInfo.InvariantCulture),
                stamp.ToString("MM", CultureInfo.InvariantCulture));
        }
        var name = SafeName(fileName);
        var path = Path.Combine(parent, name);
        var destination = StorageDestination.FilePath(root, path);
        if (!Path.Exists(destination))
            return path;
        return Path.Combine(parent, Path.GetFileNameWithoutExtension(name) + " (" + id.ToString("N") + ")" + Path.GetExtension(name));
    }

    private static string SafeName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var clean = string.Concat(name.EnumerateRunes().Take(100).Select(rune =>
            rune.IsBmp && invalid.Contains((char)rune.Value) ? "_" : rune.ToString())).Trim(' ', '.');
        var stem = clean.Split('.')[0].TrimEnd().ToUpperInvariant();
        if (stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
            stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) && "0123456789¹²³".Contains(stem[3]))
            clean = "_" + clean;
        return clean.Length == 0 ? "Media" : clean;
    }

    private static FileStream Open(string path) => new(path, FileMode.Open, FileAccess.Read, FileShare.Read,
        128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);

    private static string? ReadablePath(string root, string filePath, long expectedSize, long expectedStamp)
    {
        var file = new FileInfo(StorageDestination.FilePath(root, filePath));
        return file.Exists && file.Length == expectedSize && file.LastWriteTimeUtc.Ticks == expectedStamp
            ? file.FullName : null;
    }

    private static MediaEntry ToMediaEntry(ReplicaVerifyRow row) => new(
        row.ReplicaId, row.Key, row.Name, row.RelativePath, row.Album, row.MimeType,
        row.CapturedAt, row.ModifiedAt, row.Size, row.Sha256, row.VerifiedAt, row.State, row.BackedUpAt);

    private static ReplicaVerifyRow ReadVerifyRow(SqliteDataReader reader) => new(
        LocalDatabase.ReadGuid(reader, 0),
        LocalDatabase.ReadGuid(reader, 1),
        LocalDatabase.ReadGuid(reader, 2),
        reader.GetString(3),
        reader.GetString(4),
        reader.GetString(5),
        reader.GetString(6),
        reader.GetString(7),
        reader.GetInt64(8),
        reader.GetInt64(9),
        reader.GetInt64(10),
        reader.GetString(11),
        reader.GetString(12),
        reader.GetInt64(13),
        reader.GetString(14),
        reader.GetInt64(15),
        reader.GetInt64(16),
        reader.GetInt64(17));

    private static IResult Problem(int code, string message) => Results.Problem(statusCode: code, title: message);

    public void RecoverInterruptedDeletes()
    {
        var stuck = db.Read(conn =>
        {
            var list = new List<(Guid ReplicaId, Guid AssetId, Guid LocationId, string FilePath, string? PreviousState, string Sha256)>();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT r.replica_id, r.asset_id, r.location_id, r.file_path, r.previous_state, a.sha256
                FROM media_replicas r
                JOIN media_assets a ON a.asset_id = r.asset_id
                WHERE r.state = 'deleting';
                """;
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                list.Add((
                    LocalDatabase.ReadGuid(reader, 0),
                    LocalDatabase.ReadGuid(reader, 1),
                    LocalDatabase.ReadGuid(reader, 2),
                    reader.GetString(3),
                    LocalDatabase.ReadNullableString(reader, 4),
                    reader.GetString(5)));
            }
            return list;
        });

        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        foreach (var item in stuck)
        {
            var (info, root) = Destinations.ResolveLocation(item.LocationId);
            if (root is null || info?.Health != LocationHealth.Available)
                continue;
            bool exists;
            try
            {
                exists = File.Exists(StorageDestination.FilePath(root, item.FilePath));
            }
            catch (IOException) { continue; }
            catch (UnauthorizedAccessException) { continue; }

            var shaStillReferenced = db.Write((conn, tx) =>
            {
                var rev = LocalDatabase.NextRevision(conn, tx);
                if (!exists)
                {
                    RepointSharedSiblings(conn, tx, item.LocationId, item.FilePath, item.ReplicaId);
                    using var cmd = conn.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText = """
                        UPDATE media_replicas
                        SET state = 'deleted', deleted_at = $now, previous_state = NULL, revision = $rev
                        WHERE replica_id = $rid AND state = 'deleting';
                        """;
                    cmd.Parameters.AddWithValue("$now", now);
                    cmd.Parameters.AddWithValue("$rev", rev);
                    cmd.Parameters.AddWithValue("$rid", item.ReplicaId.ToString("D"));
                    cmd.ExecuteNonQuery();
                    return HasNonDeletedReplicaForSha(conn, tx, item.Sha256);
                }

                var restored = item.PreviousState is "verified" or "missing" ? item.PreviousState : "missing";
                using var revert = conn.CreateCommand();
                revert.Transaction = tx;
                revert.CommandText = """
                    UPDATE media_replicas
                    SET state = $state, previous_state = NULL, revision = $rev
                    WHERE replica_id = $rid AND state = 'deleting';
                    """;
                revert.Parameters.AddWithValue("$state", restored);
                revert.Parameters.AddWithValue("$rev", rev);
                revert.Parameters.AddWithValue("$rid", item.ReplicaId.ToString("D"));
                revert.ExecuteNonQuery();
                return true;
            });

            if (!exists && !shaStillReferenced)
                Thumbnails.Delete(item.Sha256);
        }
    }

    public async Task<BackupDeleteResponse> DeleteReplicasAsync(Guid folderId, IReadOnlyList<BackupDeleteTarget> targets,
        CancellationToken cancellationToken)
    {
        var results = new List<BackupDeleteItemResult>(targets.Count);
        int deleted = 0, unavailable = 0, conflict = 0, notFound = 0, failed = 0;
        var seen = new HashSet<(Guid ReplicaId, Guid LocationId)>();

        foreach (var target in targets)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!seen.Add((target.ReplicaId, target.LocationId)))
                continue;

            var itemResult = await DeleteSingleReplicaAsync(folderId, target.ReplicaId, target.LocationId, cancellationToken);
            results.Add(itemResult);
            switch (itemResult.Status)
            {
                case "deleted":
                case "already_deleted":
                    deleted++;
                    break;
                case "unavailable":
                    unavailable++;
                    break;
                case "conflict":
                    conflict++;
                    break;
                case "not_found":
                    notFound++;
                    break;
                default:
                    failed++;
                    break;
            }
        }

        return new BackupDeleteResponse(deleted, unavailable, conflict, notFound, failed, results);
    }

    private async Task<BackupDeleteItemResult> DeleteSingleReplicaAsync(Guid folderId, Guid replicaId, Guid locationId,
        CancellationToken cancellationToken)
    {
        await reconciliation.WaitAsync(cancellationToken);
        var switchGate = Destinations.SwitchGate;
        switchGate.EnterReadLock();
        try
        {
            var lookup = db.Read(conn =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    SELECT r.replica_id, r.asset_id, r.location_id, r.file_path, r.state, a.sha256, a.name, l.display_name
                    FROM media_replicas r
                    JOIN media_assets a ON a.asset_id = r.asset_id
                    JOIN storage_locations l ON l.location_id = r.location_id
                    WHERE r.replica_id = $rid AND r.location_id = $lid AND a.folder_id = $folder;
                    """;
                cmd.Parameters.AddWithValue("$rid", replicaId.ToString("D"));
                cmd.Parameters.AddWithValue("$lid", locationId.ToString("D"));
                cmd.Parameters.AddWithValue("$folder", folderId.ToString("D"));
                using var reader = cmd.ExecuteReader();
                if (!reader.Read())
                    return null;
                return new DeleteLookupRow(
                    LocalDatabase.ReadGuid(reader, 0),
                    LocalDatabase.ReadGuid(reader, 1),
                    LocalDatabase.ReadGuid(reader, 2),
                    reader.GetString(3),
                    reader.GetString(4),
                    reader.GetString(5),
                    reader.GetString(6),
                    reader.GetString(7));
            });

            if (lookup is null)
            {
                return new BackupDeleteItemResult(replicaId, null, locationId, "not_found",
                    false, false, false, 0, "Backup copy was not found in this device folder.");
            }

            if (lookup.State == "deleted")
            {
                var remainingExisting = CountRemainingNonDeletedReplicas(lookup.AssetId, excludeReplicaId: replicaId);
                return new BackupDeleteItemResult(replicaId, lookup.AssetId, locationId, "already_deleted",
                    false, false, true, remainingExisting, $"Backup copy of {lookup.AssetName} was already deleted from {lookup.LocationName}.");
            }

            var (locInfo, root) = Destinations.ResolveLocation(locationId);
            if (root is null || locInfo?.Health != LocationHealth.Available)
            {
                var label = locInfo?.Health.ToDisplayLabel().ToLowerInvariant() ?? "unavailable";
                return new BackupDeleteItemResult(replicaId, lookup.AssetId, locationId, "unavailable",
                    false, false, false, CountRemainingNonDeletedReplicas(lookup.AssetId, excludeReplicaId: null),
                    $"Backup storage '{lookup.LocationName}' is {label}. Connect the drive and try again.");
            }

            var hasActiveCopy = db.Read(conn =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    SELECT COUNT(*) FROM copy_jobs
                    WHERE asset_id = $aid
                      AND (target_location_id = $lid OR source_location_id = $lid)
                      AND state IN ('copying', 'verifying');
                    """;
                cmd.Parameters.AddWithValue("$aid", lookup.AssetId.ToString("D"));
                cmd.Parameters.AddWithValue("$lid", locationId.ToString("D"));
                return Convert.ToInt32(cmd.ExecuteScalar()) > 0;
            });
            if (hasActiveCopy)
            {
                return new BackupDeleteItemResult(replicaId, lookup.AssetId, locationId, "conflict",
                    false, false, false, CountRemainingNonDeletedReplicas(lookup.AssetId, excludeReplicaId: null),
                    $"A copy operation is currently using {lookup.AssetName} on {lookup.LocationName}. Wait for it to finish or cancel it first.");
            }

            var prevState = lookup.State == "deleting" ? "missing" : lookup.State;
            var markedDeleting = db.Write((conn, tx) =>
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    UPDATE media_replicas
                    SET state = 'deleting', previous_state = $prev
                    WHERE replica_id = $rid AND state = $current;
                    """;
                cmd.Parameters.AddWithValue("$prev", prevState);
                cmd.Parameters.AddWithValue("$rid", replicaId.ToString("D"));
                cmd.Parameters.AddWithValue("$current", lookup.State);
                return cmd.ExecuteNonQuery() > 0;
            });
            if (!markedDeleting)
            {
                return new BackupDeleteItemResult(replicaId, lookup.AssetId, locationId, "conflict",
                    false, false, false, CountRemainingNonDeletedReplicas(lookup.AssetId, excludeReplicaId: null),
                    $"Backup copy of {lookup.AssetName} changed concurrently. Refresh and try again.");
            }

            var sharedSiblingExists = db.Read(conn =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    SELECT COUNT(*) FROM media_replicas
                    WHERE location_id = $lid AND LOWER(file_path) = LOWER($path)
                      AND replica_id <> $rid AND state NOT IN ('deleted', 'deleting');
                    """;
                cmd.Parameters.AddWithValue("$lid", locationId.ToString("D"));
                cmd.Parameters.AddWithValue("$path", lookup.FilePath);
                cmd.Parameters.AddWithValue("$rid", replicaId.ToString("D"));
                return Convert.ToInt32(cmd.ExecuteScalar()) > 0;
            });

            var fileRemoved = false;
            var alreadyAbsent = false;
            if (!sharedSiblingExists)
            {
                string fullPath;
                try
                {
                    fullPath = StorageDestination.FilePath(root, lookup.FilePath);
                }
                catch (IOException ex)
                {
                    RevertDeletingState(replicaId, prevState);
                    return new BackupDeleteItemResult(replicaId, lookup.AssetId, locationId, "failed",
                        false, false, false, CountRemainingNonDeletedReplicas(lookup.AssetId, excludeReplicaId: null),
                        $"Unsafe backup path prevented deletion: {ex.Message}");
                }

                if (!StillMounted(locationId, root))
                {
                    RevertDeletingState(replicaId, prevState);
                    return new BackupDeleteItemResult(replicaId, lookup.AssetId, locationId, "unavailable",
                        false, false, false, CountRemainingNonDeletedReplicas(lookup.AssetId, excludeReplicaId: null),
                        $"Backup storage '{lookup.LocationName}' disconnected before deletion.");
                }

                try
                {
                    if (File.Exists(fullPath))
                    {
                        File.Delete(fullPath);
                        fileRemoved = true;
                        PruneEmptyBackupDirectories(root, fullPath);
                    }
                    else
                    {
                        alreadyAbsent = true;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    RevertDeletingState(replicaId, prevState);
                    return new BackupDeleteItemResult(replicaId, lookup.AssetId, locationId, "failed",
                        false, false, false, CountRemainingNonDeletedReplicas(lookup.AssetId, excludeReplicaId: null),
                        $"Could not delete {lookup.AssetName} from {lookup.LocationName}: {ex.Message}");
                }
            }

            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var (pendingCopyIds, remainingReplicas, shaStillReferenced) = db.Write((conn, tx) =>
            {
                if (sharedSiblingExists)
                    RepointSharedSiblings(conn, tx, locationId, lookup.FilePath, replicaId);

                var rev = LocalDatabase.NextRevision(conn, tx);
                using (var cmd = conn.CreateCommand())
                {
                    cmd.Transaction = tx;
                    cmd.CommandText = """
                        UPDATE media_replicas
                        SET state = 'deleted', deleted_at = $now, previous_state = NULL, revision = $rev
                        WHERE replica_id = $rid;
                        """;
                    cmd.Parameters.AddWithValue("$now", now);
                    cmd.Parameters.AddWithValue("$rev", rev);
                    cmd.Parameters.AddWithValue("$rid", replicaId.ToString("D"));
                    cmd.ExecuteNonQuery();
                }

                var canceledJobs = new List<Guid>();
                using (var findJobs = conn.CreateCommand())
                {
                    findJobs.Transaction = tx;
                    findJobs.CommandText = """
                        SELECT job_id FROM copy_jobs
                        WHERE asset_id = $aid AND target_location_id = $lid
                          AND state IN ('queued', 'paused', 'waiting_for_source', 'failed', 'complete');
                        """;
                    findJobs.Parameters.AddWithValue("$aid", lookup.AssetId.ToString("D"));
                    findJobs.Parameters.AddWithValue("$lid", locationId.ToString("D"));
                    using var r = findJobs.ExecuteReader();
                    while (r.Read())
                        canceledJobs.Add(LocalDatabase.ReadGuid(r, 0));
                }
                if (canceledJobs.Count > 0)
                {
                    using var cancelCmd = conn.CreateCommand();
                    cancelCmd.Transaction = tx;
                    cancelCmd.CommandText = """
                        UPDATE copy_jobs
                        SET state = 'canceled', bytes_copied = 0, error = NULL,
                            target_final_path = NULL, target_replica_id = NULL,
                            skipped_duplicate = 0, updated_at = $now
                        WHERE asset_id = $aid AND target_location_id = $lid
                          AND state IN ('queued', 'paused', 'waiting_for_source', 'failed', 'complete');
                        """;
                    cancelCmd.Parameters.AddWithValue("$now", now);
                    cancelCmd.Parameters.AddWithValue("$aid", lookup.AssetId.ToString("D"));
                    cancelCmd.Parameters.AddWithValue("$lid", locationId.ToString("D"));
                    cancelCmd.ExecuteNonQuery();
                }

                using var rem = conn.CreateCommand();
                rem.Transaction = tx;
                rem.CommandText = """
                    SELECT COUNT(*) FROM media_replicas
                    WHERE asset_id = $aid AND state NOT IN ('deleted', 'deleting');
                    """;
                rem.Parameters.AddWithValue("$aid", lookup.AssetId.ToString("D"));
                var remaining = Convert.ToInt32(rem.ExecuteScalar());

                var shaReferenced = HasNonDeletedReplicaForSha(conn, tx, lookup.Sha256);
                return (canceledJobs, remaining, shaReferenced);
            });

            foreach (var jobId in pendingCopyIds)
            {
                try
                {
                    var part = StorageDestination.FilePath(root, Path.Combine("PocketDrive", "Metadata", "Copies", jobId.ToString("N") + ".part"));
                    if (File.Exists(part))
                        File.Delete(part);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }

            if (!shaStillReferenced)
                Thumbnails.Delete(lookup.Sha256);

            var message = sharedSiblingExists
                ? $"Removed backup record for {lookup.AssetName} from {lookup.LocationName}. The physical file was kept because another backup shares it."
                : alreadyAbsent
                    ? $"Removed missing backup record for {lookup.AssetName} from {lookup.LocationName}."
                    : $"Deleted backup copy of {lookup.AssetName} from {lookup.LocationName}.";

            return new BackupDeleteItemResult(replicaId, lookup.AssetId, locationId, "deleted",
                fileRemoved, sharedSiblingExists, alreadyAbsent, remainingReplicas, message);
        }
        finally
        {
            switchGate.ExitReadLock();
            reconciliation.Release();
        }
    }

    private void RevertDeletingState(Guid replicaId, string previousState)
    {
        db.Write((conn, tx) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                UPDATE media_replicas
                SET state = $prev, previous_state = NULL
                WHERE replica_id = $rid AND state = 'deleting';
                """;
            cmd.Parameters.AddWithValue("$prev", previousState);
            cmd.Parameters.AddWithValue("$rid", replicaId.ToString("D"));
            cmd.ExecuteNonQuery();
        });
    }

    private int CountRemainingNonDeletedReplicas(Guid assetId, Guid? excludeReplicaId) => db.Read(conn =>
    {
        using var cmd = conn.CreateCommand();
        var exclude = excludeReplicaId is not null ? "AND replica_id <> $exclude" : "";
        cmd.CommandText = $"""
            SELECT COUNT(*) FROM media_replicas
            WHERE asset_id = $aid AND state NOT IN ('deleted', 'deleting') {exclude};
            """;
        cmd.Parameters.AddWithValue("$aid", assetId.ToString("D"));
        if (excludeReplicaId is { } ex)
            cmd.Parameters.AddWithValue("$exclude", ex.ToString("D"));
        return Convert.ToInt32(cmd.ExecuteScalar());
    });

    private static bool HasNonDeletedReplicaForSha(SqliteConnection conn, SqliteTransaction tx, string sha256)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT COUNT(*) FROM media_replicas r
            JOIN media_assets a ON a.asset_id = r.asset_id
            WHERE a.sha256 = $sha AND r.state NOT IN ('deleted', 'deleting');
            """;
        cmd.Parameters.AddWithValue("$sha", sha256);
        return Convert.ToInt32(cmd.ExecuteScalar()) > 0;
    }

    private static void RepointSharedSiblings(SqliteConnection conn, SqliteTransaction tx, Guid locationId, string filePath, Guid deletedReplicaId)
    {
        Guid? survivingPrimary = null;
        using (var find = conn.CreateCommand())
        {
            find.Transaction = tx;
            find.CommandText = """
                SELECT replica_id FROM media_replicas
                WHERE location_id = $lid AND LOWER(file_path) = LOWER($path)
                  AND replica_id <> $rid AND state NOT IN ('deleted', 'deleting')
                ORDER BY backed_up_at ASC
                LIMIT 1;
                """;
            find.Parameters.AddWithValue("$lid", locationId.ToString("D"));
            find.Parameters.AddWithValue("$path", filePath);
            find.Parameters.AddWithValue("$rid", deletedReplicaId.ToString("D"));
            if (find.ExecuteScalar() is string s)
                survivingPrimary = Guid.Parse(s);
        }
        if (survivingPrimary is null)
            return;

        using (var promote = conn.CreateCommand())
        {
            promote.Transaction = tx;
            promote.CommandText = """
                UPDATE media_replicas SET shared_from_replica_id = NULL
                WHERE replica_id = $primary AND shared_from_replica_id = $deleted;
                """;
            promote.Parameters.AddWithValue("$primary", survivingPrimary.Value.ToString("D"));
            promote.Parameters.AddWithValue("$deleted", deletedReplicaId.ToString("D"));
            promote.ExecuteNonQuery();
        }
        using (var repoint = conn.CreateCommand())
        {
            repoint.Transaction = tx;
            repoint.CommandText = """
                UPDATE media_replicas SET shared_from_replica_id = $primary
                WHERE location_id = $lid AND shared_from_replica_id = $deleted AND replica_id <> $primary;
                """;
            repoint.Parameters.AddWithValue("$primary", survivingPrimary.Value.ToString("D"));
            repoint.Parameters.AddWithValue("$lid", locationId.ToString("D"));
            repoint.Parameters.AddWithValue("$deleted", deletedReplicaId.ToString("D"));
            repoint.ExecuteNonQuery();
        }
    }

    private static void PruneEmptyBackupDirectories(string root, string deletedFullPath)
    {
        var backupsBoundary = Path.GetFullPath(Path.Combine(root, "PocketDrive", "Backups"));
        var dir = Path.GetDirectoryName(deletedFullPath);
        while (dir is not null &&
               dir.StartsWith(backupsBoundary + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                if (Directory.EnumerateFileSystemEntries(dir).Any())
                    break;
                Directory.Delete(dir);
                dir = Path.GetDirectoryName(dir);
            }
            catch (IOException) { break; }
            catch (UnauthorizedAccessException) { break; }
        }
    }

    private sealed record DeleteLookupRow(Guid ReplicaId, Guid AssetId, Guid LocationId, string FilePath,
        string State, string Sha256, string AssetName, string LocationName);

    private sealed record ReplicaCheckRow(Guid ReplicaId, string FilePath, long Size, string Sha256, long WriteStamp,
        string State, long Revision, Guid? SharedFromReplicaId);

    private sealed record ReplicaVerifyRow(Guid ReplicaId, Guid AssetId, Guid LocationId, string Key, string Name,
        string RelativePath, string Album, string MimeType, long CapturedAt, long ModifiedAt, long Size, string Sha256,
        string FilePath, long WriteStamp, string State, long BackedUpAt, long VerifiedAt, long Revision);

    private sealed record RawAssetRow(Guid AssetId, Guid ProfileId, string ProfileName, Guid FolderId, string FolderName,
        Guid? OriginDeviceId, string? OriginDeviceName, string Name, string RelativePath, string Album,
        string MimeType, long Size, string Sha256, long CapturedAt, long ModifiedAt, string? ThumbRelPath);
}
