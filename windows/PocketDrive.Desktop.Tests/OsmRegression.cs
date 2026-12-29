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
        var data=maps.Tile(17,65536,65535,pkg.Id) ?? throw new Exception("OSM tile missing");
        using var stream = new MemoryStream(data);
        var img=BitmapFrame.Create(stream);
        var pixels=new int[256*256];
        img.CopyPixels(pixels,256*4,0);
        if (pixels.Distinct().Count()<8) throw new Exception("Blank OSM tile");
        maps.Remove(pkg.Id);
        File.WriteAllText(path,"<!DOCTYPE osm [<!ENTITY unsafe 'test'>]><osm/>");
        try { OfflineOsmBuilder.Prepare(path,default); throw new Exception("DTD accepted"); }
        catch (XmlException) { }
        Console.WriteLine("Local OpenStreetMap XML rendering, installation, privacy and validation tests passed.");
    }
}
