using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace PocketDrive.Server;

public sealed partial class PlacesService
{
    public static double DistanceKm(double lat1, double lon1, double lat2, double lon2)
    {
        const double rad = Math.PI / 180;
        var h = Math.Pow(Math.Sin((lat2-lat1)*rad/2),2) + Math.Cos(lat1*rad)*Math.Cos(lat2*rad)
            * Math.Pow(Math.Sin((lon2-lon1)*rad/2),2);
        return 12742 * Math.Asin(Math.Sqrt(Math.Clamp(h,0,1)));
    }

    private sealed record Filter(string Sql, List<(string,object?)> Bindings)
    {
        public (string,object?)[] Args(params (string,object?)[] extra) => [..Bindings, ..extra];
    }

    // Build all views and edit selections from the same scoped rows. A replica contributes
    // availability, never another point. Only fixed clauses are composed into SQL.
    private Filter Select(PlaceQuery q, Guid[]? ids = null)
    {
        List<(string,object?)> args = [("profile",q.ProfileId)];
        List<string> where = [Included, "a.profile_id=$profile", "l.status<>'deleted'",
            "EXISTS(SELECT 1 FROM media_replicas r WHERE r.asset_id=a.asset_id AND r.state IN ('verified','missing'))"];
        void Match(string? expr,string key,object? value)
        {
            if (expr is null || value is null || value is "" or "all") return;
            where.Add(expr);
            args.Add((key,value));
        }
        where.Add(q.Section switch
        {
            "without" => "l.status='none' AND l.lat IS NULL AND l.action NOT IN ('hidden','removed')",
            "failed" => "l.status IN ('corrupt','denied','unavailable','unsupported','failed') AND l.action NOT IN ('hidden','removed')",
            "pending" => "l.status='pending' AND l.action NOT IN ('hidden','removed')",
            "hidden" => "l.action IN ('hidden','removed')",
            "all" => "l.action NOT IN ('hidden','removed')",
            _ => "l.lat IS NOT NULL"
        });
        if (ids != null) Match("a.asset_id IN (SELECT value FROM json_each($ids))", "ids",JsonSerializer.Serialize(ids));
        Match("a.folder_id=$folder", "folder", q.FolderId);
        Match("a.origin_device_id=$device", "device", q.DeviceId);
        Match("a.album=$album", "album", q.Album);
        Match("a.asset_id IN (SELECT m.asset_id FROM trip_members m JOIN place_trips t ON t.id=m.trip_id WHERE t.profile_id=$profile AND m.trip_id=$trip)","trip",q.TripId);
        Match("EXISTS(SELECT 1 FROM media_replicas r WHERE r.asset_id=a.asset_id AND r.location_id=$location AND r.state IN ('verified','missing'))","location",q.LocationId);
        Match("coalesce(l.capture,a.captured_at)>=$from", "from", q.From);
        Match("coalesce(l.capture,a.captured_at)<$until", "until", q.Until);
        if (q.CaptureDay is { Length: 4 or 7 or 10 } day)
            Match("strftime('%Y-%m-%d',nullif(coalesce(l.capture,a.captured_at),0)/1000,'unixepoch',coalesce(l.utc_offset,'+00:00')) LIKE $day",
                "day", day+"%");
        Match("c.country=$country", "country", q.Country);
        Match("c.region_state=$state", "state", q.State);
        Match("c.district=$district", "district", q.District);
        Match("c.city=$city", "city", q.City);
        Match("coalesce(l.place_name,c.town,c.country)=$place", "place", q.Place);
        Match("($type='video')=(a.mime_type LIKE 'video/%')", "type", q.MediaType);
        if (q.Source=="original") where.Add("l.source IN ('exif','video')");
        else Match("l.source=$source", "source",q.Source);
        if (!string.IsNullOrWhiteSpace(q.Search))
        {
            var term = q.Search.Trim().Replace("\\","\\\\").Replace("%","\\%").Replace("_","\\_");
            Match("""
                (a.name LIKE $search ESCAPE '\' OR a.album LIKE $search ESCAPE '\'
                    OR l.place_name LIKE $search ESCAPE '\' OR c.town LIKE $search ESCAPE '\'
                    OR c.country LIKE $search ESCAPE '\')
                ""","search","%"+term+"%");
        }
        if (q.Bounds is { } b)
        {
            args.AddRange([("s",b.South), ("w",b.West), ("n",b.North), ("e",b.East)]);
            var join = b.West > b.East ? "OR" : "AND";
            where.Add($"l.lat BETWEEN $s AND $n AND (l.lon>=$w {join} l.lon<=$e)");
            if (rtree && (b.South > -85 || b.North < 85 || b.West > -180 || b.East < 180))
                where.Add($"""
                    l.id IN (SELECT id FROM place_bounds WHERE max_lat>=$s AND min_lat<=$n
                      AND (max_lon>=$w {join} min_lon<=$e))
                    """);
        }
        if (q.Near is { } near)
        {
            args.AddRange([("nearLat",near.Latitude), ("nearLon",near.Longitude), ("km",near.RadiusKm)]);
            where.Add("l.lat BETWEEN $nearLat-$km/110 AND $nearLat+$km/110 AND km(l.lat,l.lon,$nearLat,$nearLon)<=$km");
        }
        var availability = q.Availability switch
        {
            "multiple" => "WHERE copies>1",
            "available" or "offline" or "missing" => "WHERE availability=$availability",
            _ => ""
        };
        if (availability.Contains('$')) args.Add(("availability",q.Availability));
        // Keep viewport lookups driven by the spatial index. With a profile-first
        // join SQLite can rescan the full set of R-tree candidates for each asset.
        var assetJoin = q.Bounds == null ? "JOIN" : "CROSS JOIN";
        return new($"""
            WITH scoped AS (
              SELECT l.id,a.asset_id,a.name,a.album,coalesce(l.capture,a.captured_at) AS captured,l.lat,l.lon,
                 l.source,c.country,c.region_state,c.district,c.city,coalesce(l.place_name,c.town) AS place,l.action,l.status,l.utc_offset,
                 (SELECT count(*) FROM media_replicas r JOIN storage_locations d ON r.location_id=d.location_id
                   WHERE r.asset_id=a.asset_id AND r.state='verified' AND d.last_health='available') AS copies
              FROM media_location l {assetJoin} media_assets a ON l.asset_id=a.asset_id {AssetScope}
              LEFT JOIN place_cache c ON c.id=l.id AND p.identify=1
              WHERE {string.Join(" AND ",where)}
            ), classified AS (
              SELECT *, CASE WHEN copies>0 THEN 'available'
                       WHEN EXISTS(SELECT 1 FROM media_replicas r WHERE r.asset_id=scoped.asset_id AND r.state='verified')
                       THEN 'offline' ELSE 'missing' END availability FROM scoped
            ), matches AS (SELECT * FROM classified {availability})

            """,args);
    }

