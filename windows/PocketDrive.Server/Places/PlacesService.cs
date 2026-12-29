using System.Runtime.Versioning;
using Microsoft.Data.Sqlite;

namespace PocketDrive.Server;

[SupportedOSPlatform("windows")]
public sealed partial class PlacesService : IPlacesService
{
    private readonly string connectionString;
    private readonly MediaBackups media;
    private readonly Func<bool> busy;
    private readonly CancellationToken ct;
    private readonly bool rtree;
    private readonly SemaphoreSlim wake = new(0, 1);
    internal Task Worker { get; }

    internal PlacesService(LocalDatabase database, MediaBackups media, Func<bool> busy, CancellationToken ct)
    {
        this.media = media;
        this.busy = busy;
        this.ct = ct;
        connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = database.DatabasePath, Mode = SqliteOpenMode.ReadWrite,
            ForeignKeys = true, DefaultTimeout = 5
        }.ToString();
        rtree = Read(s => s.Int("SELECT count(*) FROM sqlite_schema WHERE name='place_bounds'") > 0);
        try { if (File.Exists(BoundaryFile)) boundaries = Boundaries.Parse(Boundaries.Read(BoundaryFile)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or ArgumentException or InvalidDataException)
        { boundaries = Boundaries.Empty; }
        Worker = Task.Run(async () =>
        {
            // A power loss between replacing the dataset and invalidating the
            // cache must not leave labels from another version on screen.
            try { Write(s => s.Execute("DELETE FROM place_cache WHERE dataset<>$v",("v",Regions.Version.ToString()))); }
            catch (SqliteException) { /* Normal indexing can still process pending rows. */ }
            await IndexAsync();
        });
    }

    private sealed class Session(SqliteConnection connection, SqliteTransaction? tx)
    {
        public SqliteCommand Command(string sql, params (string Key, object? Value)[] args)
        {
            var cmd = connection.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = sql;
            foreach (var (key, value) in args)
                cmd.Parameters.AddWithValue("$" + key, value is Guid id ? id.ToString("D") : value ?? DBNull.Value);
            return cmd;
        }

        public int Execute(string sql, params (string, object?)[] args)
        {
            using var cmd = Command(sql, args);
            return cmd.ExecuteNonQuery();
        }

        public int Int(string sql, params (string, object?)[] args)
        {
            using var cmd = Command(sql, args);
            return Convert.ToInt32(cmd.ExecuteScalar());
        }

        public List<T> Query<T>(string sql, Func<SqliteDataReader,T> map, params (string, object?)[] args)
        {
            using var cmd = Command(sql, args);
            using var reader = cmd.ExecuteReader();
            var results = new List<T>();
            while (reader.Read()) results.Add(map(reader));
            return results;
        }
    }

    private T Run<T>(bool write, Func<Session,T> action, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        using var db = new SqliteConnection(connectionString);
        db.Open();
        db.CreateFunction("km", (double a, double b, double c, double d) => DistanceKm(a,b,c,d), isDeterministic: true);
        using var registration = token.Register(() => SQLitePCL.raw.sqlite3_interrupt(db.Handle));
        try
        {
            using var tx = db.BeginTransaction(deferred: !write);
            var result = action(new(db, tx));
            token.ThrowIfCancellationRequested();
            tx.Commit();
            return result;
        }
        catch (SqliteException) when (token.IsCancellationRequested) { throw new OperationCanceledException(token); }
    }

    private T Read<T>(Func<Session,T> action, CancellationToken token = default) => Run(false, action, token);
    private T Write<T>(Func<Session,T> action) => Run(true, action);

