namespace PocketDrive.Server;

public sealed partial class PlacesService
{
    private static bool ValidEdit(string? action,double? latitude,double? longitude,string? name)
    {
        if (name is { Length: >120 } || name?.Any(char.IsControl) == true) return false;
        return action switch
        {
            "manual" or "sync" => LocationReader.Valid(latitude,longitude),
            "hidden" or "clear" or "removed" => latitude is null && longitude is null,
            _ => false
        };
    }

    private const string ApplyEdit = """
        UPDATE media_location SET
          manual_lat=CASE WHEN $action='manual' THEN $lat WHEN $action IN ('sync','hidden') THEN manual_lat END,
          manual_lon=CASE WHEN $action='manual' THEN $lon WHEN $action IN ('sync','hidden') THEN manual_lon END,
          place_name=CASE WHEN $action='manual' THEN $name WHEN $action IN ('sync','hidden') THEN place_name END,
          sync_lat=CASE WHEN $action='sync' THEN $lat WHEN $action<>'removed' THEN sync_lat END,
          sync_lon=CASE WHEN $action='sync' THEN $lon WHEN $action<>'removed' THEN sync_lon END,
          native_lat=CASE WHEN $action<>'removed' THEN native_lat END,
          native_lon=CASE WHEN $action<>'removed' THEN native_lon END,
          native_source=CASE WHEN $action<>'removed' THEN native_source END,
          altitude=CASE WHEN $action<>'removed' THEN altitude END,
          accuracy=CASE WHEN $action<>'removed' THEN accuracy END,
          gps_time=CASE WHEN $action<>'removed' THEN gps_time END,
          status=CASE WHEN $action='removed' THEN 'pending' ELSE status END,
          action=CASE WHEN $action='sync' THEN action ELSE $action END

        """;

    public int Edit(PlaceQuery query,Guid[]? ids,string action,double? latitude=null,double? longitude=null,string? placeName=null,int? expectedCount=null)
    {
        if (!ValidEdit(action,latitude,longitude,placeName) || action=="sync")
            throw new ArgumentException("Invalid location edit.");
        var f=Select(query,ids);
        var count=Write(s =>
        {
            s.Execute(f.Sql+ApplyEdit+"WHERE id IN (SELECT id FROM matches)",
                f.Args(("action",action),("lat",latitude),("lon",longitude),("name",Clean(placeName))));
            var changed = s.Int("SELECT changes()");
            if (expectedCount is {} expected && expected != changed)
                throw new InvalidOperationException("Selection changed. Review the photos before applying this edit.");
            return changed;
        });
        Wake();
        return count;
    }

    private static string? Clean(string? name) => string.IsNullOrWhiteSpace(name)?null:name.Trim();
    private static string Name(string name) =>
        Clean(name) is { Length: <=120 } value && !value.Any(char.IsControl)
            ? value : throw new ArgumentException("Enter a name of 1 to 120 characters.");

    public IReadOnlyList<SavedPlace> Saved(Guid profile) => Read(s => s.Query("""
        SELECT id,name,lat,lon,radius,icon FROM saved_places WHERE profile_id=$p ORDER BY name COLLATE NOCASE
        """,r=>new SavedPlace(r.GetGuid(0),r.GetString(1),r.GetDouble(2),r.GetDouble(3),r.GetDouble(4),Text(r,5)),("p",profile)));

    public void Save(Guid profile, SavedPlace place)
    {
        if (!LocationReader.Valid(place.Latitude,place.Longitude) || !(place.RadiusKm is >0 and <= 20100)
            || place.Icon is { Length: >32 }) throw new ArgumentException("Invalid saved place or radius.");
        Write(s => s.Execute("""
            INSERT INTO saved_places VALUES($id,$p,$name,$lat,$lon,$radius,$icon)
            ON CONFLICT(id) DO UPDATE SET name=$name,lat=$lat,lon=$lon,radius=$radius,icon=$icon
            WHERE profile_id=$p
            """, ("id",place.Id),("p",profile),("name",Name(place.Name)),("lat",place.Latitude),("lon",place.Longitude),
            ("radius",place.RadiusKm),("icon",place.Icon)));
    }

    public void DeleteSaved(Guid profile,Guid id) =>
        Write(s => s.Execute("DELETE FROM saved_places WHERE id=$id AND profile_id=$p", ("id",id),("p",profile)));
}
