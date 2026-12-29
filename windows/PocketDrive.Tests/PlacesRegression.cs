using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using PocketDrive.Server;

internal static class PlacesRegression
{
    private static void Benchmark(PhaseZeroServer server,Guid profile,Guid folder,Guid destination)
    {
        var path=Path.Combine(server.DataDirectory,"pocketdrive.db");
        using var db=new SqliteConnection(new SqliteConnectionStringBuilder { DataSource=path,Pooling=false }.ToString());
        db.Open();
        using var cmd=db.CreateCommand();
        cmd.CommandText="""
            BEGIN;
            CREATE TEMP TABLE synthetic AS WITH RECURSIVE seq(i) AS
              (SELECT 1 UNION ALL SELECT i+1 FROM seq WHERE i<100000)
              SELECT i,printf('deae0000-0000-0000-0000-%012d',i) id FROM seq;
            CREATE INDEX bench_ids ON synthetic(id);
            INSERT INTO media_assets(asset_id,profile_id,folder_id,source_key,name,relative_path,album,
              mime_type,size,sha256,captured_at,modified_at,created_at)
              SELECT id,$p,$f,id,'Synthetic','Test','Benchmark','image/jpeg',1,zeroblob(32),i,i,i FROM synthetic;
            INSERT INTO media_replicas(replica_id,asset_id,location_id,file_path,write_stamp,state,
              backed_up_at,verified_at,revision)
              SELECT id,id,$d,'Synthetic',0,'verified',0,1,i FROM synthetic;
            UPDATE media_location SET status='indexed',native_source='exif',
              native_lat=(CAST(substr(asset_id,-12) AS INTEGER)*739)%16000/100.0-80,
              native_lon=(CAST(substr(asset_id,-12) AS INTEGER)*3307)%36000/100.0-180
              WHERE asset_id LIKE 'deae0000%';
            COMMIT;
            """;
        cmd.Parameters.AddWithValue("$p",profile.ToString());
        cmd.Parameters.AddWithValue("$f",folder.ToString());
        cmd.Parameters.AddWithValue("$d",destination.ToString());
        cmd.ExecuteNonQuery();
        var q=new PlaceQuery(profile,Album:"Benchmark");
        var timer=Stopwatch.StartNew();
        var count=server.Places.Clusters(q,10).Sum(c=>c.Count);
        Check(count==100000,"Synthetic benchmark lost assets.");
        var overview=timer.ElapsedMilliseconds;
        List<double> times=[];
        for(int i=0;i<20;i++)
        {
            timer.Restart();
            var clusters=server.Places.Clusters(q with {Bounds=new(-5+i,70,5+i,80)},1);
            times.Add(timer.Elapsed.TotalMilliseconds);
            Check(clusters.Count>0,"Empty viewport.");
        }
        times.Sort();
        Console.WriteLine($"BENCH: 100k assets on {Environment.ProcessorCount} logical processors, world {overview} ms, 20 viewports median {times[10]:F1} ms, p95 {times[18]:F1} ms.");
    }
    private const string Api="/api/v1/places";
    private static void Check(bool good,string message)
    {
        if (!good) throw new InvalidOperationException(message);
    }

    // Synthetic 1x1 grayscale baseline JPEG. One DC category zero and one AC EOB code.
    private static byte[] Fixture(char north='N',char east='E',uint latitude=0,uint longitude=0,bool metadata=true)
    {
        var jpeg=new List<byte>{0xff,0xd8};
        void Segment(byte marker,byte[] bytes)
        {
            var size=bytes.Length+2;
            jpeg.AddRange([0xff,marker,(byte)(size>>8),(byte)size,..bytes]);
        }
        if (metadata)
        {
            using var data=new MemoryStream();
            using var w=new BinaryWriter(data);
            w.Write("Exif\0\0II"u8);
            w.Write((ushort)42);
            w.Write(8u);
            void Entry(ushort tag,ushort kind,uint count,uint value)
            {
                w.Write(tag); w.Write(kind); w.Write(count); w.Write(value);
            }
            w.Write((ushort)1); Entry(0x8825,4,1,26); w.Write(0u);
            w.Write((ushort)4);
            Entry(1,2,2,north); Entry(2,5,3,80); Entry(3,2,2,east); Entry(4,5,3,104);
            w.Write(0u);
            foreach (uint degree in new[]{latitude,longitude})
            {
                w.Write(degree); w.Write(1u); w.Write(0u); w.Write(1u); w.Write(0u); w.Write(1u);
            }
            Segment(0xe1,data.ToArray());
        }
        Segment(0xdb,[0,..Enumerable.Repeat((byte)1,64)]);
        Segment(0xc0,[8,0,1,0,1,1,1,0x11,0]);
        Segment(0xc4,[0,1,..new byte[16],0x10,1,..new byte[16]]);
        Segment(0xda,[1,1,0,0,63,0]);
        jpeg.AddRange([0x3f,0xff,0xd9]);
        return jpeg.ToArray();
    }