    private static double? Number(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetDouble(i);
    private static string? Text(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);
    private const string Included = """
        f.archived=0 AND u.archived=0 AND a.profile_id=f.profile_id
        AND NOT EXISTS(SELECT 1 FROM places_exclusions e WHERE e.profile_id=a.profile_id AND e.folder_id=a.folder_id)
        """;
    private const string AssetScope = """
        JOIN user_folders f ON f.folder_id=a.folder_id JOIN user_profiles u ON u.profile_id=a.profile_id
        JOIN places_preferences p ON p.profile_id=a.profile_id
        """;

    public PlacesSettings Settings(Guid profile) => Read(s =>
    {
        var excluded = s.Query("SELECT folder_id FROM places_exclusions WHERE profile_id=$p", r => r.GetGuid(0), ("p", profile));
        return s.Query("""
            SELECT enabled,paused,sync,identify,timeline,suggestions FROM places_preferences WHERE profile_id=$p
            """, r => new PlacesSettings(r.GetBoolean(0), r.GetBoolean(1), r.GetBoolean(2), r.GetBoolean(3),
                r.GetBoolean(4), r.GetBoolean(5), excluded.ToArray()), ("p", profile)).SingleOrDefault() ?? new();
    });

    public void Configure(Guid profile, PlacesSettings settings)
    {
        Write(s =>
        {
            s.Execute("""
                INSERT INTO places_preferences VALUES($p,$enabled,$paused,$sync,$identify,$timeline,$suggestions)
                ON CONFLICT(profile_id) DO UPDATE SET enabled=excluded.enabled,paused=excluded.paused,sync=excluded.sync,
                  identify=excluded.identify,timeline=excluded.timeline,suggestions=excluded.suggestions;
                DELETE FROM places_exclusions WHERE profile_id=$p;
                """, ("p", profile), ("enabled", settings.Enabled), ("paused", settings.Paused), ("sync", settings.Sync),
                ("identify", settings.Identify), ("timeline", settings.Timeline), ("suggestions", settings.Suggestions));
            foreach (var folder in settings.ExcludedFolders ?? [])
                s.Execute("""
                    INSERT OR IGNORE INTO places_exclusions SELECT profile_id,folder_id FROM user_folders
                    WHERE profile_id=$p AND folder_id=$f
                    """, ("p", profile), ("f", folder));
            return 0;
        });
        Interlocked.Exchange(ref discover, 1);
        Wake();
    }

    public PlacesProgress Progress(Guid profile) => Read(s => s.Query($"""
        SELECT count(*),sum(l.status IN ('indexed','none','corrupt','unsupported','denied','failed')),
               sum(l.native_lat IS NOT NULL),sum(l.status='none'),
               sum(l.status IN ('corrupt','unsupported','denied','failed')),coalesce(p.paused OR NOT p.enabled,1)
        FROM media_assets a {AssetScope} LEFT JOIN media_location l ON a.asset_id=l.asset_id
        WHERE a.profile_id=$p AND {Included} AND EXISTS(
            SELECT 1 FROM media_replicas r WHERE r.asset_id=a.asset_id AND r.state NOT IN ('deleted','deleting'))
        """, r =>
        {
            int Get(int i) => r.IsDBNull(i) ? 0 : r.GetInt32(i);
            var pending = Get(0) - Get(1);
            return new PlacesProgress(Get(0), Get(1), Get(2), Get(3), Get(4), pending, Get(5)==1 ? pending : 0);
        }, ("p",profile)).Single());

    public void Rescan(Guid profile, bool rebuild = false)
    {
        Write(s => s.Execute($"""
            UPDATE media_location SET status='pending',attempts=0,next_retry=0,
              action=CASE WHEN action='removed' AND $rebuild THEN 'original' ELSE action END
            WHERE status<>'deleted' AND asset_id IN (
              SELECT a.asset_id FROM media_assets a {AssetScope} WHERE a.profile_id=$p AND {Included}
              AND p.enabled=1 AND ($rebuild OR a.sha256 IS NOT media_location.source_revision
                 OR metadata_version<>1 OR status IN ('unavailable','failed','denied')))
            """, ("p", profile), ("rebuild",rebuild)));
        Interlocked.Exchange(ref discover, 1);
        Wake();
    }

    public void Clear(Guid profile, bool keepManual)
    {
        Write(s => s.Execute("""
            UPDATE places_preferences SET enabled=0,paused=0 WHERE profile_id=$p;
            DELETE FROM place_cache WHERE id IN (SELECT l.id FROM media_location l JOIN media_assets a
               ON l.asset_id=a.asset_id WHERE profile_id=$p);
            UPDATE media_location SET native_lat=NULL,native_lon=NULL,native_source=NULL,sync_lat=NULL,sync_lon=NULL,
              accuracy=NULL,altitude=NULL,gps_time=NULL,capture=NULL,utc_offset=NULL,
              status=CASE WHEN status='deleted' THEN status ELSE 'pending' END,
              manual_lat=CASE WHEN $keep THEN manual_lat END, manual_lon=CASE WHEN $keep THEN manual_lon END,
              place_name=CASE WHEN $keep THEN place_name END,
              action=CASE WHEN $keep AND action IN ('manual','hidden') THEN action ELSE 'removed' END
            WHERE asset_id IN (SELECT asset_id FROM media_assets WHERE profile_id=$p);
            DELETE FROM place_trips WHERE profile_id=$p;
            """, ("p",profile), ("keep",keepManual)));
    }

    public void ClearPlaceCache(Guid profile) => Write(s => s.Execute("""
        DELETE FROM place_cache WHERE id IN (SELECT l.id FROM media_location l JOIN media_assets a
             ON l.asset_id=a.asset_id WHERE profile_id=$p)
        """, ("p",profile)));
}
