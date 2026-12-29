using System.Globalization;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;

namespace PocketDrive.Server;

public sealed record MapPackage(string Id, string Name, string Version, string Attribution,
    double[] Bounds, int MinZoom, int MaxZoom, long Size, DateTimeOffset Installed, bool Shared);

/// <summary>Immutable content-addressed files. One atomic catalog replacement commits an update.</summary>
[SupportedOSPlatform("windows")]
public sealed partial class OfflineMaps
{
    private readonly LocalState state;
    private readonly string directory;
    private readonly object gate = new();
    private volatile MapPackage[] packages;
    private string CatalogPath => state.SubdirectoryPath("Maps", "catalog.json");
    private string PathOf(string id) => state.SubdirectoryPath("Maps", id + ".mbtiles");
    public IReadOnlyList<MapPackage> Installed => packages;
    public string Attribution => string.Join(" · ", packages.Select(p => p.Attribution).Distinct());
    internal OfflineMaps(LocalState state)
    {
        this.state = state;
        directory = state.SubdirectoryPath("Maps");
        packages = [];
        try
        {
            if (!File.Exists(CatalogPath)) return;
            packages = JsonSerializer.Deserialize<MapPackage[]>(File.ReadAllBytes(CatalogPath))!
                .Where(p => Valid(p.Id) && p.Bounds?.Length == 4).ToArray();
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException or ArgumentException) { }
    }
    private static bool Valid(string? id) => id is { Length: 64 } && id.All(char.IsAsciiHexDigit);
    private void Commit(MapPackage[] next)
    {
        Directory.CreateDirectory(directory);
        var tmp = state.SubdirectoryPath("Maps", "catalog.tmp");
        File.WriteAllBytes(tmp, JsonSerializer.SerializeToUtf8Bytes(next));
        File.Move(tmp, CatalogPath, true);
        packages = next;
    }
    public void Share(string id, bool allowed)
    {
        lock (gate) Commit(packages.Select(p => p.Id == id ? p with { Shared = allowed } : p).ToArray());
    }
    public void Remove(string id)
    {
        lock (gate)
        {
            if (!packages.Any(p => p.Id == id)) return;
            Commit(packages.Where(p => p.Id != id).ToArray());
            File.Delete(PathOf(id));
        }
    }
    public async Task<MapPackage> Import(string path, CancellationToken token, IProgress<double>? progress = null,
        string? replaceId = null, string? expectedHash = null)
    {
        Directory.CreateDirectory(directory);
        var tmp = state.SubdirectoryPath("Maps", Guid.NewGuid().ToString("N") + ".part");
        try
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long length;
            await using (var input = File.OpenRead(path))
            {
                length = input.Length;
                if (length is < 512 or > 32L * 1024 * 1024 * 1024) throw new InvalidDataException();
                if (new DriveInfo(Path.GetPathRoot(tmp)!).AvailableFreeSpace < length + 16777216)
                    throw new IOException("Not enough storage for this offline map.");
                await using var output = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 131072, true);
                var buffer = new byte[262144];
                int count;
                while ((count = await input.ReadAsync(buffer, token)) > 0)
                {
                    hash.AppendData(buffer, 0, count);
                    await output.WriteAsync(buffer.AsMemory(0, count), token);
                    progress?.Report(input.Position / (double)length);
                }
                output.Flush(true);
            }
            var id = Convert.ToHexStringLower(hash.GetHashAndReset());
            if (expectedHash != null && !id.Equals(expectedHash, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException();
            var package = await Task.Run(() => Inspect(tmp, id, length), token);
            lock (gate)
            {
                token.ThrowIfCancellationRequested();
                if (packages.Any(p => p.Id == id)) throw new InvalidOperationException("Map already installed.");
                if (replaceId != null && !packages.Any(p => p.Id == replaceId)) throw new InvalidOperationException();
                File.Move(tmp, PathOf(id), true);
                try { Commit(packages.Where(p => p.Id != replaceId).Prepend(package).ToArray()); }
                catch { File.Delete(PathOf(id)); throw; }
                if (replaceId != null) try { File.Delete(PathOf(replaceId)); } catch (IOException) { }
            }
            return package;
        }
        finally { File.Delete(tmp); }
    }
    public async Task<bool> Verify(MapPackage p, CancellationToken token)
    {
        await using var file = File.OpenRead(PathOf(p.Id));
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(file, token)) == p.Id;
    }
    public void Export(MapPackage p, string path)
    {
        if (!p.Shared) throw new InvalidOperationException();
        File.Copy(PathOf(p.Id), path, false);
    }
    internal IResult Catalog(string? after)
    {
        if (after != null && !Valid(after)) return Results.BadRequest();
        var page = packages.Where(p => p.Shared && string.CompareOrdinal(p.Id, after) > 0)
            .OrderBy(p => p.Id, StringComparer.Ordinal).Take(31).ToArray();
        return Results.Ok(new { items = page.Take(30), next = page.Length > 30 ? page[29].Id : null });
    }
    internal IResult Download(string id)
    {
        if (!packages.Any(p => p.Shared && p.Id == id)) return Results.NotFound();
        try
        {
            return Results.File(new FileStream(PathOf(id), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete),
                "application/vnd.sqlite3", enableRangeProcessing: true);
        }
        catch (IOException) { return Results.NotFound(); }
    }
    private static SqliteConnection Open(string file)
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = file, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 1
        }.ToString());
        try
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "PRAGMA trusted_schema=OFF; PRAGMA query_only=ON; PRAGMA mmap_size=0;";
            cmd.ExecuteNonQuery();
            return db;
        }
        catch { db.Dispose(); throw; }
    }
    private static MapPackage Inspect(string file, string id, long size)
    {
        using var db = Open(file);
        using var cmd = db.CreateCommand();
        object? Scalar(string sql) { cmd.CommandText = sql; return cmd.ExecuteScalar(); }
        if ((long)Scalar("SELECT count(*) FROM sqlite_schema WHERE type IN ('trigger','view') OR upper(sql) LIKE '%VIRTUAL TABLE%'")! != 0 ||
            Scalar("PRAGMA quick_check(1)") as string != "ok" ||
            (long)Scalar("SELECT count(*) FROM sqlite_schema WHERE type='table' AND name IN ('tiles','metadata')")! != 2 ||
            (long)Scalar("SELECT count(*) FROM metadata")! > 256 ||
            (long)Scalar("""
                SELECT EXISTS(SELECT 1 FROM tiles WHERE typeof(zoom_level)!='integer'
                 OR typeof(tile_column)!='integer' OR typeof(tile_row)!='integer'
                 OR zoom_level NOT BETWEEN 0 AND 22 OR tile_column NOT BETWEEN 0 AND (1<<zoom_level)-1
                 OR tile_row NOT BETWEEN 0 AND (1<<zoom_level)-1 OR typeof(tile_data)!='blob'
                 OR length(tile_data) NOT BETWEEN 24 AND 1048576)
                """)! != 0)
            throw new InvalidDataException();
        var meta = new Dictionary<string,string>();
        cmd.CommandText = "SELECT name,value FROM metadata WHERE length(CAST(name AS blob))<=64 AND length(CAST(value AS blob))<=1024";
        using (var rows = cmd.ExecuteReader())
            while (rows.Read()) meta.Add(rows.GetString(0), rows.GetString(1).Trim());
        var bounds = meta["bounds"].Split(',').Select(s => double.Parse(s, CultureInfo.InvariantCulture)).ToArray();
        if (bounds.Length != 4 || !bounds.All(double.IsFinite) || bounds[0] < -180 || bounds[2] > 180 ||
            bounds[1] < -90 || bounds[3] > 90 || bounds[0] >= bounds[2] || bounds[1] >= bounds[3] ||
            meta["format"] is not ("png" or "jpg" or "jpeg") || meta.GetValueOrDefault("scheme","tms") != "tms" ||
            meta["name"].Length == 0 || meta["attribution"].Length == 0) throw new InvalidDataException();
        var min = (long)Scalar("SELECT min(zoom_level) FROM tiles")!;
        var max = (long)Scalar("SELECT max(zoom_level) FROM tiles")!;
        if (!Raster((byte[])Scalar("SELECT tile_data FROM tiles LIMIT 1")!)) throw new InvalidDataException();
        return new(id, meta["name"], meta.GetValueOrDefault("version","1"), meta["attribution"],
            bounds, (int)min, (int)max, size, DateTimeOffset.UtcNow, false);
    }
    // Bound decoded dimensions before handing any tile to a UI codec.
    private static bool Raster(byte[] b)
    {
        int U16(int i) => b[i] * 256 + b[i+1];
        if (b.Length < 24) return false;
        if (b.AsSpan(0,8).SequenceEqual(new byte[]{137,80,78,71,13,10,26,10}))
            return U16(16)==0 && U16(20)==0 && U16(18) is 256 or 512 && U16(22)==U16(18);
        if (U16(0)!=0xffd8) return false;
        for (int i=2; i+9 < b.Length && b[i]==255 && U16(i+2)>=2; i+=2+U16(i+2))
            if (b[i+1] is 192 or 193 or 194) return U16(i+5) is 256 or 512 && U16(i+7)==U16(i+5);
        return false;
    }
    public byte[]? Tile(int z, int x, int y, string? packageId = null)
    {
        if (z is < 0 or > 22 || y<0 || y>=1<<z) return null;
        foreach (var p in packages)
        {
            if ((packageId != null && p.Id != packageId) || z < p.MinZoom || z > p.MaxZoom) continue;
            try
            {
                using var db = Open(PathOf(p.Id));
                using var cmd = db.CreateCommand();
                cmd.CommandText = "SELECT tile_data FROM tiles WHERE zoom_level=$z AND tile_column=$x AND tile_row=$y AND length(tile_data)<=1048576 LIMIT 1";
                cmd.Parameters.AddWithValue("$z", z);
                cmd.Parameters.AddWithValue("$x", x & ((1<<z)-1));
                cmd.Parameters.AddWithValue("$y", (1<<z)-1-y);
                if (cmd.ExecuteScalar() is byte[] b && Raster(b)) return b;
            }
            catch (Exception e) when (e is SqliteException or IOException or UnauthorizedAccessException) { }
        }
        return null;
    }
}