    public int Count(PlaceQuery query, CancellationToken ct = default) => Read(s =>
    {
        var f = Select(query);
        return s.Int(f.Sql+"SELECT count(*) FROM matches", f.Args());
    },ct);

    public int LocatedCount(PlaceQuery query, Guid[]? ids = null) => Read(s =>
    {
        var f = Select(query, ids);
        return s.Int(f.Sql+"SELECT count(lat) FROM matches", f.Args());
    });

    private const string BoundsSql = """
        min(lat),min(lon),max(lat),max(lon),min(CASE WHEN lon<0 THEN lon+360 ELSE lon END),
        max(CASE WHEN lon<0 THEN lon+360 ELSE lon END)
        """;

    private static GeoBounds Bounds(SqliteDataReader row,int start)
    {
        var west=row.GetDouble(start+1);
        var east=row.GetDouble(start+3);
        var shiftedWest=row.GetDouble(start+4);
        var shiftedEast=row.GetDouble(start+5);
        if (shiftedEast-shiftedWest < east-west && shiftedWest<=180 && shiftedEast>=180)
        {
            west=shiftedWest;
            east=shiftedEast-360;
        }
        return new(row.GetDouble(start),west,row.GetDouble(start+2),east);
    }

    public GeoBounds? Extent(PlaceQuery query, CancellationToken ct = default) => Read(s =>
    {
        var f=Select(query);
        return s.Query(f.Sql+"SELECT "+BoundsSql+" FROM matches WHERE lat IS NOT NULL HAVING count(*)>0",
            r=>Bounds(r,0),f.Args()).SingleOrDefault();
    },ct);

