using System.Globalization;
using System.Runtime.Versioning;
using Microsoft.Data.Sqlite;

namespace PocketDrive.Server;

[SupportedOSPlatform("windows")]
internal sealed class LocalDatabase : IDisposable
{
    public const int SchemaVersion = 5;
    private readonly object sync = new();
    private readonly SqliteConnection connection;
    private bool disposed;

    public LocalDatabase(string databasePath)
    {
        DatabasePath = Path.GetFullPath(databasePath);
        LocalState.CheckReparsePoint(DatabasePath);
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Private,
            Pooling = true,
            DefaultTimeout = 5
        };
        connection = new SqliteConnection(builder.ToString());
        connection.Open();
        ExecuteNonQuery("""
            PRAGMA journal_mode = WAL;
            PRAGMA synchronous = FULL;
            PRAGMA foreign_keys = ON;
            PRAGMA busy_timeout = 5000;
            """);
        EnsureSchema();
    }

    public string DatabasePath { get; }

    public T Read<T>(Func<SqliteConnection, T> action)
    {
        lock (sync)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            return action(connection);
        }
    }

    public void Write(Action<SqliteConnection, SqliteTransaction> action)
    {
        Write((conn, tx) =>
        {
            action(conn, tx);
            return 0;
        });
    }

    public T Write<T>(Func<SqliteConnection, SqliteTransaction, T> action)
    {
        lock (sync)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            using var transaction = connection.BeginTransaction();
            try
            {
                var result = action(connection, transaction);
                transaction.Commit();
                return result;
            }
            catch
            {
                transaction.Rollback();
                throw;
            }
        }
    }

    public string? GetMeta(string key) => Read(conn => GetMeta(conn, null, key));

    public static string? GetMeta(SqliteConnection conn, SqliteTransaction? tx, string key)
    {
        using var command = conn.CreateCommand();
        command.Transaction = tx;
        command.CommandText = "SELECT value FROM schema_meta WHERE key = $key;";
        command.Parameters.AddWithValue("$key", key);
        return command.ExecuteScalar() as string;
    }

    public static void SetMeta(SqliteConnection conn, SqliteTransaction tx, string key, string value)
    {
        using var command = conn.CreateCommand();
        command.Transaction = tx;
        command.CommandText = """
            INSERT INTO schema_meta(key, value) VALUES ($key, $value)
            ON CONFLICT(key) DO UPDATE SET value = excluded.value;
            """;
        command.Parameters.AddWithValue("$key", key);
        command.Parameters.AddWithValue("$value", value);
        command.ExecuteNonQuery();
    }

    public static long NextRevision(SqliteConnection conn, SqliteTransaction tx)
    {
        var current = long.TryParse(GetMeta(conn, tx, "last_revision"), NumberStyles.Integer,
            CultureInfo.InvariantCulture, out var parsed) ? parsed : 0L;
        var next = current + 1;
        SetMeta(conn, tx, "last_revision", next.ToString(CultureInfo.InvariantCulture));
        return next;
    }

    public static long GetLastRevision(SqliteConnection conn, SqliteTransaction? tx = null) =>
        long.TryParse(GetMeta(conn, tx, "last_revision"), NumberStyles.Integer,
            CultureInfo.InvariantCulture, out var parsed) ? parsed : 0L;

    public static void SetLastRevisionAtLeast(SqliteConnection conn, SqliteTransaction tx, long value)
    {
        if (value > GetLastRevision(conn, tx))
            SetMeta(conn, tx, "last_revision", value.ToString(CultureInfo.InvariantCulture));
    }

    private void EnsureSchema()
    {
        lock (sync)
        {
            using var versionCmd = connection.CreateCommand();
            versionCmd.CommandText = "PRAGMA user_version;";
            var version = Convert.ToInt32(versionCmd.ExecuteScalar(), CultureInfo.InvariantCulture);
            if (version > SchemaVersion)
                throw new InvalidOperationException($"Unsupported PocketDrive database schema version {version}.");
            if (version == SchemaVersion)
                return;

            using var tx = connection.BeginTransaction();
            using var cmd = connection.CreateCommand();
            cmd.Transaction = tx;
            if (version == 0)
            {
                cmd.CommandText = """
                    CREATE TABLE IF NOT EXISTS schema_meta (
                        key TEXT PRIMARY KEY,
                        value TEXT NOT NULL
                    );

                    CREATE TABLE IF NOT EXISTS user_profiles (
                        profile_id TEXT PRIMARY KEY,
                        display_name TEXT NOT NULL,
                        slug TEXT NOT NULL,
                        preferred_location_id TEXT NULL,
                        group_by_date INTEGER NOT NULL DEFAULT 1,
                        created_at INTEGER NOT NULL,
                        archived INTEGER NOT NULL DEFAULT 0
                    );

                    CREATE TABLE IF NOT EXISTS storage_locations (
                        location_id TEXT PRIMARY KEY,
                        display_name TEXT NOT NULL,
                        kind TEXT NOT NULL,
                        volume_guid TEXT NOT NULL,
                        volume_serial TEXT NULL,
                        volume_label TEXT NULL,
                        filesystem TEXT NULL,
                        last_mount_path TEXT NULL,
                        relative_path TEXT NOT NULL,
                        marker_id TEXT NOT NULL,
                        marker_pending INTEGER NOT NULL DEFAULT 0,
                        group_by_date INTEGER NOT NULL DEFAULT 1,
                        is_selected INTEGER NOT NULL DEFAULT 0,
                        last_health TEXT NOT NULL DEFAULT 'unknown',
                        last_seen_at INTEGER NULL,
                        last_capacity_bytes INTEGER NULL,
                        last_free_bytes INTEGER NULL,
                        created_at INTEGER NOT NULL
                    );
                    CREATE INDEX IF NOT EXISTS idx_locations_volume_rel ON storage_locations(volume_guid, relative_path);

                    CREATE TABLE IF NOT EXISTS user_folders (
                        folder_id TEXT PRIMARY KEY,
                        profile_id TEXT NOT NULL REFERENCES user_profiles(profile_id),
                        display_name TEXT NOT NULL,
                        disk_folder_name TEXT NOT NULL,
                        kind TEXT NOT NULL,
                        origin_device_id TEXT NULL,
                        preferred_location_id TEXT NULL REFERENCES storage_locations(location_id),
                        group_by_date INTEGER NULL,
                        created_at INTEGER NOT NULL,
                        archived INTEGER NOT NULL DEFAULT 0
                    );
                    CREATE INDEX IF NOT EXISTS idx_folders_profile ON user_folders(profile_id, archived);

                    CREATE TABLE IF NOT EXISTS paired_devices (
                        device_id TEXT PRIMARY KEY,
                        name TEXT NOT NULL,
                        token_hash BLOB NOT NULL,
                        active_folder_id TEXT NOT NULL REFERENCES user_folders(folder_id),
                        last_seen_at INTEGER NULL,
                        revoked_at INTEGER NULL,
                        created_at INTEGER NOT NULL
                    );

                    CREATE TABLE IF NOT EXISTS media_assets (
                        asset_id TEXT PRIMARY KEY,
                        profile_id TEXT NOT NULL REFERENCES user_profiles(profile_id),
                        folder_id TEXT NOT NULL REFERENCES user_folders(folder_id),
                        origin_device_id TEXT NULL,
                        source_key TEXT NOT NULL,
                        name TEXT NOT NULL,
                        relative_path TEXT NOT NULL,
                        album TEXT NOT NULL,
                        mime_type TEXT NOT NULL,
                        size INTEGER NOT NULL,
                        sha256 TEXT NOT NULL,
                        captured_at INTEGER NOT NULL,
                        modified_at INTEGER NOT NULL,
                        width INTEGER NULL,
                        height INTEGER NULL,
                        duration_ms INTEGER NULL,
                        thumb_rel_path TEXT NULL,
                        created_at INTEGER NOT NULL
                    );
                    CREATE INDEX IF NOT EXISTS idx_assets_folder_date ON media_assets(folder_id, captured_at DESC);
                    CREATE INDEX IF NOT EXISTS idx_assets_profile_date ON media_assets(profile_id, captured_at DESC);
                    CREATE INDEX IF NOT EXISTS idx_assets_folder_dedup ON media_assets(folder_id, size, sha256);
                    CREATE INDEX IF NOT EXISTS idx_assets_sha_size ON media_assets(sha256, size);

                    CREATE TABLE IF NOT EXISTS media_replicas (
                        replica_id TEXT PRIMARY KEY,
                        asset_id TEXT NOT NULL REFERENCES media_assets(asset_id),
                        location_id TEXT NOT NULL REFERENCES storage_locations(location_id),
                        file_path TEXT NOT NULL,
                        write_stamp INTEGER NOT NULL,
                        state TEXT NOT NULL,
                        backed_up_at INTEGER NOT NULL,
                        verified_at INTEGER NOT NULL,
                        revision INTEGER NOT NULL,
                        shared_from_replica_id TEXT NULL,
                        deleted_at INTEGER NULL,
                        previous_state TEXT NULL,
                        UNIQUE(asset_id, location_id)
                    );
                    CREATE INDEX IF NOT EXISTS idx_replicas_loc_rev ON media_replicas(location_id, revision);
                    CREATE INDEX IF NOT EXISTS idx_replicas_loc_state ON media_replicas(location_id, state);
                    CREATE INDEX IF NOT EXISTS idx_replicas_loc_state_rev ON media_replicas(location_id, state, revision);
                    CREATE INDEX IF NOT EXISTS idx_replicas_asset_state ON media_replicas(asset_id, state);
                    CREATE INDEX IF NOT EXISTS idx_replicas_loc_path ON media_replicas(location_id, file_path);

                    CREATE TABLE IF NOT EXISTS transfer_jobs (
                        job_id TEXT PRIMARY KEY,
                        owner_device_id TEXT NOT NULL,
                        folder_id TEXT NULL,
                        location_id TEXT NULL,
                        size INTEGER NOT NULL,
                        sha256 TEXT NOT NULL,
                        received_bytes INTEGER NOT NULL,
                        state TEXT NOT NULL,
                        source_json TEXT NULL,
                        final_path TEXT NULL,
                        reused INTEGER NOT NULL DEFAULT 0,
                        group_by_date INTEGER NULL,
                        shared_from_replica_id TEXT NULL,
                        updated_at INTEGER NOT NULL
                    );
                    CREATE INDEX IF NOT EXISTS idx_transfers_owner_state ON transfer_jobs(owner_device_id, state);

                    CREATE TABLE IF NOT EXISTS copy_jobs (
                        job_id TEXT PRIMARY KEY,
                        asset_id TEXT NOT NULL REFERENCES media_assets(asset_id),
                        source_location_id TEXT NOT NULL REFERENCES storage_locations(location_id),
                        target_location_id TEXT NOT NULL REFERENCES storage_locations(location_id),
                        state TEXT NOT NULL,
                        bytes_copied INTEGER NOT NULL DEFAULT 0,
                        error TEXT NULL,
                        created_at INTEGER NOT NULL,
                        updated_at INTEGER NOT NULL,
                        source_replica_id TEXT NULL,
                        target_final_path TEXT NULL,
                        target_replica_id TEXT NULL,
                        group_by_date INTEGER NULL,
                        batch_id TEXT NULL,
                        skipped_duplicate INTEGER NOT NULL DEFAULT 0,
                        UNIQUE(asset_id, target_location_id)
                    );
                    CREATE INDEX IF NOT EXISTS idx_copy_jobs_state ON copy_jobs(state, updated_at);
                    CREATE INDEX IF NOT EXISTS idx_copy_jobs_target ON copy_jobs(target_location_id, state);

                    PRAGMA user_version = 3;
                    """;
                cmd.ExecuteNonQuery();
            }
            else
            {
                if (version == 1)
                {
                    // Non-destructive v1 -> v2 upgrade for resumable copy jobs and dedup transfer recovery.
                    cmd.CommandText = """
                        ALTER TABLE transfer_jobs ADD COLUMN shared_from_replica_id TEXT NULL;
                        ALTER TABLE copy_jobs ADD COLUMN source_replica_id TEXT NULL;
                        ALTER TABLE copy_jobs ADD COLUMN target_final_path TEXT NULL;
                        ALTER TABLE copy_jobs ADD COLUMN target_replica_id TEXT NULL;
                        ALTER TABLE copy_jobs ADD COLUMN group_by_date INTEGER NULL;
                        ALTER TABLE copy_jobs ADD COLUMN batch_id TEXT NULL;
                        ALTER TABLE copy_jobs ADD COLUMN skipped_duplicate INTEGER NOT NULL DEFAULT 0;
                        CREATE INDEX IF NOT EXISTS idx_copy_jobs_state ON copy_jobs(state, updated_at);
                        CREATE INDEX IF NOT EXISTS idx_copy_jobs_target ON copy_jobs(target_location_id, state);
                        PRAGMA user_version = 2;
                        """;
                    cmd.ExecuteNonQuery();
                    version = 2;
                }
                if (version == 2)
                {
                    // Non-destructive v2 -> v3 upgrade for safe backup deletion tombstones and crash recovery.
                    cmd.CommandText = """
                        ALTER TABLE media_replicas ADD COLUMN deleted_at INTEGER NULL;
                        ALTER TABLE media_replicas ADD COLUMN previous_state TEXT NULL;
                        CREATE INDEX IF NOT EXISTS idx_replicas_loc_state_rev ON media_replicas(location_id, state, revision);
                        PRAGMA user_version = 3;
                        """;
                    cmd.ExecuteNonQuery();
                }
            }
            if (version < 4) PlacesSchema.Install(cmd);
            PlacesSchema.AddAdministrativeAreas(cmd);
            tx.Commit();
        }
    }

    private void ExecuteNonQuery(string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    public static object DbValue(object? value) => value ?? DBNull.Value;

    public static Guid ReadGuid(SqliteDataReader reader, int ordinal) => Guid.Parse(reader.GetString(ordinal));

    public static Guid? ReadNullableGuid(SqliteDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : Guid.Parse(reader.GetString(ordinal));

    public static string? ReadNullableString(SqliteDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    public static long? ReadNullableInt64(SqliteDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetInt64(ordinal);

    public static bool? ReadNullableBool(SqliteDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetInt64(ordinal) != 0;

    public void Dispose()
    {
        lock (sync)
        {
            if (disposed)
                return;
            disposed = true;
            try
            {
                using var checkpoint = connection.CreateCommand();
                checkpoint.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
                checkpoint.ExecuteNonQuery();
            }
            catch (SqliteException) { }
            finally
            {
                connection.Dispose();
                SqliteConnection.ClearPool(connection);
            }
        }
    }
}
