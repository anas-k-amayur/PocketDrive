using Microsoft.Win32;
using PocketDrive.Desktop.Places;
using PocketDrive.Server;
using System.IO;
using System.IO.Compression;
using System.Windows;
using System.Xml;

namespace PocketDrive.Desktop;

/// <summary>Render a small, user-provided OSM extract locally, then use the regular MBTiles installer.</summary>
internal static partial class OfflineOsmBuilder
{
    private const int MaxTiles = 1800;
    private const string Credit = "© OpenStreetMap contributors · ODbL · https://www.openstreetmap.org/copyright";
    internal enum Kind { Park, Lake, Stream, Building, Street, Main, Place }
    internal sealed record Feature(Kind Type, Point[] Nodes, string? Name);
    internal readonly record struct Key(int Z, int X, int Y);
    internal sealed record Plan(Dictionary<Key,List<Feature>> Tiles, int MaxZoom)
    {
        public int MinZoom => Tiles.Keys.Min(k => k.Z);
    }
    private static InvalidDataException Oversize() => new("Choose a smaller OpenStreetMap extract.");

    internal static async Task<string> InstallAsync(Window owner, OfflineMaps maps, CancellationToken token, Action<string> report)
    {
        var file = new OpenFileDialog { Filter = "OpenStreetMap XML|*.osm;*.osm.gz", Title = "Choose a small local OpenStreetMap extract" };
        if (file.ShowDialog(owner) != true) return "Cancelled.";
        var path = file.FileName;
        report("Reading local OpenStreetMap data…");
        var plan = await Task.Run(() => Prepare(path, token),token);
        token.ThrowIfCancellationRequested();
        var form = new MapForm(owner,"Build an offline street map");
        form.Label($"Create up to {plan.Tiles.Count:N0} tiles at zoom {plan.MinZoom}–{plan.MaxZoom} on this PC. Allow about {32 + (plan.Tiles.Count + 1) / 2:N0} MiB of free space for rendering and installation. Incomplete ways and relations are omitted.");
        form.Label("Use a licensed OpenStreetMap extract. Do not include private edits. Sharing is off until you explicitly allow it.");
        var name = form.Input("Map name","OpenStreetMap");
        name.MaxLength = 100;
        var version = form.Input("Version","1");
        version.MaxLength = 32;
        if (!form.Confirm("Build and install")) return "Cancelled.";
        await BuildAsync(plan,maps,name.Text,version.Text,token,new Progress<double>(p => report($"Rendering locally · {p:P0}")));
        return "Installed. Choose Show coverage on map to see the new area.";
    }

