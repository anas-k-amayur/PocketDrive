using System.Buffers.Binary;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using PocketDrive.Server;

internal static class MapRegression
{
    private const string Catalog="/api/v1/maps/packages";

    // A 256x256 opaque, solid gray tile, generated from scan lines for each test.
    private static byte[] Png(byte gray = 155)
    {
        var data=new MemoryStream();
        data.Write([137,80,78,71,13,10,26,10]);
        void Write32(uint i)
        {
            Span<byte> bytes=stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(bytes,i);
            data.Write(bytes);
        }
        void Chunk(byte[] type,byte[] bytes)
        {
            Write32((uint)bytes.Length);
            data.Write(type);
            data.Write(bytes);
            uint crc=uint.MaxValue;
            foreach (var value in type.Concat(bytes))
            {
                crc^=value;
                for(int i=0;i<8;i++) crc=(crc>>1)^((crc&1)>0?0xedb88320u:0u);
            }
            Write32(~crc);
        }
        Chunk("IHDR"u8.ToArray(),[0,0,1,0,0,0,1,0,8,0,0,0,0]);
        var buffer=new MemoryStream();
        using (var z=new ZLibStream(buffer,CompressionLevel.Fastest,true))
            for(int i=0;i<256;i++) z.Write([0,..Enumerable.Repeat(gray,256)]);
        Chunk("IDAT"u8.ToArray(),buffer.ToArray());
        Chunk("IEND"u8.ToArray(),[]);
        return data.ToArray();
    }

