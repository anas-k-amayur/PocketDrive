using PocketDrive.Desktop;
using PocketDrive.Server;
using System.IO;
using System.Windows.Media.Imaging;
using System.Xml;

internal static class OsmRegression
{
    public static async Task Run(OfflineMaps maps,string root)
    {
        var path=Path.Combine(root,"generated.osm");
        File.WriteAllText(path,"""
            <osm version="0.6">
              <node id="1" lat="0.001" lon="0.001"/>
              <node id="2" lat="0.0015" lon="0.002"/>
              <node id="3" lat="0.002" lon="0.0015"/>
              <node id="4" lat="0.0021" lon="0.002"><tag k="place" v="village"/><tag k="name" v="Town"/></node>
              <way id="10"><nd ref="1"/><nd ref="2"/><tag k="highway" v="primary"/><tag k="name" v="Street"/></way>
              <way id="11"><nd ref="1"/><nd ref="3"/><tag k="waterway" v="stream"/></way>
              <way id="12"><nd ref="1"/><nd ref="2"/><nd ref="3"/><nd ref="1"/><tag k="building" v="yes"/></way>
            </osm>
            """);
        var src=File.ReadAllBytes(path);
        var plan=OfflineOsmBuilder.Prepare(path,default);
        var pkg=await OfflineOsmBuilder.BuildAsync(plan,maps,"Synthetic","1",default);
        if (pkg.Shared || pkg.MinZoom!=11 || pkg.MaxZoom!=17 || !pkg.Attribution.Contains("OpenStreetMap") ||
            !await maps.Verify(pkg,default) || !src.SequenceEqual(File.ReadAllBytes(path))) throw new Exception("OSM integrity");
        var width = 360d / (1 << 17);
        if (pkg.Bounds[0] != 0 || Math.Abs(pkg.Bounds[1]) > 1e-10 || pkg.Bounds[2] != width ||
            Math.Abs(pkg.Bounds[3] - width) > 1e-10)
            throw new Exception("Tiny OSM coverage must use the highest complete tile level.");
        var data=maps.Tile(17,65536,65535,pkg.Id) ?? throw new Exception("OSM tile missing");
        if (maps.ReadTiles(17, [(65537,65535), (65536,65534)], pkg.Id, default).Any())
            throw new Exception("A coarse OSM parent obscured neighboring map cells.");
        var child = maps.ReadTiles(18, [(131073,131071), (-131072,131070), (131074,131071)],
            pkg.Id, default).Single();
        if (child.Levels != 1 || !child.Data.SequenceEqual(data) ||
            !child.Cells.ToHashSet().SetEquals([(131073,131071), (-131072,131070)]))
            throw new Exception("Covered OSM child or wrapped sibling lost during magnification.");
        using var stream = new MemoryStream(data);
        var img=BitmapFrame.Create(stream);
        var pixels=new int[256*256];
        img.CopyPixels(pixels,256*4,0);
        if (pixels.Distinct().Count()<8) throw new Exception("Blank OSM tile");
        maps.Remove(pkg.Id);
        File.WriteAllText(path,"""
            <osm version="0.6">
              <node id="1" lat="0.001" lon="0.001"/>
              <node id="2" lat="0.0015" lon="0.003"/>
              <node id="3" lat="0.002" lon="0.0015"/>
              <way id="1"><nd ref="1"/><nd ref="2"/><nd ref="3"/><nd ref="1"/><tag k="building" v="yes"/></way>
            </osm>
            """);
        var buildings = OfflineOsmBuilder.Prepare(path, default);
        var tiny = await OfflineOsmBuilder.BuildAsync(buildings, maps, "Buildings", "1", default);
        if (buildings.MinZoom != 15 || tiny.MinZoom != 15 || tiny.MaxZoom != 17 ||
            tiny.Bounds[0] != 0 || tiny.Bounds[2] != 2 * width)
            throw new Exception("Building preview zoom and two-tile extent");
        maps.Remove(tiny.Id);
        var xyz = Path.Combine(root, "mixed-xyz");
        foreach (var z in new[] { 11, 16, 17 })
        {
            var origin = 1 << (z - 1);
            var column = Directory.CreateDirectory(Path.Combine(xyz, z.ToString(), origin.ToString()));
            File.WriteAllBytes(Path.Combine(column.FullName, $"{origin - 1}.png"), data);
        }
        var union = await maps.BuildRegion(xyz, maps.InspectRegion(xyz, default), "Mixed", "1", "Fixture", default);
        if (union.Bounds[0] != 0 || union.Bounds[2] != 360d / (1 << 11))
            throw new Exception("Independent XYZ coverage must include all zoom levels.");
        var focused = await maps.BuildRegion(xyz, maps.InspectRegion(xyz, default), "Focused", "1", "Fixture",
            default, boundsZoom: 17);
        if (maps.ReadTiles(17, [(65537,65535)], focused.Id, default).Any() ||
            maps.ReadTiles(17, [(65537,65535)], null, default).Single().Levels != 1)
            throw new Exception("An uncovered neighbor must remain available to another package.");
        maps.Remove(focused.Id);
        maps.Remove(union.Id);
        File.WriteAllText(path,"<!DOCTYPE osm [<!ENTITY unsafe 'test'>]><osm/>");
        try { OfflineOsmBuilder.Prepare(path,default); throw new Exception("DTD accepted"); }
        catch (XmlException) { }
        Console.WriteLine("Local OpenStreetMap XML rendering, installation, privacy and validation tests passed.");
    }
}
