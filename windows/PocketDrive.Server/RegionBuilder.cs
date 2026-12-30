using System.Globalization;
using Microsoft.Data.Sqlite;

namespace PocketDrive.Server;

public sealed partial class OfflineMaps
{
    public sealed record RegionSource(long Bytes, int Tiles, string Format);
    private sealed record InputTile(int Z, int X, int Y, FileInfo File, string Format);

    private static IEnumerable<InputTile> EnumerateTiles(string root, CancellationToken token)
    {
        static bool Number(string value, out int number) =>
            int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out number);
        var options = new EnumerationOptions
        {
            IgnoreInaccessible = false,
            AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System | FileAttributes.Hidden
        };
        // Ordering by the names rather than OS enumeration order keeps identical inputs reproducible.
        var source = new DirectoryInfo(root);
        if (source.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException();
        foreach (var level in source.EnumerateDirectories("*", options).OrderBy(d => d.Name, StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            if (!Number(level.Name, out var z)) continue;
            if (z > 22) throw new InvalidDataException();
            foreach (var column in level.EnumerateDirectories("*", options).OrderBy(d => d.Name, StringComparer.Ordinal))
            {
                token.ThrowIfCancellationRequested();
                if (!Number(column.Name, out var x) || x >= 1 << z) throw new InvalidDataException();
                foreach (var file in column.EnumerateFiles("*", options).OrderBy(f => f.Name, StringComparer.Ordinal))
                {
                    token.ThrowIfCancellationRequested();
                    var format = file.Extension.ToLowerInvariant() switch
                    {
                        ".png" => "png", ".jpg" or ".jpeg" => "jpg", _ => null
                    };
                    if (format == null) continue;
                    if (!Number(Path.GetFileNameWithoutExtension(file.Name), out var y) || y >= 1 << z ||
                        file.Length is < 24 or > 1048576) throw new InvalidDataException();
                    yield return new InputTile(z, x, y, file, format);
                }
            }
        }
    }

    public RegionSource InspectRegion(string root, CancellationToken token)
    {
        string? format = null;
        long bytes = 0;
        int count = 0;
        foreach (var item in EnumerateTiles(root, token))
        {
            format ??= item.Format;
            if (format != item.Format) throw new InvalidDataException();
            bytes += item.File.Length;
            if (bytes > 32L * 1024 * 1024 * 1024) throw new InvalidDataException();
            count++;
        }
        if (format == null) throw new InvalidDataException();
        return new RegionSource(bytes, count, format);
    }

    public async Task<MapPackage> BuildRegion(string root, RegionSource expected, string name, string version,
        string attribution, CancellationToken token, IProgress<double>? progress = null, int? boundsZoom = null)
    {
        if (new[] { name, version, attribution }.Any(value => string.IsNullOrWhiteSpace(value)
            || value.Length > 240 || value.Any(char.IsControl))) throw new InvalidDataException();
        Directory.CreateDirectory(directory);
        var tmp = state.SubdirectoryPath("Maps", Guid.NewGuid().ToString("N") + ".building");
        var disk = new DriveInfo(Path.GetPathRoot(tmp)!);
        if (disk.AvailableFreeSpace < 2 * (expected.Bytes + expected.Tiles * 4096L) + 16777216)
            throw new IOException("Not enough storage for this offline map.");
        try
        {
            await Task.Run(() =>
            {
                using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = tmp, Pooling = false }.ToString());
                db.Open();
                using var cmd = db.CreateCommand();
                cmd.CommandText = """
                    PRAGMA page_size=4096;
                    CREATE TABLE metadata(name TEXT PRIMARY KEY,value TEXT NOT NULL);
                    CREATE TABLE tiles(zoom_level INTEGER,tile_column INTEGER,tile_row INTEGER,tile_data BLOB NOT NULL);
                    CREATE UNIQUE INDEX tile_index ON tiles(zoom_level,tile_column,tile_row);
                    """;
                cmd.ExecuteNonQuery();
                using var tx = db.BeginTransaction();
                cmd.Transaction = tx;
                cmd.CommandText = "INSERT INTO tiles VALUES($z,$x,$y,$bytes)";
                var z = cmd.Parameters.Add("$z", SqliteType.Integer);
                var x = cmd.Parameters.Add("$x", SqliteType.Integer);
                var y = cmd.Parameters.Add("$y", SqliteType.Integer);
                var data = cmd.Parameters.Add("$bytes", SqliteType.Blob);
                cmd.Prepare();
                double left = 1, right = 0, top = 1, bottom = 0;
                int count = 0, min = 22, max = 0;
                long size = 0;
                foreach (var item in EnumerateTiles(root, token))
                {
                    if (++count > expected.Tiles || item.Format != expected.Format ||
                        (size += item.File.Length) > expected.Bytes) throw new InvalidDataException();
                    var bytes = new byte[(int)item.File.Length];
                    using (var input = item.File.OpenRead())
                    {
                        input.ReadExactly(bytes);
                        if (input.ReadByte() != -1) throw new InvalidDataException();
                    }
                    if (!Raster(bytes) || (bytes[0] == 137) != (item.Format == "png")) throw new InvalidDataException();
                    int span = 1 << item.Z;
                    z.Value = item.Z;
                    x.Value = item.X;
                    y.Value = span - 1 - item.Y; // top-origin XYZ to bottom-origin TMS
                    data.Value = bytes;
                    cmd.ExecuteNonQuery();
                    min = Math.Min(min, item.Z);
                    max = Math.Max(max, item.Z);
                    // Independent XYZ layers may cover different areas. OSM renders
                    // the same extract repeatedly and selects its most detailed level.
                    if (boundsZoom == null || item.Z == boundsZoom)
                    {
                        left = Math.Min(left, item.X / (double)span);
                        right = Math.Max(right, (item.X + 1d) / span);
                        top = Math.Min(top, item.Y / (double)span);
                        bottom = Math.Max(bottom, (item.Y + 1d) / span);
                    }
                    if (count % 32 == 0) progress?.Report(count / (double)expected.Tiles);
                }
                if (count == 0 || count != expected.Tiles || size != expected.Bytes || left >= right || top >= bottom)
                    throw new InvalidDataException();
                static double Lat(double y) => Math.Atan(Math.Sinh(Math.PI * (1 - 2 * y))) * 180 / Math.PI;
                var bounds = FormattableString.Invariant($"{left * 360 - 180},{Lat(bottom)},{right * 360 - 180},{Lat(top)}");
                cmd.Parameters.Clear();
                cmd.CommandText = "INSERT INTO metadata VALUES($name,$value)";
                var k = cmd.Parameters.Add("$name", SqliteType.Text);
                var v = cmd.Parameters.Add("$value", SqliteType.Text);
                void Put(string key, string value)
                {
                    k.Value = key;
                    v.Value = value;
                    cmd.ExecuteNonQuery();
                }
                Put("name", name.Trim());
                Put("version", version.Trim());
                Put("bounds", bounds);
                Put("attribution", attribution.Trim());
                Put("format", expected.Format);
                Put("scheme", "tms");
                Put("minzoom", min.ToString(CultureInfo.InvariantCulture));
                Put("maxzoom", max.ToString(CultureInfo.InvariantCulture));
                token.ThrowIfCancellationRequested();
                tx.Commit();
            }, token);
            return await Import(tmp, token);
        }
        finally { File.Delete(tmp); }
    }
}
