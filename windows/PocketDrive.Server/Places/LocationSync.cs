using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;

namespace PocketDrive.Server;

internal sealed record LocationUpdate(long? BaseRevision,string? Action,double? Latitude,double? Longitude,string? PlaceName);
internal sealed record LocationChange(Guid AssetId,long Revision,string Action,double? Latitude,double? Longitude,
    string? PlaceName,long CapturedAt,string Source,string Status);

public sealed partial class PlacesService
{
    private sealed record Scope(Guid FolderId,Guid ProfileId,bool Enabled);

    // Recheck both assignment and preferences in the same snapshot used by this operation.
    private static Scope? Permission(Session s,AuthenticatedDevice auth) => s.Query("""
        SELECT f.folder_id,f.profile_id,coalesce(p.sync,0) AND NOT EXISTS(
          SELECT 1 FROM places_exclusions e WHERE e.profile_id=f.profile_id AND e.folder_id=f.folder_id)
        FROM paired_devices d JOIN user_folders f ON d.active_folder_id=f.folder_id
        JOIN user_profiles u ON u.profile_id=f.profile_id LEFT JOIN places_preferences p ON p.profile_id=f.profile_id
        WHERE d.device_id=$device AND d.revoked_at IS NULL AND f.folder_id=$folder AND f.archived=0 AND u.archived=0
        """,r=>new Scope(r.GetGuid(0),r.GetGuid(1),r.GetBoolean(2)),("device",auth.DeviceId),
        ("folder",auth.ActiveFolderId)).SingleOrDefault();

    internal IResult Capabilities(AuthenticatedDevice auth) => Read<IResult>(s =>
        Permission(s,auth) is {} scope
            ? Results.Ok(new { version=1,scope.Enabled,scope.FolderId,scope.ProfileId })
            : Results.StatusCode(403));

    private const string Projection = """
        SELECT a.asset_id,l.revision,l.action,l.lat,l.lon,l.place_name,coalesce(l.capture,a.captured_at),l.source,l.status
        FROM media_location l JOIN media_assets a ON l.asset_id=a.asset_id
        WHERE a.folder_id=$folder AND a.profile_id=$profile

        """;

    private static LocationChange Change(SqliteDataReader r)
    {
        var status=r.GetString(8);
        var action=status=="deleted" ? "deleted" : r.GetString(2);
        var redact=action is "deleted" or "hidden" or "removed";
        return new(r.GetGuid(0),r.GetInt64(1),action,redact?null:Number(r,3),redact?null:Number(r,4),
            redact?null:Text(r,5),r.GetInt64(6),redact?"none":r.GetString(7),status);
    }

    internal IResult Changes(AuthenticatedDevice auth,long after,int limit,CancellationToken token) => Read<IResult>(s =>
    {
        if (after<0 || limit is <1 or >200) return Results.BadRequest();
        if (Permission(s,auth) is not { Enabled:true } scope) return Results.StatusCode(403);
        var items=s.Query(Projection+"AND l.revision>$after ORDER BY l.revision LIMIT $take",Change,
            ("folder",scope.FolderId),("profile",scope.ProfileId),("after",after),("take",limit+1));
        var hasMore=items.Count>limit;
        if (hasMore) items.RemoveAt(limit);
        return Results.Ok(new { items,next=items.LastOrDefault()?.Revision??after,hasMore,scope.FolderId,scope.ProfileId });
    },token);

    internal IResult Update(AuthenticatedDevice auth,Guid assetId,LocationUpdate? body)
    {
        if (body is not { BaseRevision: >=0 } ||
            !ValidEdit(body.Action,body.Latitude,body.Longitude,body.PlaceName)) return Results.BadRequest();
        var response=Write<IResult>(s =>
        {
            if (Permission(s,auth) is not { Enabled:true } scope) return Results.StatusCode(403);
            LocationChange? Current()=>s.Query(Projection+"AND l.asset_id=$id",Change,
                ("folder",scope.FolderId),("profile",scope.ProfileId),("id",assetId)).SingleOrDefault();
            var before=Current();
            if (before is null || before.Action=="deleted") return Results.NotFound();
            if (body.BaseRevision!=before.Revision || body.Action=="sync" &&
                (before.Action is "hidden" or "removed" or "manual" || before.Source is "exif" or "video"))
                return Results.Conflict();
            s.Execute(ApplyEdit+"WHERE asset_id=$asset",
                ("asset",assetId),("action",body.Action),("lat",body.Latitude),
                ("lon",body.Longitude),("name",Clean(body.PlaceName)));
            return Results.Ok(Current());
        });
        Wake();
        return response;
    }

    internal void CloseConnections()
    {
        using var db=new SqliteConnection(connectionString);
        SqliteConnection.ClearPool(db);
    }
}