    private static void Fixture(string path,byte[] tile,string version)
    {
        using var db=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=path,Pooling=false}.ToString());
        db.Open();
        using var cmd=db.CreateCommand();
        cmd.CommandText="""
            CREATE TABLE metadata(name TEXT PRIMARY KEY,value TEXT);
            CREATE TABLE tiles(zoom_level INTEGER,tile_column INTEGER,tile_row INTEGER,tile_data BLOB,
              PRIMARY KEY(zoom_level,tile_column,tile_row));
            INSERT INTO metadata VALUES('name','Synthetic'),('format','png'),('attribution','Generated fixture'),
              ('version',$version),('bounds','0,0,180,85');
            INSERT INTO tiles VALUES(1,1,1,$tile);
            """;
        cmd.Parameters.AddWithValue("$version",version);
        cmd.Parameters.AddWithValue("$tile",tile);
        cmd.ExecuteNonQuery();
    }

    private static void Check(bool good,string message)
    {
        if (!good) throw new InvalidOperationException(message);
    }

    public static async Task Run(PhaseZeroServer server,HttpClient client)
    {
        Check(World.CountryAt(13,77)=="India" && World.CountryAt(0,-40)==null,"Built-in world data unavailable.");
        var town=World.Towns.First();
        Check(World.CityAt(town.Center.Latitude,town.Center.Longitude)!=null,"Gazetteer lookup failed.");
        var maps=server.Maps;
        var area=Boundaries.Parse(System.Text.Encoding.UTF8.GetBytes(
            "Synthetic\nstate\tRegion\t0,0 4,0 4,4 0,4 0,0\ndistrict\tമല\t0,0 3,0 3,3 0,3 0,0\t1,1 2,1 2,2 1,2 1,1"));
        Check(area.At(.5,.5)=="മല, Region" && area.At(1.5,1.5)=="Region" && area.At(5,3)==null,
            "Regional overlap or hole classification failed.");
        var tile=Png();
        var first=Path.Combine(server.DataDirectory,"fixture.mbtiles");
        var second=Path.Combine(server.DataDirectory,"new.mbtiles");
        var bad=Path.Combine(server.DataDirectory,"bad.mbtiles");
        Fixture(first,tile,"1");
        Fixture(second,tile,"2");
        Fixture(bad,new byte[36],"3");
        var bytes=File.ReadAllBytes(first);
        var hash=Convert.ToHexStringLower(SHA256.HashData(bytes));
        var pkg=await maps.Import(first,default,expectedHash:hash);
        var xyz=Path.Combine(server.DataDirectory,"xyz");
        Directory.CreateDirectory(Path.Combine(xyz,"2","3"));
        File.WriteAllBytes(Path.Combine(xyz,"2","3","1.png"),tile);
        var source=maps.InspectRegion(xyz,default);
        var generated=await maps.BuildRegion(xyz,source,"Synthetic","1","Fixture",default);
        if (source.Tiles!=1 || maps.Tile(2,3,1)?.SequenceEqual(tile)!=true ||
            generated.Bounds[0]!=90 || generated.Bounds[2]!=180 || generated.Shared)
            throw new Exception("XYZ to MBTiles conversion failed.");
        var coarse = Png(53);
        var fallback = Path.Combine(server.DataDirectory,"overzoom");
        Directory.CreateDirectory(Path.Combine(fallback,"1","1"));
        Directory.CreateDirectory(Path.Combine(fallback,"17","131071"));
        File.WriteAllBytes(Path.Combine(fallback,"1","1","0.png"),coarse);
        File.WriteAllBytes(Path.Combine(fallback,"17","131071","0.png"),coarse);
        var newest = await maps.BuildRegion(fallback,maps.InspectRegion(fallback,default),"Overview","1","Fixture",default);
        var mixed = maps.ReadTiles(2,[(3,1),(2,1)],null,default).ToArray();
        Check(mixed.Length==2 && mixed[0].Levels==0 && mixed[0].Cells.Single()==(3,1) &&
            mixed[0].Data.SequenceEqual(tile) && mixed[1].Levels==1 && mixed[1].Cells.Single()==(2,1) &&
            mixed[1].Data.SequenceEqual(coarse),"Exact tile must precede magnified tiles across packages.");
        var parent = maps.ReadTiles(2,[(3,1),(-1,1),(2,0)],newest.Id,default).Single();
        Check(parent.Levels==1 && parent.Cells.Length==3 && parent.Data.SequenceEqual(coarse),
            "Parent grouping, package isolation or world wrap failed.");
        Check(!maps.ReadTiles(2,[(2,1)],generated.Id,default).Any() &&
            !maps.ReadTiles(6,[(-1,32)],newest.Id,default).Any() &&
            !maps.ReadTiles(7,[(-1,0)],newest.Id,default).Any(),"Overzoom leaked outside package, Y range or depth.");
        var high = maps.ReadTiles(22,[(-1,31),((1<<22)-1,0)],newest.Id,default).Single();
        Check(high.Levels==5 && high.Cells.Length==2 && high.Data.SequenceEqual(coarse) &&
            !maps.ReadTiles(23,[(-1,0)],newest.Id,default).Any(),"Maximum zoom fallback or TMS parent failed.");
        maps.Remove(newest.Id);
        maps.Remove(generated.Id);
        Check(await maps.Verify(pkg,default) && pkg.Id==hash && pkg.MinZoom==1 && pkg.MaxZoom==1,
            "Map verification or coverage failed.");
        Check(maps.Tile(1,1,0)!.SequenceEqual(tile) && maps.Tile(1,-1,0)!.SequenceEqual(tile)
            && maps.Tile(1,1,1)==null && maps.Tile(22,1,1)==null,"XYZ-to-TMS row conversion, wrapping or fallback failed.");
        Check(maps.Tile(1,1,0,pkg.Id)!.SequenceEqual(tile) && maps.Tile(1,1,0,"earth")==null &&
            maps.Tile(1,1,0,new string('a',64))==null,"Explicit basemap leaked tiles from another package.");
        var content=Catalog+"/"+pkg.Id+"/content";
        Check((await client.GetAsync(content)).StatusCode==HttpStatusCode.NotFound,"Private map shared.");
        maps.Share(pkg.Id,true);
        Check((await client.GetFromJsonAsync<JsonElement>(Catalog)).GetProperty("items").GetArrayLength()==1,
            "Shared map missing from catalog.");
        using var request=new HttpRequestMessage(HttpMethod.Get,content);
        request.Headers.Range=new(20,79);
        using var download=await client.SendAsync(request);
        Check(download.StatusCode==HttpStatusCode.PartialContent &&
            (await download.Content.ReadAsByteArrayAsync()).SequenceEqual(bytes[20..80]),"Map resume mismatch.");
        try { await maps.Import(bad,default,replaceId:pkg.Id); throw new Exception("Damaged tile accepted."); }
        catch (InvalidDataException) { }
        try { await maps.Import(first,default); throw new Exception("Duplicate map accepted."); }
        catch (InvalidOperationException) { }
        try { await maps.Import(second,default,replaceId:pkg.Id,expectedHash:hash); throw new Exception("Bad checksum accepted."); }
        catch (InvalidDataException) { }
        using var canceled=new CancellationTokenSource();
        canceled.Cancel();
        try { await maps.Import(second,canceled.Token,replaceId:pkg.Id); throw new Exception("Cancelled update committed."); }
        catch (OperationCanceledException) { }
        Check(maps.Installed.Single().Id==hash && await maps.Verify(pkg,default),"Failed update lost prior map.");
        var upgraded=await maps.Import(second,default,replaceId:pkg.Id);
        Check(upgraded.Version=="2" && !upgraded.Shared && maps.Installed.Count==1,"Map replacement failed.");
        maps.Remove(upgraded.Id);
        Check(maps.Tile(1,1,0)==null && maps.Installed.Count==0,"Map removal failed.");
        Console.WriteLine("PASS: world assets, local place lookup, MBTiles import, TMS addressing, integrity, replacement, rollback, sharing and Range.");
    }
}
