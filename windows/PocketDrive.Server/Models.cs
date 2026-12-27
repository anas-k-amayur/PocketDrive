namespace PocketDrive.Server;

public enum LocationHealth
{
    Available,
    Disconnected,
    FolderMissing,
    MarkerMismatch,
    IoError,
    Unconfigured
}

public static class LocationHealthExtensions
{
    public static string ToWire(this LocationHealth health) => health switch
    {
        LocationHealth.Available => "available",
        LocationHealth.Disconnected => "disconnected",
        LocationHealth.FolderMissing => "folder_missing",
        LocationHealth.MarkerMismatch => "marker_mismatch",
        LocationHealth.IoError => "io_error",
        _ => "unconfigured"
    };

    public static LocationHealth Parse(string? value) => value switch
    {
        "available" => LocationHealth.Available,
        "disconnected" => LocationHealth.Disconnected,
        "folder_missing" => LocationHealth.FolderMissing,
        "marker_mismatch" => LocationHealth.MarkerMismatch,
        "io_error" => LocationHealth.IoError,
        _ => LocationHealth.Unconfigured
    };

    public static string ToDisplayLabel(this LocationHealth health) => health switch
    {
        LocationHealth.Available => "Available",
        LocationHealth.Disconnected => "Disconnected",
        LocationHealth.FolderMissing => "Folder missing",
        LocationHealth.MarkerMismatch => "Disk marker mismatch",
        LocationHealth.IoError => "Read/write error",
        _ => "Not configured"
    };
}

public sealed record BackupStorage(
    Guid Id,
    string Name,
    bool Available,
    long? CapacityBytes,
    long? FreeBytes,
    string Health = "available",
    string? VolumeLabel = null,
    string? LastMountPath = null,
    string? Filesystem = null);

public sealed record StorageLocationInfo(
    Guid Id,
    string DisplayName,
    string Kind,
    string VolumeGuid,
    string? VolumeSerial,
    string? VolumeLabel,
    string? Filesystem,
    string? LastMountPath,
    string RelativePath,
    bool MarkerPending,
    bool GroupByDate,
    bool IsSelected,
    LocationHealth Health,
    long? LastSeenAt,
    long? CapacityBytes,
    long? FreeBytes,
    long ReplicaCount,
    long TotalBytes,
    bool IsLegacyInternal)
{
    public string FriendlyMount => !string.IsNullOrWhiteSpace(VolumeLabel) && !string.IsNullOrWhiteSpace(LastMountPath)
        ? $"{LastMountPath.TrimEnd('\\')} ({VolumeLabel})"
        : !string.IsNullOrWhiteSpace(LastMountPath)
            ? LastMountPath.TrimEnd('\\')
            : !string.IsNullOrWhiteSpace(VolumeLabel)
                ? VolumeLabel
                : Kind == "removable_disk" ? "Removable disk" : "Local disk";
}

public sealed record UserProfileInfo(
    Guid ProfileId,
    string DisplayName,
    string Slug,
    Guid? PreferredLocationId,
    bool GroupByDate,
    long CreatedAt,
    bool Archived,
    int FolderCount,
    long AssetCount,
    long VerifiedCount,
    long OfflineCount,
    long MissingCount,
    long TotalBytes);

public sealed record UserFolderInfo(
    Guid FolderId,
    Guid ProfileId,
    string ProfileName,
    string DisplayName,
    string DiskFolderName,
    string Kind,
    Guid? OriginDeviceId,
    Guid? PreferredLocationId,
    bool? GroupByDate,
    long CreatedAt,
    bool Archived,
    long AssetCount,
    long VerifiedCount,
    long OfflineCount,
    long MissingCount,
    long TotalBytes);

public sealed record TrustedDevice(
    string Name,
    DateTimeOffset? LastSeen,
    Guid DeviceId = default,
    Guid ActiveFolderId = default,
    string ActiveFolderName = "",
    Guid ProfileId = default,
    string ProfileName = "",
    DateTimeOffset? RevokedAt = null);

