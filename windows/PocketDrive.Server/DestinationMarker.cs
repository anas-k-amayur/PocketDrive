using System.Runtime.Versioning;
using System.Text.Json;

namespace PocketDrive.Server;

internal enum MarkerReadStatus
{
    Valid,
    Missing,
    Invalid
}

internal sealed record DestinationMarkerData(
    int SchemaVersion,
    Guid DestinationId,
    Guid MarkerId,
    Guid ServerId,
    string DisplayName,
    long CreatedAt);

[SupportedOSPlatform("windows")]
internal static class DestinationMarker
{
    public const int CurrentSchemaVersion = 1;
    public const string RelativePath = @"PocketDrive\Metadata\destination.json";

    public static (MarkerReadStatus Status, DestinationMarkerData? Data) Read(string root)
    {
        var path = StorageDestination.FilePath(root, RelativePath);
        if (!File.Exists(path))
            return (MarkerReadStatus.Missing, null);
        try
        {
            using var stream = File.OpenRead(path);
            var data = JsonSerializer.Deserialize<DestinationMarkerData>(stream);
            if (data is null || data.SchemaVersion != CurrentSchemaVersion ||
                data.DestinationId == Guid.Empty || data.MarkerId == Guid.Empty)
                return (MarkerReadStatus.Invalid, null);
            return (MarkerReadStatus.Valid, data);
        }
        catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException)
        {
            return (MarkerReadStatus.Invalid, null);
        }
    }

    public static void Write(string root, DestinationMarkerData data)
    {
        var path = StorageDestination.FilePath(root, RelativePath);
        var directory = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(directory);
        var temp = StorageDestination.FilePath(root, Path.Combine("PocketDrive", "Metadata", Guid.NewGuid().ToString("N") + ".tmp"));
        try
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(data, new JsonSerializerOptions { WriteIndented = true });
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp))
                File.Delete(temp);
        }
    }
}
