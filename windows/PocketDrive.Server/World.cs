using System.Globalization;

namespace PocketDrive.Server;

public static class World
{
    public sealed record Town(Point Center, string Name, string Country);
    private static IEnumerable<Town> LoadTowns()
    {
        using var reader = new StreamReader(typeof(World).Assembly.GetManifestResourceStream("towns.tsv")!);
        while (reader.ReadLine() is { } line)
        {
            var parts = line.Split('\t');
            yield return new(new Point(int.Parse(parts[0]) / 10000d, int.Parse(parts[1]) / 10000d),
                parts[2] + (parts[3].Length == 0 ? "" : ", " + parts[3]), parts[4]);
        }
    }
    private static readonly Lazy<ILookup<int, Town>> Bands =
        new(() => LoadTowns().ToLookup(t => (int)Math.Floor(t.Center.Latitude)));
    public static IEnumerable<Town> Towns => Bands.Value.SelectMany(b => b);
    public static string? CityAt(double latitude, double longitude)
    {
        var best = Math.Pow(Math.Sin(15 / 12742d), 2);
        const double rad = Math.PI / 180;
        string? label = null;
        for (var i = (int)Math.Floor(latitude - .14); i <= (int)Math.Floor(latitude + .14); i++)
        foreach (var t in Bands.Value[i])
        {
            var p = t.Center;
            var h = Math.Pow(Math.Sin((p.Latitude - latitude) * rad / 2), 2)
                + Math.Cos(latitude * rad) * Math.Cos(p.Latitude * rad)
                * Math.Pow(Math.Sin((p.Longitude - longitude) * rad / 2), 2);
            if (h < best) { best = h; label = "≈ " + t.Name; }
        }
        return label;
    }
    public readonly record struct Point(double Latitude, double Longitude);
    public sealed record Country(string Name, IReadOnlyList<IReadOnlyList<Point>> Rings);

    public static IReadOnlyList<Country> Countries { get; } = Load();
    private static IReadOnlyList<Country> Load()
    {
        using var reader = new StreamReader(typeof(World).Assembly.GetManifestResourceStream("world.tsv")!);
        var result = new List<Country>();
        while (reader.ReadLine() is { } line)
        {
            var parts = line.Split('\t');
            var rings = parts.Skip(1).Select(r => (IReadOnlyList<Point>)r.Split(' ').Select(pair =>
            {
                var xy = pair.Split(',');
                return new Point(int.Parse(xy[1], CultureInfo.InvariantCulture) / 10000d,
                    int.Parse(xy[0], CultureInfo.InvariantCulture) / 10000d);
            }).ToArray()).ToArray();
            result.Add(new Country(parts[0], rings));
        }
        return result;
    }

    private static readonly Lazy<(Country Country, double South, double North, double West, double East)[]> Index =
        new(() => Countries.Select(c =>
        {
            var p = c.Rings.SelectMany(r => r).ToArray();
            return (c, p.Min(v => v.Latitude), p.Max(v => v.Latitude), p.Min(v => v.Longitude), p.Max(v => v.Longitude));
        }).ToArray());

    public static string? CountryAt(double latitude, double longitude)
    {
        foreach (var (country, south, north, west, east) in Index.Value)
        {
            if (latitude < south || latitude > north || longitude < west || longitude > east) continue;
            var inside = false;
            foreach (var ring in country.Rings)
            {
                var a = ring[^1];
                foreach (var b in ring)
                {
                    if ((a.Latitude > latitude) != (b.Latitude > latitude) &&
                        longitude < (b.Longitude - a.Longitude) * (latitude - a.Latitude) /
                        (b.Latitude - a.Latitude) + a.Longitude) inside = !inside;
                    a = b;
                }
            }
            if (inside) return country.Name;
        }
        return null;
    }
}
