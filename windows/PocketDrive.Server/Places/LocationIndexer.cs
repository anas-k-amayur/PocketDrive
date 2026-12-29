namespace PocketDrive.Server;

public sealed partial class PlacesService
{
    private int discover = 1;
    internal void Wake()
    {
        try { wake.Release(); }
        catch (SemaphoreFullException) { }
    }

    // Initial enumeration is separate from subsequent verified-replica insert triggers.
    private async Task DiscoverAsync()
    {
        long last = 0;
        if (!Read(s => s.Int("SELECT EXISTS(SELECT 1 FROM places_preferences WHERE enabled OR sync)") == 1)) return;
        while (!ct.IsCancellationRequested)
        {
            var ids = Read(s => s.Query($"""
                SELECT a.rowid,a.asset_id FROM media_assets a {AssetScope}
                WHERE a.rowid>$last AND (p.enabled OR p.sync) AND {Included}
                AND NOT EXISTS(SELECT 1 FROM media_location l WHERE a.asset_id=l.asset_id)
                AND EXISTS(SELECT 1 FROM media_replicas r WHERE r.asset_id=a.asset_id AND r.state IN ('verified','missing'))
                ORDER BY a.rowid LIMIT 256
                """, r => (Row:r.GetInt64(0), Id:r.GetString(1)), ("last", last)), ct);
            if (ids.Count == 0) return;
            last = ids[^1].Row;
            Write(s => s.Execute("""
                INSERT OR IGNORE INTO media_location(asset_id) SELECT value FROM json_each($ids)
                """, ("ids", System.Text.Json.JsonSerializer.Serialize(ids.Select(i => i.Id)))));
            await Task.Delay(busy() ? 250 : 8, ct);
        }
    }

    private async Task IndexAsync()
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    if (Interlocked.Exchange(ref discover, 0) == 1) await DiscoverAsync();
                    if (busy()) { await Task.Delay(1000,ct); continue; }
                    var jobs = Read(s => s.Query($"""
                        SELECT a.asset_id,a.mime_type,a.sha256,l.revision,l.attempts
                        FROM media_location l JOIN media_assets a ON a.asset_id=l.asset_id {AssetScope}
                        WHERE (l.status IN ('pending','unavailable') OR (l.status='failed' AND l.attempts<4))
                        AND l.next_retry<=unixepoch() AND l.action<>'removed' AND p.enabled=1 AND p.paused=0
                        AND {Included} AND EXISTS(SELECT 1 FROM media_replicas r WHERE r.asset_id=l.asset_id AND r.state='verified')
                        LIMIT 32
                        """, r => (Id:r.GetGuid(0),Mime:r.GetString(1),Hash:r.GetString(2),Rev:r.GetInt64(3),Attempts:r.GetInt32(4))),ct);
                    foreach (var job in jobs)
                    {
                        if (busy() || ct.IsCancellationRequested || Volatile.Read(ref discover) == 1) break;
                        LocationReading reading;
                        try { reading = LocationReader.Read(media.ResolveReadableLivePath(job.Id, forIndex:true), job.Mime); }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        {
                            reading = new("unavailable");
                        }
                        if (ct.IsCancellationRequested) return;
                        // Compare revision and current consent again before committing an asynchronous read.
                        var retry = reading.Status is "failed" or "unavailable";
                        Write(s => s.Execute($"""
                            UPDATE media_location SET
                              native_lat=CASE WHEN $retry THEN native_lat ELSE $lat END,
                              native_lon=CASE WHEN $retry THEN native_lon ELSE $lon END,
                              native_source=CASE WHEN $retry THEN native_source ELSE $source END,
                              altitude=CASE WHEN $retry THEN altitude ELSE $alt END,
                              accuracy=CASE WHEN $retry THEN accuracy ELSE $accuracy END,
                              gps_time=CASE WHEN $retry THEN gps_time ELSE $gps END,
                              capture=CASE WHEN $retry THEN capture ELSE $capture END,
                              utc_offset=CASE WHEN $retry THEN utc_offset ELSE $offset END,
                              indexed_at=unixepoch(),metadata_version=1,source_revision=$sha,status=$status,
                              attempts=attempts+1,next_retry=unixepoch()+$delay
                            WHERE asset_id=$id AND revision=$rev AND EXISTS(
                              SELECT 1 FROM media_assets a {AssetScope} WHERE a.asset_id=$id AND a.sha256=$sha
                                AND p.enabled=1 AND p.paused=0 AND {Included})
                            """, ("retry",retry), ("lat",reading.Latitude), ("lon",reading.Longitude),
                            ("source",reading.Source), ("alt",reading.Altitude), ("accuracy",reading.Accuracy),
                            ("gps",reading.GpsTime), ("capture",reading.Capture), ("offset",reading.Offset),
                            ("sha",job.Hash), ("status",reading.Status), ("delay",5 << Math.Min(6,job.Attempts)),
                            ("id",job.Id), ("rev",job.Rev)));
                        await Task.Delay(5,ct);
                    }

                    var geocoded = GeocodeBatch();
                    if (!geocoded && jobs.Count == 0) await wake.WaitAsync(TimeSpan.FromSeconds(30), ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
                catch (Exception)
                {
                    Interlocked.Exchange(ref discover,1);
                    await Task.Delay(TimeSpan.FromSeconds(30), ct);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private bool GeocodeBatch()
    {
        var data=Regions;
        var version=data.Version;
        var items = Read(s => s.Query($"""
            SELECT l.id,l.lat,l.lon FROM media_location l JOIN media_assets a ON a.asset_id=l.asset_id {AssetScope}
            WHERE geocoded=0 AND lat IS NOT NULL AND l.status<>'deleted' AND p.identify=1
              AND (p.enabled OR p.sync) AND p.paused=0 AND {Included} LIMIT 80
            """, r => (Id:r.GetInt64(0),Lat:r.GetDouble(1),Lon:r.GetDouble(2))),ct);
        if (items.Count == 0) return false;
        var names = items.Select(i =>
        {
            var region=data.Lookup(i.Lat,i.Lon);
            return (i, World.CountryAt(i.Lat,i.Lon), region.Label ?? World.CityAt(i.Lat,i.Lon), region);
        }).ToArray();
        Write(s =>
        {
            if (Regions!=data) return 0;
            foreach (var (i,country,town,region) in names)
                s.Execute($"""
                    INSERT INTO place_cache(id,country,town,dataset,region_state,district,city)
                    SELECT l.id,$country,$town,$dataset,$state,$district,$city FROM media_location l JOIN media_assets a ON l.asset_id=a.asset_id
                    {AssetScope} WHERE l.id=$id AND lat=$lat AND lon=$lon AND p.identify=1 AND (p.enabled OR p.sync)
                    AND p.paused=0 AND {Included}
                    ON CONFLICT(id) DO UPDATE SET country=excluded.country,town=excluded.town,dataset=excluded.dataset,
                        region_state=excluded.region_state,district=excluded.district,city=excluded.city;
                    UPDATE media_location SET geocoded=$dataset WHERE id=$id AND lat=$lat AND lon=$lon
                      AND EXISTS(SELECT 1 FROM place_cache WHERE id=$id AND dataset=$dataset);
                    """, ("id",i.Id), ("country",country), ("town",town), ("state",region.State),
                      ("district",region.District), ("city",region.City), ("dataset",version), ("lat",i.Lat), ("lon",i.Lon));
            return 0;
        });
        return true;
    }
}
