namespace PocketDrive.Server;

public sealed record PlacesSettings(bool Enabled = false, bool Paused = false, bool Sync = false,
    bool Identify = true, bool Timeline = true, bool Suggestions = false, Guid[]? ExcludedFolders = null);
public sealed record PlacesProgress(int Total, int Processed, int WithGps, int WithoutGps, int Failed, int Pending, int Paused);

public sealed record GeoBounds(double South = -90, double West = -180, double North = 90, double East = 180);
public sealed record PlaceQuery(Guid ProfileId, GeoBounds? Bounds = null, Guid? FolderId = null, Guid? DeviceId = null,
    Guid? LocationId = null, string? Album = null, string? MediaType = null, string? Availability = null,
    string? Source = null, long? From = null, long? Until = null, string? Search = null,
    string? Country = null, string? Place = null, string Section = "map", Guid? TripId = null,
    SavedPlace? Near = null, bool Ascending = false, string? CaptureDay = null,
    string? State = null, string? District = null, string? City = null);
public sealed record PlacePhoto(Guid AssetId, string Name, string Album, long CapturedAt, double? Latitude, double? Longitude,
    string Source, string? Country, string? PlaceName, string Status, string Availability, int AvailableCopies, bool Hidden);
public sealed record PlaceCluster(GeoBounds Bounds, double Latitude, double Longitude, Guid AssetId, int Count,
    int Available, int Offline, int Missing, int Multiple, long First, long Last);
public sealed record PlaceGroup(string Name, Guid AssetId, int Count, long First, long Last, GeoBounds Bounds);
public sealed record SavedPlace(Guid Id, string Name, double Latitude, double Longitude, double RadiusKm = 1, string? Icon = null);
public sealed record PlaceTrip(Guid Id, string Name, int Count, long First, long Last, bool Automatic);

public interface IPlacesService
{
    PlacesSettings Settings(Guid profile);
    void Configure(Guid profile, PlacesSettings settings);
    PlacesProgress Progress(Guid profile);
    void Rescan(Guid profile, bool rebuild = false);
    void Clear(Guid profile, bool keepManual);
    void ClearPlaceCache(Guid profile);
    void ClearTimeline(Guid profile);
    int LocatedCount(PlaceQuery query, Guid[]? ids = null);
    // Availability: available, offline, missing, multiple. MediaType: photo, video. From inclusive, Until exclusive (Unix ms).
    // Source: manual, exif, video, sync, original. Section: map, without, pending, failed, hidden, all.
    IReadOnlyList<PlaceCluster> Clusters(PlaceQuery query, double cellDegrees, CancellationToken ct = default);
    IReadOnlyList<PlacePhoto> Photos(PlaceQuery query, int offset = 0, int limit = 80, CancellationToken ct = default);
    int Count(PlaceQuery query, CancellationToken ct = default);
    GeoBounds? Extent(PlaceQuery query, CancellationToken ct = default);
    // category: country, place, frequent, recent, manual, year, month, day
    IReadOnlyList<PlaceGroup> Groups(PlaceQuery query, string category, int offset = 0, int limit = 80, CancellationToken ct = default);
    // action: manual, hidden, clear (restore original). null ids targets all matching
    int Edit(PlaceQuery query, Guid[]? ids, string action, double? latitude = null, double? longitude = null, string? placeName = null, int? expectedCount = null);
    IReadOnlyList<SavedPlace> Saved(Guid profile);
    void Save(Guid profile, SavedPlace place);
    void DeleteSaved(Guid profile, Guid id);
    IReadOnlyList<PlaceTrip> Trips(Guid profile, int offset = 0, PlaceQuery? filter = null);
    Guid CreateTrip(PlaceQuery query, Guid[]? ids, string name, bool split = false);
    void RenameTrip(Guid profile, Guid id, string name);
    void DeleteTrip(Guid profile, Guid id);
    void ChangeTrip(PlaceQuery query, Guid[]? ids, Guid tripId, bool add);
    void MergeTrips(Guid profile, Guid from, Guid into);
    void GenerateTrips(Guid profile, int gapHours = 48, double distanceKm = 100, int minimum = 3, int minimumMinutes = 30, CancellationToken ct = default);
}
