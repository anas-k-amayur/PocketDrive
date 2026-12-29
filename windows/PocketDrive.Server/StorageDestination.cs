using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Data.Sqlite;

namespace PocketDrive.Server;

[SupportedOSPlatform("windows")]
internal sealed class StorageDestination : IDisposable
{
    private readonly LocalState state;
    private readonly LocalDatabase db;
    private readonly Guid serverId;
    private readonly ReaderWriterLockSlim switchGate = new(LockRecursionPolicy.NoRecursion);

    public StorageDestination(LocalState state, LocalDatabase db, Guid serverId)
    {
        this.state = state;
        this.db = db;
        this.serverId = serverId;
    }

    public ReaderWriterLockSlim SwitchGate => switchGate;

    public StorageLocationInfo Configure(string folder, string? displayName = null)
    {
        var (fullPath, mount, volumeGuid, relative, kind, volumeLabel, volumeSerial, filesystem) = InspectFolder(folder);
        var defaultName = string.IsNullOrWhiteSpace(displayName)
            ? relative == "." ? (!string.IsNullOrWhiteSpace(volumeLabel) ? volumeLabel : "Disk root")
                : Path.GetFileName(Path.TrimEndingDirectorySeparator(fullPath))
            : displayName.Trim();
        var (existingMarkerStatus, existingMarker) = DestinationMarker.Read(fullPath);

        switchGate.EnterWriteLock();
        try
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var rows = LoadRawLocations();

            // 1. Match by valid on-disk marker on the same volume (auto-relinks moved folder on same disk).
            RawLocation? match = null;
            if (existingMarkerStatus == MarkerReadStatus.Valid && existingMarker is not null)
            {
                match = rows.FirstOrDefault(r =>
                    r.Id == existingMarker.DestinationId &&
                    r.VolumeGuid.Equals(volumeGuid, StringComparison.OrdinalIgnoreCase) &&
                    (r.MarkerPending || r.MarkerId == existingMarker.MarkerId));
            }

            // 2. Otherwise match by exact (volumeGuid, relativePath).
            match ??= rows.FirstOrDefault(r =>
                r.VolumeGuid.Equals(volumeGuid, StringComparison.OrdinalIgnoreCase) &&
                r.RelativePath.Equals(relative, StringComparison.OrdinalIgnoreCase));

            if (match is not null && !match.MarkerPending)
            {
                if (existingMarkerStatus != MarkerReadStatus.Valid ||
                    existingMarker is null ||
                    existingMarker.DestinationId != match.Id ||
                    existingMarker.MarkerId != match.MarkerId)
                {
                    throw new IOException(
                        "This folder matches a registered backup location, but its disk verification marker is missing or does not match. Use Relink to confirm.");
                }
            }

            var locationId = match?.Id ?? Guid.NewGuid();
            var markerId = match?.MarkerId ?? Guid.NewGuid();
            var finalName = match is not null && string.IsNullOrWhiteSpace(displayName) ? match.DisplayName : defaultName;

            var markerData = new DestinationMarkerData(
                DestinationMarker.CurrentSchemaVersion,
                locationId,
                markerId,
                serverId,
                finalName,
                match?.CreatedAt ?? now);
            DestinationMarker.Write(fullPath, markerData);

            long? capacity = null;
            long? free = null;
            if (GetDiskFreeSpaceEx(fullPath, out var freeOut, out var capOut, out _))
            {
                capacity = checked((long)capOut);
                free = checked((long)freeOut);
            }

            db.Write((conn, tx) =>
            {
                using (var clear = conn.CreateCommand())
                {
                    clear.Transaction = tx;
                    clear.CommandText = "UPDATE storage_locations SET is_selected = 0 WHERE is_selected = 1;";
                    clear.ExecuteNonQuery();
                }

                if (match is null)
                {
                    using var insert = conn.CreateCommand();
                    insert.Transaction = tx;
                    insert.CommandText = """
                        INSERT INTO storage_locations(location_id, display_name, kind, volume_guid, volume_serial,
                            volume_label, filesystem, last_mount_path, relative_path, marker_id, marker_pending,
                            group_by_date, is_selected, last_health, last_seen_at, last_capacity_bytes, last_free_bytes, created_at)
                        VALUES ($id, $name, $kind, $vol, $serial, $label, $fs, $mount, $rel, $marker, 0,
                            1, 1, 'available', $now, $cap, $free, $now);
                        """;
                    insert.Parameters.AddWithValue("$id", locationId.ToString("D"));
                    insert.Parameters.AddWithValue("$name", finalName);
                    insert.Parameters.AddWithValue("$kind", kind);
                    insert.Parameters.AddWithValue("$vol", volumeGuid);
                    insert.Parameters.AddWithValue("$serial", LocalDatabase.DbValue(volumeSerial));
                    insert.Parameters.AddWithValue("$label", LocalDatabase.DbValue(volumeLabel));
                    insert.Parameters.AddWithValue("$fs", LocalDatabase.DbValue(filesystem));
                    insert.Parameters.AddWithValue("$mount", LocalDatabase.DbValue(mount));
                    insert.Parameters.AddWithValue("$rel", relative);
                    insert.Parameters.AddWithValue("$marker", markerId.ToString("D"));
                    insert.Parameters.AddWithValue("$now", now);
                    insert.Parameters.AddWithValue("$cap", LocalDatabase.DbValue(capacity));
                    insert.Parameters.AddWithValue("$free", LocalDatabase.DbValue(free));
                    insert.ExecuteNonQuery();
                }
                else
                {
                    using var update = conn.CreateCommand();
                    update.Transaction = tx;
                    update.CommandText = """
                        UPDATE storage_locations
                        SET display_name = $name, kind = $kind, volume_serial = $serial, volume_label = $label,
                            filesystem = $fs, last_mount_path = $mount, relative_path = $rel, marker_pending = 0,
                            is_selected = 1, last_health = 'available', last_seen_at = $now,
                            last_capacity_bytes = $cap, last_free_bytes = $free
                        WHERE location_id = $id;
                        """;
                    update.Parameters.AddWithValue("$id", locationId.ToString("D"));
                    update.Parameters.AddWithValue("$name", finalName);
                    update.Parameters.AddWithValue("$kind", kind);
                    update.Parameters.AddWithValue("$serial", LocalDatabase.DbValue(volumeSerial));
                    update.Parameters.AddWithValue("$label", LocalDatabase.DbValue(volumeLabel));
                    update.Parameters.AddWithValue("$fs", LocalDatabase.DbValue(filesystem));
                    update.Parameters.AddWithValue("$mount", LocalDatabase.DbValue(mount));
                    update.Parameters.AddWithValue("$rel", relative);
                    update.Parameters.AddWithValue("$now", now);
                    update.Parameters.AddWithValue("$cap", LocalDatabase.DbValue(capacity));
                    update.Parameters.AddWithValue("$free", LocalDatabase.DbValue(free));
                    update.ExecuteNonQuery();
                }
            });

            return GetLocationInfo(locationId)!;
        }
        finally
        {
            switchGate.ExitWriteLock();
        }
    }

    public void SelectLocation(Guid locationId)
    {
        switchGate.EnterWriteLock();
        try
        {
            db.Write((conn, tx) =>
            {
                using var check = conn.CreateCommand();
                check.Transaction = tx;
                check.CommandText = "SELECT COUNT(*) FROM storage_locations WHERE location_id = $id;";
                check.Parameters.AddWithValue("$id", locationId.ToString("D"));
                if (Convert.ToInt32(check.ExecuteScalar()) == 0)
                    throw new ArgumentException("Storage location was not found.");

                using var clear = conn.CreateCommand();
                clear.Transaction = tx;
                clear.CommandText = "UPDATE storage_locations SET is_selected = 0 WHERE is_selected = 1;";
                clear.ExecuteNonQuery();

                using var set = conn.CreateCommand();
                set.Transaction = tx;
                set.CommandText = "UPDATE storage_locations SET is_selected = 1 WHERE location_id = $id;";
                set.Parameters.AddWithValue("$id", locationId.ToString("D"));
                set.ExecuteNonQuery();
            });
        }
        finally
        {
            switchGate.ExitWriteLock();
        }
    }

    public void RenameLocation(Guid locationId, string displayName)
    {
        var trimmed = displayName?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(trimmed) || trimmed.Length > 100 || trimmed.Any(char.IsControl))
            throw new ArgumentException("Enter a storage location name of up to 100 characters.");

        db.Write((conn, tx) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "UPDATE storage_locations SET display_name = $name WHERE location_id = $id;";
            cmd.Parameters.AddWithValue("$name", trimmed);
            cmd.Parameters.AddWithValue("$id", locationId.ToString("D"));
            if (cmd.ExecuteNonQuery() == 0)
                throw new ArgumentException("Storage location was not found.");
        });

        var (info, root) = ResolveLocation(locationId);
        if (root is not null && info is not null && info.Health == LocationHealth.Available)
        {
            try
            {
                var (status, existing) = DestinationMarker.Read(root);
                if (status == MarkerReadStatus.Valid && existing is not null)
                    DestinationMarker.Write(root, existing with { DisplayName = trimmed });
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    public StorageLocationInfo RelinkLocation(Guid locationId, string newFolder, bool trustMarkerOrVolumeChange = false)
    {
        var (fullPath, mount, volumeGuid, relative, kind, volumeLabel, volumeSerial, filesystem) = InspectFolder(newFolder);
        var (markerStatus, marker) = DestinationMarker.Read(fullPath);

        switchGate.EnterWriteLock();
        try
        {
            var raw = LoadRawLocations().FirstOrDefault(r => r.Id == locationId)
                ?? throw new ArgumentException("Storage location was not found.");

            var volumeMatches = raw.VolumeGuid.Equals(volumeGuid, StringComparison.OrdinalIgnoreCase);
            var markerMatches = markerStatus == MarkerReadStatus.Valid && marker is not null &&
                marker.DestinationId == raw.Id && marker.MarkerId == raw.MarkerId;

            if (!volumeMatches && !trustMarkerOrVolumeChange)
                throw new IOException("The selected folder is on a different disk volume. Confirm explicitly to re-bind this backup location.");

            if (!raw.MarkerPending && !markerMatches && !trustMarkerOrVolumeChange)
                throw new IOException("The folder does not contain the matching PocketDrive verification marker. Confirm explicitly to re-bind this backup location.");

            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var nextMarkerId = markerMatches ? raw.MarkerId : Guid.NewGuid();
            DestinationMarker.Write(fullPath, new DestinationMarkerData(
                DestinationMarker.CurrentSchemaVersion, raw.Id, nextMarkerId, serverId, raw.DisplayName, raw.CreatedAt));

            long? capacity = null;
            long? free = null;
            if (GetDiskFreeSpaceEx(fullPath, out var freeOut, out var capOut, out _))
            {
                capacity = checked((long)capOut);
                free = checked((long)freeOut);
            }

            db.Write((conn, tx) =>
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    UPDATE storage_locations
                    SET kind = $kind, volume_guid = $vol, volume_serial = $serial, volume_label = $label,
                        filesystem = $fs, last_mount_path = $mount, relative_path = $rel, marker_id = $marker,
                        marker_pending = 0, last_health = 'available', last_seen_at = $now,
                        last_capacity_bytes = $cap, last_free_bytes = $free
                    WHERE location_id = $id;
                    """;
                cmd.Parameters.AddWithValue("$id", raw.Id.ToString("D"));
                cmd.Parameters.AddWithValue("$kind", kind);
                cmd.Parameters.AddWithValue("$vol", volumeGuid);
                cmd.Parameters.AddWithValue("$serial", LocalDatabase.DbValue(volumeSerial));
                cmd.Parameters.AddWithValue("$label", LocalDatabase.DbValue(volumeLabel));
                cmd.Parameters.AddWithValue("$fs", LocalDatabase.DbValue(filesystem));
                cmd.Parameters.AddWithValue("$mount", LocalDatabase.DbValue(mount));
                cmd.Parameters.AddWithValue("$rel", relative);
                cmd.Parameters.AddWithValue("$marker", nextMarkerId.ToString("D"));
                cmd.Parameters.AddWithValue("$now", now);
                cmd.Parameters.AddWithValue("$cap", LocalDatabase.DbValue(capacity));
                cmd.Parameters.AddWithValue("$free", LocalDatabase.DbValue(free));
                cmd.ExecuteNonQuery();
            });

            return GetLocationInfo(locationId)!;
        }
        finally
        {
            switchGate.ExitWriteLock();
        }
    }

    public bool GroupsByDate(Guid destinationId) => db.Read(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT group_by_date FROM storage_locations WHERE location_id = $id;";
        cmd.Parameters.AddWithValue("$id", destinationId.ToString("D"));
        return cmd.ExecuteScalar() is long value ? value != 0 : true;
    });

    public void ConfigureDateGrouping(Guid destinationId, bool groupByDate)
    {
        db.Write((conn, tx) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "UPDATE storage_locations SET group_by_date = $group WHERE location_id = $id;";
            cmd.Parameters.AddWithValue("$group", groupByDate ? 1 : 0);
            cmd.Parameters.AddWithValue("$id", destinationId.ToString("D"));
            if (cmd.ExecuteNonQuery() == 0)
                throw new IOException("The backup destination was not found.");
        });
    }

    public (BackupStorage Storage, string? Root) Current()
    {
        var selected = LoadRawLocations().FirstOrDefault(r => r.IsSelected);
        if (selected is null)
            return (new BackupStorage(Guid.Empty, "Not configured", false, null, null, LocationHealth.Unconfigured.ToWire()), null);

        var (health, root, _, _, _, _, capacity, free) = ProbeAndPersist(selected);
        var info = LoadRawLocations().First(r => r.Id == selected.Id);
        return (new BackupStorage(
            info.Id,
            info.DisplayName,
            health == LocationHealth.Available,
            health == LocationHealth.Available ? capacity : info.LastCapacityBytes,
            health == LocationHealth.Available ? free : info.LastFreeBytes,
            health.ToWire(),
            info.VolumeLabel,
            info.LastMountPath,
            info.Filesystem), health == LocationHealth.Available ? root : null);
    }

    // Indexing only needs a validated root. Avoid computing full library statistics per photo.
    internal string? ResolveIndexRoot(Guid locationId)
    {
        var raw = LoadRawLocations().FirstOrDefault(r => r.Id == locationId);
        if (raw is null) return null;
        var result = ProbeAndPersist(raw);
        return result.Health == LocationHealth.Available ? result.Root : null;
    }

    public (StorageLocationInfo? Info, string? Root) ResolveLocation(Guid locationId)
    {
        var raw = LoadRawLocations().FirstOrDefault(r => r.Id == locationId);
        if (raw is null)
            return (null, null);
        var (health, root, _, _, _, _, _, _) = ProbeAndPersist(raw);
        return (GetLocationInfo(locationId), health == LocationHealth.Available ? root : null);
    }

    public bool VerifyMarker(Guid locationId)
    {
        var raw = LoadRawLocations().FirstOrDefault(r => r.Id == locationId);
        if (raw is null)
            return false;
        var (health, _, _, _, _, _, _, _) = ProbeAndPersist(raw);
        return health == LocationHealth.Available;
    }

    public IReadOnlyList<StorageLocationInfo> ListLocations(bool refreshHealth = false)
    {
        if (refreshHealth)
            RefreshAllHealth();

        return db.Read(conn =>
        {
            var stats = ReadReplicaStats(conn);
            var list = new List<StorageLocationInfo>();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT location_id, display_name, kind, volume_guid, volume_serial, volume_label, filesystem,
                       last_mount_path, relative_path, marker_pending, group_by_date, is_selected,
                       last_health, last_seen_at, last_capacity_bytes, last_free_bytes, created_at
                FROM storage_locations
                ORDER BY is_selected DESC, display_name COLLATE NOCASE ASC;
                """;
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var id = LocalDatabase.ReadGuid(reader, 0);
                var (count, bytes) = stats.TryGetValue(id, out var s) ? s : (0L, 0L);
                var relPath = reader.GetString(8);
                var isLegacyInternal = relPath.Contains(@"\PocketDrive\Phase0\Library", StringComparison.OrdinalIgnoreCase) ||
                    relPath.EndsWith(@"\PocketDrive\Library", StringComparison.OrdinalIgnoreCase);
                list.Add(new StorageLocationInfo(
                    id,
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.GetString(3),
                    LocalDatabase.ReadNullableString(reader, 4),
                    LocalDatabase.ReadNullableString(reader, 5),
                    LocalDatabase.ReadNullableString(reader, 6),
                    LocalDatabase.ReadNullableString(reader, 7),
                    relPath,
                    reader.GetInt64(9) != 0,
                    reader.GetInt64(10) != 0,
                    reader.GetInt64(11) != 0,
                    LocationHealthExtensions.Parse(reader.GetString(12)),
                    LocalDatabase.ReadNullableInt64(reader, 13),
                    LocalDatabase.ReadNullableInt64(reader, 14),
                    LocalDatabase.ReadNullableInt64(reader, 15),
                    count,
                    bytes,
                    isLegacyInternal));
            }
            return list;
        });
    }

    public IReadOnlyList<StorageLocationInfo> RefreshAllHealth()
    {
        foreach (var raw in LoadRawLocations())
            ProbeAndPersist(raw);
        return ListLocations(refreshHealth: false);
    }

    public StorageLocationInfo? GetLocationInfo(Guid locationId) =>
        ListLocations(refreshHealth: false).FirstOrDefault(item => item.Id == locationId);

    public IReadOnlyDictionary<Guid, LocationHealth> CurrentHealthMap() => db.Read(conn =>
    {
        var map = new Dictionary<Guid, LocationHealth>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT location_id, last_health FROM storage_locations;";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            map[LocalDatabase.ReadGuid(reader, 0)] = LocationHealthExtensions.Parse(reader.GetString(1));
        return map;
    });

    private (LocationHealth Health, string? Root, string? Mount, string? Label, string? Serial, string? Fs, long? Capacity, long? Free)
        ProbeAndPersist(RawLocation raw)
    {
        var (health, root, mount, label, serial, fs, capacity, free) = Probe(raw);
        var healthWire = health.ToWire();
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var clearPending = health == LocationHealth.Available && raw.MarkerPending;

        var changed = raw.LastHealth != healthWire ||
            clearPending ||
            (mount is not null && !string.Equals(raw.LastMountPath, mount, StringComparison.OrdinalIgnoreCase)) ||
            (label is not null && raw.VolumeLabel != label) ||
            (serial is not null && raw.VolumeSerial != serial) ||
            (fs is not null && raw.Filesystem != fs) ||
            (health == LocationHealth.Available && (raw.LastCapacityBytes != capacity || raw.LastFreeBytes != free ||
                raw.LastSeenAt is null || now - raw.LastSeenAt.Value > 60_000));

        if (changed)
        {
            db.Write((conn, tx) =>
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    UPDATE storage_locations
                    SET last_health = $health,
                        marker_pending = CASE WHEN $clearPending = 1 THEN 0 ELSE marker_pending END,
                        last_mount_path = COALESCE($mount, last_mount_path),
                        volume_label = COALESCE($label, volume_label),
                        volume_serial = COALESCE($serial, volume_serial),
                        filesystem = COALESCE($fs, filesystem),
                        last_capacity_bytes = CASE WHEN $available = 1 THEN $cap ELSE last_capacity_bytes END,
                        last_free_bytes = CASE WHEN $available = 1 THEN $free ELSE last_free_bytes END,
                        last_seen_at = CASE WHEN $available = 1 THEN $now ELSE last_seen_at END
                    WHERE location_id = $id;
                    """;
                cmd.Parameters.AddWithValue("$id", raw.Id.ToString("D"));
                cmd.Parameters.AddWithValue("$health", healthWire);
                cmd.Parameters.AddWithValue("$clearPending", clearPending ? 1 : 0);
                cmd.Parameters.AddWithValue("$mount", LocalDatabase.DbValue(mount));
                cmd.Parameters.AddWithValue("$label", LocalDatabase.DbValue(label));
                cmd.Parameters.AddWithValue("$serial", LocalDatabase.DbValue(serial));
                cmd.Parameters.AddWithValue("$fs", LocalDatabase.DbValue(fs));
                cmd.Parameters.AddWithValue("$available", health == LocationHealth.Available ? 1 : 0);
                cmd.Parameters.AddWithValue("$cap", LocalDatabase.DbValue(capacity));
                cmd.Parameters.AddWithValue("$free", LocalDatabase.DbValue(free));
                cmd.Parameters.AddWithValue("$now", now);
                cmd.ExecuteNonQuery();
            });
        }

        return (health, root, mount, label, serial, fs, capacity, free);
    }

    private (LocationHealth Health, string? Root, string? Mount, string? Label, string? Serial, string? Fs, long? Capacity, long? Free)
        Probe(RawLocation raw)
    {
        if (raw.VolumeGuid.StartsWith("unknown:", StringComparison.OrdinalIgnoreCase))
            return (LocationHealth.Disconnected, null, null, null, null, null, null, null);

        var mounts = MountPaths(raw.VolumeGuid).ToArray();
        if (mounts.Length == 0)
            return (LocationHealth.Disconnected, null, null, null, null, null, null, null);

        var sawIoError = false;
        var sawFolderMissing = false;
        string? seenMount = null;
        string? seenLabel = null;
        string? seenSerial = null;
        string? seenFs = null;

        foreach (var mount in mounts)
        {
            seenMount ??= mount;
            var (label, serial, fs) = ReadVolumeInfo(mount);
            seenLabel ??= label;
            seenSerial ??= serial;
            seenFs ??= fs;

            var root = Path.GetFullPath(Path.Combine(mount, raw.RelativePath));
            try
            {
                for (var node = root; !Path.TrimEndingDirectorySeparator(node).Equals(
                         Path.TrimEndingDirectorySeparator(mount), StringComparison.OrdinalIgnoreCase);)
                {
                    RejectReparse(node);
                    node = Path.GetDirectoryName(node) ?? throw new IOException("Invalid destination mount path.");
                }

                if (!Directory.Exists(root))
                {
                    sawFolderMissing = true;
                    continue;
                }

                var (markerStatus, marker) = DestinationMarker.Read(root);
                if (raw.MarkerPending)
                {
                    // First mount after legacy migration: write marker non-destructively.
                    if (markerStatus == MarkerReadStatus.Missing)
                    {
                        DestinationMarker.Write(root, new DestinationMarkerData(
                            DestinationMarker.CurrentSchemaVersion, raw.Id, raw.MarkerId, serverId, raw.DisplayName, raw.CreatedAt));
                    }
                    else if (markerStatus != MarkerReadStatus.Valid || marker is null || marker.DestinationId != raw.Id)
                    {
                        return (LocationHealth.MarkerMismatch, null, mount, label, serial, fs, null, null);
                    }
                }
                else if (markerStatus != MarkerReadStatus.Valid || marker is null ||
                         marker.DestinationId != raw.Id || marker.MarkerId != raw.MarkerId)
                {
                    return (LocationHealth.MarkerMismatch, null, mount, label, serial, fs, null, null);
                }

                if (GetDiskFreeSpaceEx(root, out var free, out var capacity, out _))
                {
                    return (LocationHealth.Available, root, mount, label, serial, fs,
                        checked((long)capacity), checked((long)free));
                }
                sawIoError = true;
            }
            catch (IOException) { sawIoError = true; }
            catch (UnauthorizedAccessException) { sawIoError = true; }
        }

        if (sawIoError)
            return (LocationHealth.IoError, null, seenMount, seenLabel, seenSerial, seenFs, null, null);
        if (sawFolderMissing)
            return (LocationHealth.FolderMissing, null, seenMount, seenLabel, seenSerial, seenFs, null, null);
        return (LocationHealth.Disconnected, null, seenMount, seenLabel, seenSerial, seenFs, null, null);
    }

    private List<RawLocation> LoadRawLocations() => db.Read(conn =>
    {
        var list = new List<RawLocation>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT location_id, display_name, kind, volume_guid, volume_serial, volume_label, filesystem,
                   last_mount_path, relative_path, marker_id, marker_pending, group_by_date, is_selected,
                   last_health, last_seen_at, last_capacity_bytes, last_free_bytes, created_at
            FROM storage_locations;
            """;
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new RawLocation(
                LocalDatabase.ReadGuid(reader, 0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3),
                LocalDatabase.ReadNullableString(reader, 4),
                LocalDatabase.ReadNullableString(reader, 5),
                LocalDatabase.ReadNullableString(reader, 6),
                LocalDatabase.ReadNullableString(reader, 7),
                reader.GetString(8),
                LocalDatabase.ReadGuid(reader, 9),
                reader.GetInt64(10) != 0,
                reader.GetInt64(11) != 0,
                reader.GetInt64(12) != 0,
                reader.GetString(13),
                LocalDatabase.ReadNullableInt64(reader, 14),
                LocalDatabase.ReadNullableInt64(reader, 15),
                LocalDatabase.ReadNullableInt64(reader, 16),
                reader.GetInt64(17)));
        }
        return list;
    });

    private static Dictionary<Guid, (long Count, long Bytes)> ReadReplicaStats(SqliteConnection conn)
    {
        var map = new Dictionary<Guid, (long, long)>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT r.location_id, COUNT(*), COALESCE(SUM(a.size), 0)
            FROM media_replicas r
            JOIN media_assets a ON a.asset_id = r.asset_id
            WHERE r.state = 'verified'
            GROUP BY r.location_id;
            """;
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            map[LocalDatabase.ReadGuid(reader, 0)] = (reader.GetInt64(1), reader.GetInt64(2));
        return map;
    }

    private static (string FullPath, string Mount, string VolumeGuid, string Relative, string Kind, string? Label, string? Serial, string? Fs)
        InspectFolder(string folder)
    {
        var fullPath = Path.GetFullPath(folder);
        if (!Directory.Exists(fullPath))
            throw new IOException("Select an existing folder on a local or removable disk.");
        EnsureSafe(fullPath);

        var mountBuffer = new StringBuilder(32768);
        if (!GetVolumePathName(fullPath, mountBuffer, mountBuffer.Capacity))
            throw new IOException("Windows could not resolve the volume mount path.");
        var mount = mountBuffer.ToString();
        var driveType = GetDriveType(mount);
        if (driveType is not (2 or 3))
            throw new IOException("Select a folder on a fixed or removable local disk.");

        var volumeBuffer = new StringBuilder(64);
        if (!GetVolumeNameForVolumeMountPoint(mount, volumeBuffer, volumeBuffer.Capacity))
            throw new IOException("Windows could not identify the selected disk.", new Win32Exception());

        var relative = Path.GetRelativePath(mount, fullPath);
        var kind = driveType == 2 ? "removable_disk" : "fixed_disk";
        var (label, serial, fs) = ReadVolumeInfo(mount);
        return (fullPath, mount, volumeBuffer.ToString(), relative, kind, label, serial, fs);
    }

    private static (string? Label, string? Serial, string? Filesystem) ReadVolumeInfo(string mount)
    {
        var label = new StringBuilder(261);
        var fs = new StringBuilder(261);
        if (GetVolumeInformation(mount, label, label.Capacity, out var serial, out _, out _, fs, fs.Capacity))
        {
            return (
                string.IsNullOrWhiteSpace(label.ToString()) ? null : label.ToString(),
                serial.ToString("X8"),
                string.IsNullOrWhiteSpace(fs.ToString()) ? null : fs.ToString());
        }
        return (null, null, null);
    }

    public static string FilePath(string root, string relative)
    {
        var path = Path.GetFullPath(Path.Combine(root, relative));
        var boundary = Path.TrimEndingDirectorySeparator(root);
        var prefix = Path.EndsInDirectorySeparator(boundary) ? boundary : boundary + "\\";
        if (Path.IsPathRooted(relative) || !path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
            path.Equals(boundary, StringComparison.OrdinalIgnoreCase))
            throw new IOException("The backup path is outside the destination.");
        for (var node = path; !node.Equals(boundary, StringComparison.OrdinalIgnoreCase);)
        {
            RejectReparse(node);
            node = Path.GetDirectoryName(node) ?? throw new IOException("The backup path is outside the destination.");
        }
        return path;
    }

    private static void EnsureSafe(string path)
    {
        for (var node = new DirectoryInfo(path); node is not null; node = node.Parent)
            RejectReparse(node.FullName);
    }

    private static void RejectReparse(string path)
    {
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("The backup destination contains a junction or symbolic link.");
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
    }

    private static IEnumerable<string> MountPaths(string volume)
    {
        var paths = new char[512];
        if (!GetVolumePathNamesForVolumeName(volume, paths, paths.Length, out var required))
        {
            if (required <= paths.Length || required > 32768)
                return [];
            paths = new char[required];
            if (!GetVolumePathNamesForVolumeName(volume, paths, paths.Length, out _))
                return [];
        }
        return new string(paths).Split('\0', StringSplitOptions.RemoveEmptyEntries);
    }

    public void Dispose() => switchGate.Dispose();

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "GetVolumePathNameW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumePathName(string fileName, StringBuilder volumePath, int capacity);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "GetVolumeNameForVolumeMountPointW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeNameForVolumeMountPoint(string root, StringBuilder volume, int capacity);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "GetVolumePathNamesForVolumeNameW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumePathNamesForVolumeName(string volume, [Out] char[] paths, int capacity, out int length);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "GetVolumeInformationW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeInformation(
        string rootPathName,
        StringBuilder volumeNameBuffer,
        int volumeNameSize,
        out uint volumeSerialNumber,
        out uint maximumComponentLength,
        out uint fileSystemFlags,
        StringBuilder fileSystemNameBuffer,
        int fileSystemNameSize);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetDriveTypeW")]
    private static extern uint GetDriveType(string root);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "GetDiskFreeSpaceExW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDiskFreeSpaceEx(string directory, out ulong freeForUser, out ulong capacity, out ulong free);

    private sealed record RawLocation(
        Guid Id,
        string DisplayName,
        string Kind,
        string VolumeGuid,
        string? VolumeSerial,
        string? VolumeLabel,
        string? Filesystem,
        string? LastMountPath,
        string RelativePath,
        Guid MarkerId,
        bool MarkerPending,
        bool GroupByDate,
        bool IsSelected,
        string LastHealth,
        long? LastSeenAt,
        long? LastCapacityBytes,
        long? LastFreeBytes,
        long CreatedAt);
}
