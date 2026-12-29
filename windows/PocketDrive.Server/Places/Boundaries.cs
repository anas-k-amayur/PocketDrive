using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace PocketDrive.Server;

/// <summary>Small regional WGS84 datasets, one polygon per line. Rings use even/odd fill.</summary>
public sealed class Boundaries
{
    private static readonly string[] Levels = ["state","district","city","town","village","locality"];
    private sealed record Area(int Level,string Name,GeoBounds Box,World.Point[][] Rings)
    {
        public bool Contains(double lat,double lon)
        {
            if (lat<Box.South || lat>Box.North || lon<Box.West || lon>Box.East) return false;
            var inside=false;
            foreach (var ring in Rings)
            {
                var a=ring[^1];
                foreach (var b in ring)
                {
                    if ((a.Latitude>lat)!=(b.Latitude>lat) &&
                        lon < (b.Longitude-a.Longitude)*(lat-a.Latitude)/(b.Latitude-a.Latitude)+a.Longitude)
                        inside=!inside;
                    a=b;
                }
            }
            return inside;
        }
    }

    private readonly ILookup<int,Area> bands;
    public int Version { get; }
    public string Credit { get; }
    public IEnumerable<string> Names { get; }
    private Boundaries(List<Area> areas,string credit,int version)
    {
        Credit=credit;
        Version=version;
        Names=areas.Select(a=>a.Name).Distinct().ToArray();
        // More detailed levels first. Prefer smaller bounding boxes within the same level.
        bands=areas.OrderByDescending(a=>a.Level)
            .ThenBy(a=>(a.Box.North-a.Box.South)*(a.Box.East-a.Box.West))
            .SelectMany(a=>Enumerable.Range((int)Math.Floor(a.Box.South),
                1+(int)Math.Floor(a.Box.North)-(int)Math.Floor(a.Box.South)),(area,band)=>(area,band))
            .ToLookup(p=>p.band,p=>p.area);
    }
    internal static Boundaries Empty { get; }=new([],"",1);
    public string? At(double lat,double lon) => Lookup(lat,lon).Label;
    internal readonly record struct Match(string? Label,string? State,string? District,string? City);
    internal Match Lookup(double lat,double lon)
    {
        var band=(int)Math.Floor(lat);
        if (!bands.Contains(band)) return default;
        var matched=bands[band].Where(a=>a.Contains(lat,lon)).DistinctBy(a=>a.Level).ToArray();
        if (matched.Length==0) return default;
        string? Part(int level) => matched.FirstOrDefault(a=>a.Level==level)?.Name;
        return new(string.Join(", ",matched.Select(a=>a.Name).Distinct()),Part(0),Part(1),Part(2));
    }
    public static Boundaries Parse(byte[] bytes)
    {
        if (bytes.Length is 0 or > 4194304) throw new InvalidDataException();
        using var reader=new StringReader(new UTF8Encoding(false,true).GetString(bytes));
        var credit=reader.ReadLine()?.TrimStart('\ufeff');
        static bool Valid(string? name,int max) => !string.IsNullOrWhiteSpace(name) &&
            name.Length<=max && !name.Any(char.IsControl);
        if (!Valid(credit,240)) throw new InvalidDataException();
        var areas=new List<Area>();
        int points=0;
        while (reader.ReadLine() is {} line)
        {
            if (line.Length==0) continue;
            if (line.Length>262144 || areas.Count>=4096) throw new InvalidDataException();
            var fields=line.Split('\t');
            int level=Array.IndexOf(Levels,fields[0]);
            if (level<0 || fields.Length<3 || !Valid(fields[1],120)) throw new InvalidDataException();
            var rings=fields.Skip(2).Select(ring=>ring.Split(' ').Select(pair=>
            {
                var xy=pair.Split(',');
                if (xy.Length!=2 || ++points>120000) throw new InvalidDataException();
                var lon=double.Parse(xy[0],NumberStyles.Float,CultureInfo.InvariantCulture);
                var lat=double.Parse(xy[1],NumberStyles.Float,CultureInfo.InvariantCulture);
                if (!LocationReader.Valid(lat,lon)) throw new InvalidDataException();
                return new World.Point(lat,lon);
            }).ToArray()).ToArray();
            if (rings.Any(r=>r.Length<4 || r[0]!=r[^1])) throw new InvalidDataException();
            var all=rings.SelectMany(r=>r).ToArray();
            var box=new GeoBounds(all.Min(p=>p.Latitude),all.Min(p=>p.Longitude),all.Max(p=>p.Latitude),all.Max(p=>p.Longitude));
            if (box.East-box.West>180 || box.North==box.South || box.West==box.East) throw new InvalidDataException();
            areas.Add(new(level,fields[1],box,rings));
        }
        if (areas.Count==0) throw new InvalidDataException();
        return new(areas,credit!,2+(BitConverter.ToInt32(SHA256.HashData(bytes))&0x3fffffff));
    }
    internal static byte[] Read(string path)
    {
        using var file=File.OpenRead(path);
        if (file.Length>4194304) throw new InvalidDataException();
        var bytes=new byte[file.Length];
        file.ReadExactly(bytes);
        return bytes;
    }
}

public sealed partial class PlacesService
{
    private string BoundaryFile => Path.Combine(Path.GetDirectoryName(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder(connectionString).DataSource)!,"boundaries.tsv");
    private volatile Boundaries boundaries=Boundaries.Empty;
    public Boundaries Regions => boundaries;
    public void SetRegions(string? file)
    {
        var dataset=Boundaries.Empty;
        if (file==null) File.Delete(BoundaryFile);
        else
        {
            var bytes=Boundaries.Read(file);
            dataset=Boundaries.Parse(bytes);
            var tmp=BoundaryFile+".tmp";
            try
            {
                File.WriteAllBytes(tmp,bytes);
                File.Move(tmp,BoundaryFile,true);
            }
            finally { File.Delete(tmp); }
        }
        boundaries=dataset;
        Write(s=>s.Execute("DELETE FROM place_cache"));
        Wake();
    }
}