public sealed record ReplicaInfo(
    Guid ReplicaId,
    Guid AssetId,
    Guid LocationId,
    string LocationName,
    string? LastMountPath,
    string? VolumeLabel,
    LocationHealth LocationHealth,
    string FilePath,
    string State,
    long BackedUpAt,
    long VerifiedAt,
    Guid? SharedFromReplicaId);

public sealed record GalleryQuery(
    Guid? ProfileId = null,
    Guid? FolderId = null,
    Guid? LocationId = null,
    string? Album = null,
    string MediaType = "all",
    string Availability = "all",
    string? Search = null,
    int Offset = 0,
    int Limit = 120);

public sealed record GalleryItemView(
    Guid AssetId,
    Guid PrimaryReplicaId,
    Guid ProfileId,
    string ProfileName,
    Guid FolderId,
    string FolderName,
    Guid? OriginDeviceId,
    string? OriginDeviceName,
    string Name,
    string RelativePath,
    string Album,
    string MimeType,
    long Size,
    string Sha256,
    long CapturedAt,
    long ModifiedAt,
    bool HasCachedThumbnail,
    string ComputedStatus,
    IReadOnlyList<ReplicaInfo> Replicas)
{
    public bool IsVideo => MimeType.StartsWith("video/", StringComparison.OrdinalIgnoreCase);
}

public sealed record GallerySummary(
    long TotalAssets,
    long AvailableAssets,
    long OfflineAssets,
    long MissingAssets,
    long TotalBytes);

public sealed record GalleryPage(
    IReadOnlyList<GalleryItemView> Items,
    int TotalMatched,
    int Offset,
    int Limit,
    GallerySummary Summary);

public sealed record MigrationReport(
    bool Performed,
    string? SnapshotDirectory,
    int ProfilesImported,
    int FoldersImported,
    int DevicesImported,
    int LocationsImported,
    int AssetsImported,
    int ReplicasImported,
    int TransfersImported,
    bool CopiedFromPhase0,
    long? MigratedAt);

public sealed record BackupHistoryItem(
    string Name,
    long Size,
    long VerifiedAt,
    string? FolderName = null,
    string? LocationName = null,
    Guid? LocationId = null);

public sealed record BackupActivity(int ActiveTransfers, IReadOnlyList<BackupHistoryItem> Recent);
public sealed record BackupThumbnail(byte[] Bytes, string ContentType);
public sealed record ThumbnailCacheStats(int FileCount, long TotalBytes);

public sealed record BackupDeleteTarget(Guid ReplicaId, Guid LocationId);

public sealed record BackupDeleteItemResult(
    Guid ReplicaId,
    Guid? AssetId,
    Guid LocationId,
    string Status,
    bool FileRemoved,
    bool SharedFilePreserved,
    bool AlreadyAbsent,
    int RemainingReplicaCount,
    string Message);

public sealed record BackupDeleteResponse(
    int DeletedCount,
    int UnavailableCount,
    int ConflictCount,
    int NotFoundCount,
    int FailedCount,
    IReadOnlyList<BackupDeleteItemResult> Results);

public sealed record CopyPlanSummary(
    Guid SourceLocationId,
    string SourceLocationName,
    Guid TargetLocationId,
    string TargetLocationName,
    int TotalAssets,
    int AlreadyOnTarget,
    int DuplicateMatchesOnTarget,
    int ToCopyCount,
    int WaitingForSourceCount,
    long BytesToCopy,
    long? TargetFreeBytes,
    bool HasSufficientSpace);

public sealed record CopyJobView(
    Guid JobId,
    Guid AssetId,
    string AssetName,
    string FolderName,
    string Album,
    long Size,
    Guid SourceLocationId,
    string SourceLocationName,
    Guid TargetLocationId,
    string TargetLocationName,
    string State,
    long BytesCopied,
    bool SkippedDuplicate,
    string? Error,
    long UpdatedAt);

public sealed record CopyBatchSummary(
    int Queued,
    int Copying,
    int Verifying,
    int WaitingForSource,
    int Paused,
    int Complete,
    int SkippedDuplicate,
    int Failed,
    int Canceled,
    long TotalBytes,
    long BytesCopied);
