namespace PocketDrive.Server;

public sealed partial class PlacesService
{
    public IReadOnlyList<PlaceTrip> Trips(Guid profile,int offset=0,PlaceQuery? filter=null) => Read(s =>
    {
        var f=Select(filter is null ? new(profile) : filter with { ProfileId=profile });
        return s.Query(f.Sql+"""
            SELECT t.id,t.name,count(*),min(captured),max(captured),t.automatic FROM place_trips t
              JOIN trip_members m ON t.id=m.trip_id JOIN matches v ON v.asset_id=m.asset_id
            WHERE t.profile_id=$profile GROUP BY t.id ORDER BY max(captured) DESC,t.id LIMIT 100 OFFSET $offset
            """,r=>new PlaceTrip(r.GetGuid(0),r.GetString(1),r.GetInt32(2),r.GetInt64(3),r.GetInt64(4),r.GetBoolean(5)),
            f.Args(("offset",Math.Max(offset,0))));
    });

    public void ClearTimeline(Guid profile) => Write(s =>
        s.Execute("DELETE FROM place_trips WHERE profile_id=$p",("p",profile)));

    public Guid CreateTrip(PlaceQuery query, Guid[]? ids,string name,bool split=false) => Write(s =>
    {
        var id=Guid.NewGuid();
        s.Execute("INSERT INTO place_trips VALUES($id,$p,$name,0)",("id",id),("p",query.ProfileId),("name",Name(name)));
        var f=Select(query,ids);
        s.Execute(f.Sql+"INSERT INTO trip_members SELECT $id,asset_id FROM matches WHERE lat IS NOT NULL",
            f.Args(("id",id)));
        if (s.Int("SELECT changes()")==0) throw new ArgumentException("No geotagged photos were selected.");
        if (split && query.TripId is {} previous)
            s.Execute("""
                UPDATE place_trips SET automatic=0 WHERE id=$previous AND profile_id=$profile;
                DELETE FROM trip_members WHERE trip_id=$previous AND asset_id IN
                    (SELECT asset_id FROM trip_members WHERE trip_id=$id);
                """, ("previous",previous),("id",id),("profile",query.ProfileId));
        return id;
    });

    public void RenameTrip(Guid profile,Guid id,string name) => Write(s =>
        s.Execute("UPDATE place_trips SET name=$name,automatic=0 WHERE id=$id AND profile_id=$p",
            ("id",id),("p",profile),("name",Name(name))));

    public void DeleteTrip(Guid profile,Guid id) => Write(s =>
        s.Execute("DELETE FROM place_trips WHERE id=$id AND profile_id=$p",("id",id),("p",profile)));

    public void ChangeTrip(PlaceQuery query,Guid[]? ids,Guid tripId,bool add) => Write(s =>
    {
        if (s.Execute("UPDATE place_trips SET automatic=0 WHERE id=$id AND profile_id=$p",
            ("id",tripId),("p",query.ProfileId))==0) throw new ArgumentException("Trip unavailable.");
        var f=Select(query,ids);
        return s.Execute(f.Sql+(add
            ? "INSERT OR IGNORE INTO trip_members SELECT $id,asset_id FROM matches WHERE lat IS NOT NULL"
            : "DELETE FROM trip_members WHERE trip_id=$id AND asset_id IN (SELECT asset_id FROM matches)"),
            f.Args(("id",tripId)));
    });

    public void MergeTrips(Guid profile,Guid from,Guid into) => Write(s =>
    {
        if (from==into || s.Int("SELECT count(*) FROM place_trips WHERE id IN ($from,$into) AND profile_id=$p",
            ("from",from),("into",into),("p",profile))!=2) throw new ArgumentException("Choose two distinct trips.");
        return s.Execute("""
            INSERT OR IGNORE INTO trip_members SELECT $into,asset_id FROM trip_members WHERE trip_id=$from;
            UPDATE place_trips SET automatic=0 WHERE id=$into;
            DELETE FROM place_trips WHERE id=$from;
            """,("from",from),("into",into));
    });

    // Stream rows in capture order. Keep candidate membership on SQLite's temporary store,
    // including very long sequences, and preserve groups touched by the user.
    public void GenerateTrips(Guid profile,int gapHours=48,double distanceKm=100,int minimum=3,int minimumMinutes=30,
        CancellationToken ct=default)
    {
        if (gapHours<1 || !(distanceKm>0) || minimum<2 || minimumMinutes<0)
            throw new ArgumentException("Invalid trip thresholds.");
        var f=Select(new(profile));
        Run(true,s =>
        {
            if (s.Int("SELECT count(*) FROM places_preferences WHERE profile_id=$p AND timeline AND suggestions",
                ("p",profile))==0) throw new InvalidOperationException("Enable timeline and trip suggestions first.");
            s.Execute("""
                DELETE FROM place_trips WHERE profile_id=$profile AND automatic=1;
                DROP TABLE IF EXISTS temp.trip_candidates;
                CREATE TEMP TABLE trip_candidates(asset_id TEXT PRIMARY KEY);
                """,("profile",profile));
            using var cmd=s.Command(f.Sql+"""
                SELECT asset_id,lat,lon,captured,coalesce(place,country,'Trip') FROM matches
                WHERE captured>0 AND captured<253402300800000 AND NOT EXISTS(
                  SELECT 1 FROM trip_members m JOIN place_trips t ON m.trip_id=t.id
                  WHERE m.asset_id=matches.asset_id AND t.profile_id=$profile AND t.automatic=0)
                ORDER BY captured,asset_id
                """,f.Args());
            using var rows=cmd.ExecuteReader();
            long first=0,last=0;
            double lat=0,lon=0;
            string name="";
            int count=0;
            void Finish()
            {
                if (count>=minimum && last-first>=minimumMinutes*60000L)
                {
                    var title=$"{name} · {DateTimeOffset.FromUnixTimeMilliseconds(first):MMMM yyyy}";
                    s.Execute("""
                        INSERT INTO place_trips VALUES($id,$p,$title,1);
                        INSERT INTO trip_members SELECT $id,asset_id FROM trip_candidates;
                        """,("id",Guid.NewGuid()),("p",profile),("title",title));
                }
                s.Execute("DELETE FROM trip_candidates");
                count=0;
            }
            while(rows.Read())
            {
                ct.ThrowIfCancellationRequested();
                var time=rows.GetInt64(3);
                if (count>0 && (time-last>gapHours*3600000L ||
                    DistanceKm(lat,lon,rows.GetDouble(1),rows.GetDouble(2))>distanceKm)) Finish();
                if (count++==0) { first=time; name=rows.GetString(4); }
                last=time;
                lat=rows.GetDouble(1);
                lon=rows.GetDouble(2);
                s.Execute("INSERT INTO trip_candidates VALUES($asset)",("asset",rows.GetString(0)));
            }
            Finish();
            rows.Close();
            return s.Execute("DROP TABLE temp.trip_candidates");
        },ct);
    }
}