    internal static Plan Prepare(string path, CancellationToken token)
    {
        using var file = File.OpenRead(path);
        if (file.Length > 128L * 1024 * 1024) throw Oversize();
        using var zip = path.EndsWith(".gz",StringComparison.OrdinalIgnoreCase) ? new GZipStream(file,CompressionMode.Decompress,true) : null;
        using var xml = XmlReader.Create((Stream?)zip ?? file, new XmlReaderSettings {
            DtdProcessing=DtdProcessing.Prohibit, XmlResolver=null, MaxCharactersInDocument=128L*1024*1024,
            IgnoreWhitespace=true, IgnoreComments=true
        });
        if (xml.MoveToContent() != XmlNodeType.Element || xml.Name != "osm") throw new InvalidDataException();
        var nodes = new Dictionary<long,Point>();
        var features = new List<Feature>();
        int references = 0;
        long Id(string attr) => XmlConvert.ToInt64(xml.GetAttribute(attr) ?? throw new InvalidDataException());
        double Number(string attr) => XmlConvert.ToDouble(xml.GetAttribute(attr) ?? throw new InvalidDataException());
        while (xml.Read())
        {
            token.ThrowIfCancellationRequested();
            if (xml.Depth > 16) throw new InvalidDataException();
            if (xml.Depth!=1 || xml.NodeType!=XmlNodeType.Element || xml.Name is not ("node" or "way")) continue;
            var isNode = xml.Name == "node";
            Point location = default;
            if (isNode)
            {
                double lat=Number("lat"),lon=Number("lon");
                if (!(lat is >= -85.05112878 and <= 85.05112878 && lon is >= -180 and <= 180))
                    throw new InvalidDataException();
                location = new Point((lon+180)/360,Viewport.Y(lat));
                nodes.Add(Id("id"),location);
                if (nodes.Count>300000) throw Oversize();
            }
            if (xml.IsEmptyElement) continue;
            string? label=null;
            Kind? kind=null;
            bool incomplete=false;
            List<Point> points = [];
            while (xml.Read() && xml.Depth>1)
            {
                token.ThrowIfCancellationRequested();
                if (xml.Depth>16) throw new InvalidDataException();
                if (xml.Depth!=2 || xml.NodeType!=XmlNodeType.Element) continue;
                if (xml.Name=="nd" && !isNode)
                {
                    if (++references>800000 || points.Count>=12000) throw Oversize();
                    if (nodes.TryGetValue(Id("ref"),out var point)) points.Add(point);
                    else incomplete=true;
                }
                if (xml.Name!="tag") continue;
                var value=xml.GetAttribute("v");
                if (string.IsNullOrWhiteSpace(value)) continue;
                switch (xml.GetAttribute("k"))
                {
                    case "name" when value.Length<=96 && !value.Any(char.IsControl): label=value; break;
                    case "place" when isNode: kind=Kind.Place; break;
                    case "highway" when !isNode && value is not ("construction" or "proposed"):
                        kind=value is "motorway" or "trunk" or "primary" or "secondary" ? Kind.Main : Kind.Street; break;
                    case "building" when value!="no": kind=Kind.Building; break;
                    case "natural" when value=="water": kind=Kind.Lake; break;
                    case "waterway" when kind!=Kind.Lake: kind=Kind.Stream; break;
                    case "leisure" when value=="park":
                    case "landuse" when value is "forest" or "grass" or "recreation_ground": kind=Kind.Park; break;
                }
            }
            if (isNode && kind == Kind.Place && label!=null) features.Add(new(Kind.Place,[location],label));
            if (!isNode && !incomplete && kind.HasValue && points.Count>=2)
            {
                if (kind is Kind.Building or Kind.Lake or Kind.Park && (points.Count<4 || points[0]!=points[^1])) continue;
                features.Add(new(kind.Value,points.ToArray(),label));
            }
            if (features.Count>60000) throw Oversize();
        }
        if (features.Count==0) throw new InvalidDataException("No supported map features were found.");
        return PlanTiles(features,token);
    }

    private static Plan PlanTiles(List<Feature> features, CancellationToken token)
    {
        var tiles = new Dictionary<Key,List<Feature>>();
        var paths = features.OrderBy(f => f.Type).Select(f=>(Feature:f,
            Left:f.Nodes.Min(p=>p.X), Right:f.Nodes.Max(p=>p.X), Top:f.Nodes.Min(p=>p.Y), Bottom:f.Nodes.Max(p=>p.Y))).ToArray();
        long cost = 0;
        for (var zoom=11; zoom<=17; zoom++)
        {
            int n=1<<zoom;
            int Tile(double v) => Math.Clamp((int)(v*n),0,n-1);
            var level = new Dictionary<Key,List<Feature>>();
            foreach (var item in paths)
            {
                token.ThrowIfCancellationRequested();
                var feature = item.Feature;
                if (feature.Type==Kind.Building && zoom<15) continue;
                for (int x=Tile(item.Left); x<=Tile(item.Right); x++)
                for (int y=Tile(item.Top); y<=Tile(item.Bottom); y++)
                {
                    Key key = new(zoom,x,y);
                    if (!level.TryGetValue(key,out var list)) level[key]=list=[];
                    cost += feature.Nodes.Length;
                    if (tiles.Count+level.Count>MaxTiles || cost>12000000 || list.Count>=20000)
                    {
                        if (zoom<=14 || tiles.Count==0) throw Oversize();
                        return new(tiles,zoom-1);
                    }
                    list.Add(feature);
                }
            }
            foreach (var pair in level) tiles.Add(pair.Key,pair.Value);
        }
        return new(tiles,17);
    }
}
