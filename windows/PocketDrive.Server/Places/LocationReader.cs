using System.Globalization;
using System.Text.RegularExpressions;
using MetadataExtractor;
using MetadataExtractor.Formats.Exif;

namespace PocketDrive.Server;

internal sealed record LocationReading(string Status, double? Latitude = null, double? Longitude = null,
    double? Altitude = null, double? Accuracy = null, long? GpsTime = null, long? Capture = null,
    string? Offset = null, string? Source = null);

internal static partial class LocationReader
{
    public static bool Valid(double? latitude, double? longitude) =>
        latitude is >= -90 and <= 90 && longitude is >= -180 and <= 180;

    private static double? Dms(GpsDirectory gps, int value, int direction, string positive, string negative)
    {
        if (gps.GetRationalArray(value) is not { Length: 3 } d || d.Any(x => x.Denominator == 0))
            return null;
        var degrees = d[0].ToDouble();
        var minutes = d[1].ToDouble();
        var seconds = d[2].ToDouble();
        if (degrees < 0 || minutes is < 0 or >= 60 || seconds is < 0 or >= 60) return null;
        var coordinate = degrees + minutes / 60 + seconds / 3600;
        var sign = gps.GetString(direction)?.TrimEnd('\0', ' ').ToUpperInvariant();
        return sign == positive ? coordinate : sign == negative ? -coordinate : null;
    }

    private static double? Optional(GpsDirectory gps, int tag) =>
        gps.TryGetRational(tag, out var value) && value.Denominator != 0 && value.ToDouble() >= 0
            ? value.ToDouble() : null;

    [GeneratedRegex(@"^([+-]\d{2}(?:\.\d+)?)([+-]\d{3}(?:\.\d+)?)([+-]\d+(?:\.\d+)?)?/?$",
        RegexOptions.CultureInvariant)]
    private static partial Regex Iso6709();

    public static LocationReading Read(string? path, string mime)
    {
        if (path is null) return new("unavailable");
        var video = mime.StartsWith("video/", StringComparison.OrdinalIgnoreCase);
        try
        {
            using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            var directories = ImageMetadataReader.ReadMetadata(stream);
            var exif = directories.OfType<ExifSubIfdDirectory>().FirstOrDefault();
            var date = exif?.GetString(0x9003)?.TrimEnd('\0');
            var offset = exif?.GetString(0x9011)?.TrimEnd('\0');
            long? capture = null;
            if (DateTimeOffset.TryParseExact(date + (offset ?? "+00:00"), "yyyy:MM:dd HH:mm:sszzz",
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out var instant))
                capture = instant.ToUnixTimeMilliseconds();
            else offset = null;
            var gps = directories.OfType<GpsDirectory>().FirstOrDefault();
            if (gps != null && (gps.ContainsTag(1) || gps.ContainsTag(2) || gps.ContainsTag(3) || gps.ContainsTag(4)))
            {
                var lat = Dms(gps, 2, 1, "N", "S");
                var lon = Dms(gps, 4, 3, "E", "W");
                if (!Valid(lat, lon)) return new("corrupt", Capture: capture, Offset: offset);
                var altitude = Optional(gps, 6) * (gps.TryGetInt32(5, out var sign) && sign == 1 ? -1 : 1);
                long? gpsTime = gps.TryGetGpsDate(out var timestamp)
                    ? new DateTimeOffset(DateTime.SpecifyKind(timestamp, DateTimeKind.Utc)).ToUnixTimeMilliseconds() : null;
                return new("indexed", lat, lon, altitude, Optional(gps, 31), gpsTime, capture, offset, video ? "video" : "exif");
            }
            if (video)
            {
                foreach (var directory in directories)
                foreach (var tag in directory.Tags)
                {
                    if (!tag.Name.Contains("Location", StringComparison.OrdinalIgnoreCase)
                        || directory.GetString(tag.Type) is not { Length: <= 100 } value) continue;
                    var match = Iso6709().Match(value.TrimEnd('\0'));
                    if (!match.Success) continue;
                    double Parse(int i) => double.Parse(match.Groups[i].Value, CultureInfo.InvariantCulture);
                    if (Valid(Parse(1), Parse(2)))
                        return new("indexed", Parse(1), Parse(2), match.Groups[3].Success ? Parse(3) : null, Source: "video");
                }
            }
            return new(directories.Any(d => d.HasError) ? "corrupt" : "none", Capture: capture, Offset: offset);
        }
        catch (UnauthorizedAccessException) { return new("denied"); }
        catch (EndOfStreamException) { return new("corrupt"); }
        catch (IOException) { return new("unavailable"); }
        catch (ImageProcessingException)
        {
            return new(mime is "image/jpeg" or "image/heic" or "image/heif" or "image/png" or "image/tiff" or "image/webp"
                ? "corrupt" : "unsupported");
        }
        catch (Exception e) when (e is ArgumentException or FormatException or ArithmeticException or InvalidDataException)
        {
            return new("corrupt");
        }
        catch (Exception) { return new("failed"); }
    }
}
