using System.Runtime.Versioning;
using Microsoft.Data.Sqlite;

namespace PocketDrive.Server;

[SupportedOSPlatform("windows")]
internal sealed class UserFolders
{
    private readonly LocalDatabase db;
    private readonly StorageDestination destinations;

    public UserFolders(LocalDatabase db, StorageDestination destinations)
    {
        this.db = db;
        this.destinations = destinations;
        EnsureDefaultProfile();
    }

    public Guid DefaultProfileId => db.Read(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT profile_id FROM user_profiles WHERE archived = 0 ORDER BY created_at ASC LIMIT 1;";
        var result = cmd.ExecuteScalar() as string;
        return result is null ? Guid.Empty : Guid.Parse(result);
    });

    public void EnsureDefaultProfile()
    {
        db.Write((conn, tx) =>
        {
            using var check = conn.CreateCommand();
            check.Transaction = tx;
            check.CommandText = "SELECT COUNT(*) FROM user_profiles;";
            if (Convert.ToInt32(check.ExecuteScalar()) > 0)
                return;
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            using var insert = conn.CreateCommand();
            insert.Transaction = tx;
            insert.CommandText = """
                INSERT INTO user_profiles(profile_id, display_name, slug, preferred_location_id, group_by_date, created_at, archived)
                VALUES ($id, 'Default Profile', 'default', NULL, 1, $now, 0);
                """;
            insert.Parameters.AddWithValue("$id", Guid.NewGuid().ToString("D"));
            insert.Parameters.AddWithValue("$now", now);
            insert.ExecuteNonQuery();
        });
    }

    public UserProfileInfo CreateProfile(string displayName, Guid? preferredLocationId = null, bool groupByDate = true)
    {
        var name = ValidateName(displayName, "profile");
        var id = Guid.NewGuid();
        var slug = MakeSlug(name, id);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        db.Write((conn, tx) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO user_profiles(profile_id, display_name, slug, preferred_location_id, group_by_date, created_at, archived)
                VALUES ($id, $name, $slug, $pref, $group, $now, 0);
                """;
            cmd.Parameters.AddWithValue("$id", id.ToString("D"));
            cmd.Parameters.AddWithValue("$name", name);
            cmd.Parameters.AddWithValue("$slug", slug);
            cmd.Parameters.AddWithValue("$pref", LocalDatabase.DbValue(preferredLocationId?.ToString("D")));
            cmd.Parameters.AddWithValue("$group", groupByDate ? 1 : 0);
            cmd.Parameters.AddWithValue("$now", now);
            cmd.ExecuteNonQuery();
        });
        return ListProfiles(includeArchived: true).First(p => p.ProfileId == id);
    }

    public void RenameProfile(Guid profileId, string displayName)
    {
        var name = ValidateName(displayName, "profile");
        db.Write((conn, tx) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "UPDATE user_profiles SET display_name = $name WHERE profile_id = $id;";
            cmd.Parameters.AddWithValue("$name", name);
            cmd.Parameters.AddWithValue("$id", profileId.ToString("D"));
            if (cmd.ExecuteNonQuery() == 0)
                throw new ArgumentException("Profile was not found.");
        });
    }

    public void SetProfilePreferences(Guid profileId, Guid? preferredLocationId, bool groupByDate)
    {
        db.Write((conn, tx) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                UPDATE user_profiles
                SET preferred_location_id = $pref, group_by_date = $group
                WHERE profile_id = $id;
                """;
            cmd.Parameters.AddWithValue("$pref", LocalDatabase.DbValue(preferredLocationId?.ToString("D")));
            cmd.Parameters.AddWithValue("$group", groupByDate ? 1 : 0);
            cmd.Parameters.AddWithValue("$id", profileId.ToString("D"));
            if (cmd.ExecuteNonQuery() == 0)
                throw new ArgumentException("Profile was not found.");
        });
    }

    public UserFolderInfo CreateFolder(Guid profileId, string displayName, Guid? originDeviceId = null,
        Guid? preferredLocationId = null, bool? groupByDate = null)
    {
        var name = ValidateName(displayName, "folder");
        var id = Guid.NewGuid();
        var diskFolder = MakeSlug(name, id);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        db.Write((conn, tx) =>
        {
            using var check = conn.CreateCommand();
            check.Transaction = tx;
            check.CommandText = "SELECT COUNT(*) FROM user_profiles WHERE profile_id = $pid;";
            check.Parameters.AddWithValue("$pid", profileId.ToString("D"));
            if (Convert.ToInt32(check.ExecuteScalar()) == 0)
                throw new ArgumentException("Profile was not found.");

            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO user_folders(folder_id, profile_id, display_name, disk_folder_name, kind,
                    origin_device_id, preferred_location_id, group_by_date, created_at, archived)
                VALUES ($id, $pid, $name, $disk, 'device_linked', $origin, $pref, $group, $now, 0);
                """;
            cmd.Parameters.AddWithValue("$id", id.ToString("D"));
            cmd.Parameters.AddWithValue("$pid", profileId.ToString("D"));
            cmd.Parameters.AddWithValue("$name", name);
            cmd.Parameters.AddWithValue("$disk", diskFolder);
            cmd.Parameters.AddWithValue("$origin", LocalDatabase.DbValue(originDeviceId?.ToString("D")));
            cmd.Parameters.AddWithValue("$pref", LocalDatabase.DbValue(preferredLocationId?.ToString("D")));
            cmd.Parameters.AddWithValue("$group", LocalDatabase.DbValue(groupByDate is bool g ? (g ? 1 : 0) : null));
            cmd.Parameters.AddWithValue("$now", now);
            cmd.ExecuteNonQuery();
        });
        return ListFolders(includeArchived: true).First(f => f.FolderId == id);
    }

    internal static (Guid FolderId, Guid ProfileId, string DiskFolderName) CreateFolderInTransaction(
        SqliteConnection conn, SqliteTransaction tx, Guid profileId, string displayName, Guid? originDeviceId, long now)
    {
        var name = string.IsNullOrWhiteSpace(displayName) ? "Device" : displayName.Trim();
        if (name.Length > 80) name = name[..80];
        var id = Guid.NewGuid();
        var diskFolder = MakeSlug(name, id);
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO user_folders(folder_id, profile_id, display_name, disk_folder_name, kind,
                origin_device_id, preferred_location_id, group_by_date, created_at, archived)
            VALUES ($id, $pid, $name, $disk, 'device_linked', $origin, NULL, NULL, $now, 0);
            """;
        cmd.Parameters.AddWithValue("$id", id.ToString("D"));
        cmd.Parameters.AddWithValue("$pid", profileId.ToString("D"));
        cmd.Parameters.AddWithValue("$name", name);
        cmd.Parameters.AddWithValue("$disk", diskFolder);
        cmd.Parameters.AddWithValue("$origin", LocalDatabase.DbValue(originDeviceId?.ToString("D")));
        cmd.Parameters.AddWithValue("$now", now);
        cmd.ExecuteNonQuery();
        return (id, profileId, diskFolder);
    }

    public void RenameFolder(Guid folderId, string displayName)
    {
        var name = ValidateName(displayName, "folder");
        db.Write((conn, tx) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "UPDATE user_folders SET display_name = $name WHERE folder_id = $id;";
            cmd.Parameters.AddWithValue("$name", name);
            cmd.Parameters.AddWithValue("$id", folderId.ToString("D"));
            if (cmd.ExecuteNonQuery() == 0)
                throw new ArgumentException("Folder was not found.");
        });
    }

    public void MoveFolderToProfile(Guid folderId, Guid targetProfileId)
    {
        db.Write((conn, tx) =>
        {
            using var check = conn.CreateCommand();
            check.Transaction = tx;
            check.CommandText = "SELECT COUNT(*) FROM user_profiles WHERE profile_id = $pid;";
            check.Parameters.AddWithValue("$pid", targetProfileId.ToString("D"));
            if (Convert.ToInt32(check.ExecuteScalar()) == 0)
                throw new ArgumentException("Target profile was not found.");

            using var updateFolder = conn.CreateCommand();
            updateFolder.Transaction = tx;
            updateFolder.CommandText = "UPDATE user_folders SET profile_id = $pid WHERE folder_id = $fid;";
            updateFolder.Parameters.AddWithValue("$pid", targetProfileId.ToString("D"));
            updateFolder.Parameters.AddWithValue("$fid", folderId.ToString("D"));
            if (updateFolder.ExecuteNonQuery() == 0)
                throw new ArgumentException("Folder was not found.");

            using var updateAssets = conn.CreateCommand();
            updateAssets.Transaction = tx;
            updateAssets.CommandText = "UPDATE media_assets SET profile_id = $pid WHERE folder_id = $fid;";
            updateAssets.Parameters.AddWithValue("$pid", targetProfileId.ToString("D"));
            updateAssets.Parameters.AddWithValue("$fid", folderId.ToString("D"));
            updateAssets.ExecuteNonQuery();
        });
    }

    public void SetFolderPreferences(Guid folderId, Guid? preferredLocationId, bool? groupByDate)
    {
        db.Write((conn, tx) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                UPDATE user_folders
                SET preferred_location_id = $pref, group_by_date = $group
                WHERE folder_id = $id;
                """;
            cmd.Parameters.AddWithValue("$pref", LocalDatabase.DbValue(preferredLocationId?.ToString("D")));
            cmd.Parameters.AddWithValue("$group", LocalDatabase.DbValue(groupByDate is bool g ? (g ? 1 : 0) : null));
            cmd.Parameters.AddWithValue("$id", folderId.ToString("D"));
            if (cmd.ExecuteNonQuery() == 0)
                throw new ArgumentException("Folder was not found.");
        });
    }

    public void ArchiveFolder(Guid folderId, bool archived)
    {
        db.Write((conn, tx) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "UPDATE user_folders SET archived = $archived WHERE folder_id = $id;";
            cmd.Parameters.AddWithValue("$archived", archived ? 1 : 0);
            cmd.Parameters.AddWithValue("$id", folderId.ToString("D"));
            if (cmd.ExecuteNonQuery() == 0)
                throw new ArgumentException("Folder was not found.");
        });
    }

    public bool ResolveEffectiveDateGrouping(Guid folderId, Guid locationId)
    {
        var folderOverride = db.Read(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT group_by_date FROM user_folders WHERE folder_id = $id;";
            cmd.Parameters.AddWithValue("$id", folderId.ToString("D"));
            var value = cmd.ExecuteScalar();
            return value is long flag ? (bool?)(flag != 0) : null;
        });
        return folderOverride ?? destinations.GroupsByDate(locationId);
    }

    public FolderLookup? GetFolder(Guid folderId) => db.Read(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT f.folder_id, f.profile_id, p.display_name, f.display_name, f.disk_folder_name,
                   f.preferred_location_id, f.group_by_date, f.archived
            FROM user_folders f
            JOIN user_profiles p ON p.profile_id = f.profile_id
            WHERE f.folder_id = $id;
            """;
        cmd.Parameters.AddWithValue("$id", folderId.ToString("D"));
        using var reader = cmd.ExecuteReader();
        if (!reader.Read())
            return null;
        return new FolderLookup(
            LocalDatabase.ReadGuid(reader, 0),
            LocalDatabase.ReadGuid(reader, 1),
            reader.GetString(2),
            reader.GetString(3),
            reader.GetString(4),
            LocalDatabase.ReadNullableGuid(reader, 5),
            LocalDatabase.ReadNullableBool(reader, 6),
            reader.GetInt64(7) != 0);
    });

    public IReadOnlyList<UserProfileInfo> ListProfiles(bool includeArchived = false)
    {
        var health = destinations.CurrentHealthMap();
        var folders = ListFolders(includeArchived: true);
        var byProfile = folders.GroupBy(f => f.ProfileId).ToDictionary(g => g.Key, g => g.ToArray());

        return db.Read(conn =>
        {
            var result = new List<UserProfileInfo>();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = includeArchived
                ? "SELECT profile_id, display_name, slug, preferred_location_id, group_by_date, created_at, archived FROM user_profiles ORDER BY display_name COLLATE NOCASE ASC;"
                : "SELECT profile_id, display_name, slug, preferred_location_id, group_by_date, created_at, archived FROM user_profiles WHERE archived = 0 ORDER BY display_name COLLATE NOCASE ASC;";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var id = LocalDatabase.ReadGuid(reader, 0);
                var pf = byProfile.TryGetValue(id, out var arr) ? arr : [];
                result.Add(new UserProfileInfo(
                    id,
                    reader.GetString(1),
                    reader.GetString(2),
                    LocalDatabase.ReadNullableGuid(reader, 3),
                    reader.GetInt64(4) != 0,
                    reader.GetInt64(5),
                    reader.GetInt64(6) != 0,
                    pf.Length,
                    pf.Sum(f => f.AssetCount),
                    pf.Sum(f => f.VerifiedCount),
                    pf.Sum(f => f.OfflineCount),
                    pf.Sum(f => f.MissingCount),
                    pf.Sum(f => f.TotalBytes)));
            }
            return result;
        });
    }

    public IReadOnlyList<UserFolderInfo> ListFolders(Guid? profileId = null, bool includeArchived = false)
    {
        var health = destinations.CurrentHealthMap();
        return db.Read(conn =>
        {
            var counts = ComputeFolderAssetStats(conn, health);
            var list = new List<UserFolderInfo>();
            using var cmd = conn.CreateCommand();
            var filters = new List<string>();
            if (profileId is not null)
            {
                filters.Add("f.profile_id = $pid");
                cmd.Parameters.AddWithValue("$pid", profileId.Value.ToString("D"));
            }
            if (!includeArchived)
                filters.Add("f.archived = 0");
            var where = filters.Count == 0 ? "" : "WHERE " + string.Join(" AND ", filters);
            cmd.CommandText = $"""
                SELECT f.folder_id, f.profile_id, p.display_name, f.display_name, f.disk_folder_name, f.kind,
                       f.origin_device_id, f.preferred_location_id, f.group_by_date, f.created_at, f.archived
                FROM user_folders f
                JOIN user_profiles p ON p.profile_id = f.profile_id
                {where}
                ORDER BY p.display_name COLLATE NOCASE ASC, f.display_name COLLATE NOCASE ASC;
                """;
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var id = LocalDatabase.ReadGuid(reader, 0);
                var stats = counts.TryGetValue(id, out var s) ? s : default;
                list.Add(new UserFolderInfo(
                    id,
                    LocalDatabase.ReadGuid(reader, 1),
                    reader.GetString(2),
                    reader.GetString(3),
                    reader.GetString(4),
                    reader.GetString(5),
                    LocalDatabase.ReadNullableGuid(reader, 6),
                    LocalDatabase.ReadNullableGuid(reader, 7),
                    LocalDatabase.ReadNullableBool(reader, 8),
                    reader.GetInt64(9),
                    reader.GetInt64(10) != 0,
                    stats.Total,
                    stats.Available,
                    stats.Offline,
                    stats.Missing,
                    stats.Bytes));
            }
            return list;
        });
    }

    private static Dictionary<Guid, (long Total, long Available, long Offline, long Missing, long Bytes)> ComputeFolderAssetStats(
        SqliteConnection conn, IReadOnlyDictionary<Guid, LocationHealth> health)
    {
        var assetStatus = new Dictionary<(Guid FolderId, Guid AssetId), (long Size, bool HasAvailable, bool HasOffline, bool HasNonDeleted)>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT a.folder_id, a.asset_id, a.size, r.location_id, r.state
            FROM media_assets a
            LEFT JOIN media_replicas r ON r.asset_id = a.asset_id;
            """;
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var key = (LocalDatabase.ReadGuid(reader, 0), LocalDatabase.ReadGuid(reader, 1));
            var size = reader.GetInt64(2);
            assetStatus.TryGetValue(key, out var current);
            current.Size = size;
            if (!reader.IsDBNull(3) && !reader.IsDBNull(4))
            {
                var repState = reader.GetString(4);
                if (repState is not ("deleted" or "deleting"))
                    current.HasNonDeleted = true;
                if (repState == "verified")
                {
                    var locId = LocalDatabase.ReadGuid(reader, 3);
                    var locHealth = health.TryGetValue(locId, out var h) ? h : LocationHealth.Disconnected;
                    if (locHealth == LocationHealth.Available)
                        current.HasAvailable = true;
                    else
                        current.HasOffline = true;
                }
            }
            assetStatus[key] = current;
        }

        var totals = new Dictionary<Guid, (long Total, long Available, long Offline, long Missing, long Bytes)>();
        foreach (var ((folderId, _), state) in assetStatus)
        {
            if (!state.HasNonDeleted)
                continue;
            totals.TryGetValue(folderId, out var t);
            t.Total++;
            t.Bytes += state.Size;
            if (state.HasAvailable) t.Available++;
            else if (state.HasOffline) t.Offline++;
            else t.Missing++;
            totals[folderId] = t;
        }
        return totals;
    }

    private static string ValidateName(string? value, string kind)
    {
        var trimmed = value?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(trimmed) || trimmed.Length > 80 || trimmed.Any(char.IsControl))
            throw new ArgumentException($"Enter a valid {kind} name of up to 80 characters.");
        return trimmed;
    }

    public static string MakeSlug(string name, Guid id)
    {
        var chars = name.EnumerateRunes().Take(40).Select(r =>
            r.IsBmp && (char.IsAsciiLetterOrDigit((char)r.Value) || r.Value is '-' or '_') ? (char)r.Value : '_').ToArray();
        var clean = new string(chars).Trim('_', ' ');
        while (clean.Contains("__", StringComparison.Ordinal))
            clean = clean.Replace("__", "_", StringComparison.Ordinal);
        if (string.IsNullOrEmpty(clean))
            clean = "Folder";
        return $"{clean}_{id.ToString("N")[..8]}";
    }

    internal sealed record FolderLookup(
        Guid FolderId,
        Guid ProfileId,
        string ProfileName,
        string DisplayName,
        string DiskFolderName,
        Guid? PreferredLocationId,
        bool? GroupByDate,
        bool Archived);
}