    public IReadOnlyList<PlacePhoto> Photos(PlaceQuery query, int offset=0,int limit=80,CancellationToken ct=default) =>
        Read(s =>
        {
            var f=Select(query);
            var order=query.Ascending?"ASC":"DESC";
            return s.Query(f.Sql+$"""
                SELECT asset_id,name,album,captured,lat,lon,source,country,place,status,availability,copies,action
                FROM matches ORDER BY captured {order},asset_id LIMIT $take OFFSET $skip
                """,r=>new PlacePhoto(r.GetGuid(0),r.GetString(1),r.GetString(2),r.GetInt64(3),
                Number(r,4), Number(r,5), r.GetString(6), Text(r,7), Text(r,8), r.GetString(9), r.GetString(10),
                r.GetInt32(11),r.GetString(12) is "hidden" or "removed"),
                f.Args(("take",Math.Clamp(limit,1,250)),("skip",Math.Max(0,offset))));
        },ct);

    public IReadOnlyList<PlaceCluster> Clusters(PlaceQuery query,double cellDegrees,CancellationToken ct=default) =>
        Read(s =>
        {
            var f=Select(query);
            var cell=double.IsFinite(cellDegrees) ? Math.Clamp(cellDegrees,1e-8,360) : 10d;
            while (true)
            {
                var result = s.Query(f.Sql+"""
                    SELECT min(lat),min(lon),max(lat),max(lon),avg(lat),avg(lon),min(asset_id),count(*),
                           sum(copies>0),sum(availability='offline'),sum(availability='missing'),sum(copies>1),
                           min(captured),max(captured)
                    FROM matches WHERE lat IS NOT NULL
                    GROUP BY cast((lat+90)/$cell AS INTEGER),cast((lon+180)/$cell AS INTEGER)
                    ORDER BY count(*) DESC LIMIT 2049
                    """,r=>new PlaceCluster(new(r.GetDouble(0),r.GetDouble(1),r.GetDouble(2),r.GetDouble(3)),
                    r.GetDouble(4),r.GetDouble(5),r.GetGuid(6),r.GetInt32(7),r.GetInt32(8),r.GetInt32(9),
                    r.GetInt32(10),r.GetInt32(11),r.GetInt64(12),r.GetInt64(13)), f.Args(("cell",cell)));
                if (result.Count<=2048) return result;
                cell *= 2;
                ct.ThrowIfCancellationRequested();
            }
        },ct);

    public IReadOnlyList<PlaceGroup> Groups(PlaceQuery query,string category,int offset=0,int limit=80,CancellationToken ct=default)
        => Read(s =>
        {
            var f=Select(query);
            var key=category switch
            {
                "country"=>"country",
                "state"=>"region_state",
                "district"=>"district",
                "city"=>"city",
                "manual"=>"CASE WHEN source='manual' THEN place END",
                "year"=>"CASE WHEN captured>0 THEN strftime('%Y',captured/1000,'unixepoch',coalesce(utc_offset,'+00:00')) END",
                "month"=>"CASE WHEN captured>0 THEN strftime('%Y-%m',captured/1000,'unixepoch',coalesce(utc_offset,'+00:00')) END",
                "day"=>"CASE WHEN captured>0 THEN strftime('%Y-%m-%d',captured/1000,'unixepoch',coalesce(utc_offset,'+00:00')) END",
                _=>"coalesce(place,country)"
            };
            var order=category switch
            {
                "recent" or "year" or "month" or "day"=>"max(captured) DESC",
                "frequent"=>"count(*) DESC",
                _=>"label COLLATE NOCASE"
            };
            return s.Query(f.Sql+$"""
                SELECT {key} AS label,min(asset_id),count(*),min(captured),max(captured),{BoundsSql}
                FROM matches WHERE lat IS NOT NULL AND label IS NOT NULL
                GROUP BY label ORDER BY {order},label LIMIT $take OFFSET $skip
                """,r=>new PlaceGroup(r.GetString(0),r.GetGuid(1),r.GetInt32(2),r.GetInt64(3),r.GetInt64(4),Bounds(r,5)),
                f.Args(("take",Math.Clamp(limit,1,250)),("skip",Math.Max(0,offset))));
        },ct);
}