    private static async Task<Guid> Upload(HttpClient client, Guid destinationId,byte[] bytes,int index)
    {
        var id=Guid.NewGuid();
        var media=new { key="test:"+index,name="Synthetic"+index+".jpg",relativePath="Places/",album="Places",
            mimeType="image/jpeg",capturedAt=1767312000000L+index*3600000L,modifiedAt=1767312000000L,destinationId,operationId=id };
        var payload=new { size=bytes.Length,sha256=Convert.ToHexStringLower(SHA256.HashData(bytes)),media };
        using var create=await client.PostAsJsonAsync("/api/v1/transfers",payload);
        create.EnsureSuccessStatusCode();
        var path="/api/v1/transfers/"+id;
        if ((await create.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("state").GetString()!="complete")
        {
            using var chunk=await client.PutAsync(path+"/chunks/0",new ByteArrayContent(bytes));
            chunk.EnsureSuccessStatusCode();
            using var complete=await client.PostAsync(path+"/complete",null);
            complete.EnsureSuccessStatusCode();
        }
        return id;
    }

    private static async Task Eventually(Func<bool> condition)
    {
        for (int i=0;i<150;i++) { if (condition()) return; await Task.Delay(100); }
        throw new InvalidOperationException("Places worker did not finish.");
    }

    // Model the intermediate v4 preview in a second disposable directory.
    // The source is the synthetic loopback server, never a default installation.
    private static async Task UpgradePreview(PhaseZeroServer fixture, Guid asset)
    {
        var temp=Directory.CreateTempSubdirectory("PlacesMigration-");
        var path=Path.Combine(temp.FullName,"pocketdrive.db");
        static SqliteConnection Open(string file)
        {
            var connection=new SqliteConnection(new SqliteConnectionStringBuilder { DataSource=file,Pooling=false }.ToString());
            connection.Open();
            return connection;
        }
        try
        {
            using (var source=Open(Path.Combine(fixture.DataDirectory,"pocketdrive.db")))
            using (var copy=Open(path))
            {
                source.BackupDatabase(copy);
                using var sql=copy.CreateCommand();
                sql.CommandText="""
                    DROP INDEX places_regions;
                    ALTER TABLE place_cache DROP COLUMN region_state;
                    ALTER TABLE place_cache DROP COLUMN district;
                    ALTER TABLE place_cache DROP COLUMN city;
                    UPDATE places_preferences SET enabled=0,sync=0;
                    PRAGMA user_version=4;
                    """;
                sql.ExecuteNonQuery();
            }
            await using var upgraded=await PhaseZeroServer.StartAsync(temp.FullName,IPAddress.Loopback,0);
            using var db=Open(path);
            using var command=db.CreateCommand();
            command.CommandText="PRAGMA user_version";
            Check(Convert.ToInt32(command.ExecuteScalar())==5,"v4 migration did not commit.");
            command.CommandText="""
                SELECT count(*) FROM media_location l JOIN media_replicas r ON r.asset_id=l.asset_id
                LEFT JOIN place_cache c ON c.id=l.id
                WHERE l.asset_id=$asset AND action='manual' AND l.lat=13 AND l.lon=77 AND r.state='verified'
                  AND c.region_state IS NULL AND c.district IS NULL AND c.city IS NULL
                """;
            command.Parameters.AddWithValue("$asset",asset.ToString());
            Check(Convert.ToInt32(command.ExecuteScalar())>0,"Upgrade lost a manual override or verified replica.");
        }
        finally { temp.Delete(recursive:true); }
    }

    public static async Task Run(PhaseZeroServer server,HttpClient client,Guid destination)
    {
        var caps=await client.GetFromJsonAsync<JsonElement>(Api+"/capabilities");
        var profile=caps.GetProperty("profileId").GetGuid();
        var folder=caps.GetProperty("folderId").GetGuid();
        var service=server.Places;
        var settings=new PlacesSettings(Enabled:true,Sync:true,Suggestions:true);
        Check(!caps.GetProperty("enabled").GetBoolean() && !service.Settings(profile).Enabled,
            "Indexing or sharing defaulted to enabled.");
        Check((await client.GetAsync(Api+"/changes")).StatusCode==HttpStatusCode.Forbidden,"Sync opt-in bypassed.");
        var zero=await Upload(client,destination,Fixture(),0);
        var south=await Upload(client,destination,Fixture('S','W',10,179),1);
        var east=await Upload(client,destination,Fixture('S','E',10,179),2);
        var bad=await Upload(client,destination,Fixture('X','W'),3);
        var absent=await Upload(client,destination,Fixture(metadata:false),4);
        var same=await Upload(client,destination,Fixture(),5);
        var q=new PlaceQuery(profile,Album:"Places");
        service.Configure(profile,settings);
        await Eventually(()=>service.Count(q with {Section="all"})==6 && service.Count(q with {Section="pending"})==0);
        Check(service.Count(q)==4 && service.Photos(q).Count(x=>x.Latitude==0 && x.Longitude==0)==2,
            "Zero coordinates or identical logical assets lost.");
        Check(service.Photos(q with {Section="without"}).Single().AssetId==absent,"Missing GPS classification failed.");
        Check(service.Photos(q with {Section="failed"}).Single().AssetId==bad,"Invalid directions accepted.");
        var westEast=q with {Bounds=new(-20,175,1,-175),MediaType="photo",Availability="available"};
        Check(service.Count(westEast)==2 && service.Photos(westEast).Any(p=>p.Longitude==-179 && p.Latitude==-10),
            "Antimeridian or signed coordinates failed.");
        Check(service.Extent(westEast) is { West:179, East:-179 },"Crossing extent incorrect.");
        var clusters=service.Clusters(q,.01);
        Check(clusters.Count==3 && clusters.Sum(c=>c.Count)==4 && service.Clusters(q,360).Count==1,
            "Cluster split or density counts incorrect.");
        Check(PlacesService.DistanceKm(-10,-179,-10,179) is >218 and <220,"Distance calculation incorrect.");
        Check(service.Groups(q,"day").Sum(x=>x.Count)==4,"Timeline order or counts incorrect.");
        foreach (var period in new[] { "day", "month", "year" })
            foreach (var group in service.Groups(q,period))
                Check(service.Count(q with {CaptureDay=group.Name})==group.Count,"Timeline date selection diverged from the group.");
        Check(service.Count(q with { ProfileId=Guid.NewGuid() })==0,"Profile mismatch leaked photos.");
        Check(service.Edit(q,[zero,same],"manual",13,77,"Custom")==2,"Bulk edit count.");
        await Eventually(()=>service.Count(q with {Country="India"})==2);
        Check(service.Groups(q,"manual").Single().Name=="Custom","Manual grouping failed.");
        await UpgradePreview(server,zero);
        var regions=Path.GetTempFileName();
        try
        {
            File.WriteAllText(regions,"Synthetic\nstate\tTest state\t76,12 78,12 78,14 76,14 76,12\n"+
                "district\tTest district\t76,12 78,12 78,14 76,14 76,12\n"+
                "city\tTest city\t76,12 78,12 78,14 76,14 76,12");
            service.SetRegions(regions);
            var match=q with { State="Test state",District="Test district",City="Test city" };
            await Eventually(()=>service.Count(match)==2);
            Check(service.Groups(match,"district").Single().Count==2 &&
                  service.Groups(q,"state").Single().Name=="Test state" &&
                  service.Groups(q,"city").Single().Name=="Test city","Regional browsing failed.");
            service.SetRegions(null);
            Check(service.Count(match)==0,"Stale regional cache remained after removal.");
        }
        finally { File.Delete(regions); }
        Check(service.Count(q with {Bounds=new(-1,-1,1,1)})==0,"Manual move dropped spatial update.");
        var saved=new SavedPlace(Guid.NewGuid(),"Custom",13,77,1);
        service.Save(profile,saved);
        Check(service.Saved(profile).Single()==saved && service.Count(q with {Near=saved})==2,"Radius filter mismatch.");
        service.DeleteSaved(profile,saved.Id);
        service.Rescan(profile,rebuild:true);
        await Eventually(()=>service.Count(q with {Section="pending"})==0);
        Check(service.Count(q with {Source="manual",Search="Cust"})==2,"Rebuild lost manual edits.");
        service.GenerateTrips(profile,48,500,2,30);
        Check(service.Trips(profile).Any(t=>t.Automatic),"Trip suggestion missing.");
        var trip=service.CreateTrip(q,[zero,same],"Synthetic trip");
        service.RenameTrip(profile,trip,"Changed");
        service.ChangeTrip(q,[same],trip,false);
        Check(service.Count(q with {TripId=trip})==1,"Trip member removal failed.");
        service.GenerateTrips(profile);
        Check(service.Trips(profile).Any(t=>t.Name=="Changed" && t.Count==1),"User trip edits lost.");
        service.DeleteTrip(profile,trip);
        var changes=await client.GetFromJsonAsync<JsonElement>(Api+"/changes?limit=1");
        Check(changes.GetProperty("hasMore").GetBoolean(),"Missing page continuation.");
        var page=await client.GetFromJsonAsync<JsonElement>(Api+"/changes");
        var revision=page.GetProperty("items").EnumerateArray().Single(i=>i.GetProperty("assetId").GetGuid()==zero)
            .GetProperty("revision").GetInt64();
        var url=Api+"/media/"+zero+"/location";
        Check((await client.PostAsJsonAsync(url,new {baseRevision=revision,action="manual",latitude=91,longitude=0}))
            .StatusCode==HttpStatusCode.BadRequest,"Invalid latitude accepted.");
        var edit=new {baseRevision=revision,action="hidden"};
        (await client.PostAsJsonAsync(url,edit)).EnsureSuccessStatusCode();
        Check((await client.PostAsJsonAsync(url,edit)).StatusCode==HttpStatusCode.Conflict,"Stale edit accepted.");
        var delta=await client.GetFromJsonAsync<JsonElement>(Api+"/changes?after="+page.GetProperty("next").GetInt64());
        var hidden=delta.GetProperty("items").EnumerateArray().Single(x=>x.GetProperty("assetId").GetGuid()==zero);
        Check(hidden.GetProperty("latitude").ValueKind==JsonValueKind.Null && hidden.GetProperty("placeName").ValueKind==JsonValueKind.Null,
            "A hidden location was disclosed.");
        Check(service.Edit(q with {Section="hidden"},[zero],"clear")==1 &&
            service.Photos(q).Single(x=>x.AssetId==zero).Latitude==0,"Restore EXIF failed.");
        Check((await client.GetByteArrayAsync("/api/v1/media/"+zero+"/download")).SequenceEqual(Fixture()),"Location edit changed bytes.");
        service.Configure(profile,settings with {ExcludedFolders=[folder]});
        Check(service.Count(q)==0 && (await client.GetAsync(Api+"/changes")).StatusCode==HttpStatusCode.Forbidden,
            "Excluded folder disclosed.");
        service.Configure(profile,settings);
        var added=await Upload(client,destination,Fixture('N','W',5,10),6);
        await Eventually(()=>service.Photos(q).Any(p=>p.AssetId==added));
        service.Clear(profile,true);
        Check(!service.Settings(profile).Enabled && service.Count(q)==1,"Clear failed to stop or retain manual edits.");
        service.Clear(profile,false);
        Check(service.Count(q)==0,"Clear retained indexed coordinates.");
        Console.WriteLine("PASS: Places GPS reader, opt-in, discovery, verified uploads, spatial identity, grouping, edits, sync CAS and privacy.");
        if (Environment.GetEnvironmentVariable("POCKETDRIVE_PLACES_BENCHMARK")=="1")
            Benchmark(server,profile,folder,destination);
    }
}
