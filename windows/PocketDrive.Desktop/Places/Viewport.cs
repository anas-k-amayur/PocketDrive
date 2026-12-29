using System.Windows;
using PocketDrive.Server;

namespace PocketDrive.Desktop.Places;

// WGS84 in the database. Only the display clamps latitude to the Mercator domain.

internal readonly record struct Viewport(double Latitude, double Longitude, int Zoom, double Width, double Height)
{
    internal const int MaxZoom = 22;
    internal const double Limit = 85.0511287798066;
    internal double Scale => 256d * (1 << Zoom);
    internal Point Center => new(Width / 2, Height / 2);
    internal double Top => Center.Y - Y(Latitude) * Scale;
    internal double Left => Center.X - (Longitude + 180) / 360 * Scale;
    internal static double Y(double latitude) =>
        (1 - Math.Asinh(Math.Tan(Math.Clamp(latitude, -Limit, Limit) * Math.PI / 180)) / Math.PI) / 2;
    internal static double Lat(double y) =>
        Math.Atan(Math.Sinh(Math.PI * (1 - 2 * Math.Clamp(y, 0, 1)))) * 180 / Math.PI;
    internal static double Wrap(double angle) => angle - 360 * Math.Floor((angle + 180) / 360);

    internal Point Pixel(double latitude, double longitude) =>
        new(Center.X + Wrap(longitude - Longitude) * Scale / 360, Top + Y(latitude) * Scale);

    internal (double Latitude, double Longitude) Position(Point pixel) =>
        (Lat((pixel.Y - Top) / Scale), Wrap(Longitude + (pixel.X - Center.X) / Scale * 360));

    internal GeoBounds Bounds => Region(new Rect(0, 0, Width, Height));
    internal GeoBounds Region(Rect rect)
    {
        var (north, west) = Position(rect.TopLeft);
        var (south, east) = Position(rect.BottomRight);
        return new GeoBounds(rect.Bottom >= Top + Scale ? -90 : south, rect.Width >= Scale ? -180 : west,
            rect.Top <= Top ? 90 : north, rect.Width >= Scale ? 180 : east);
    }

    internal Viewport Move(Vector delta)
    {
        var (lat, lon) = Position(Center - delta);
        return this with { Latitude = lat, Longitude = lon };
    }

    internal Viewport Magnify(int steps, Point anchor)
    {
        int level = Math.Clamp(Zoom + steps, 0, MaxZoom);
        return Move((anchor - Center) * (Math.Pow(2, Zoom - level) - 1)) with { Zoom = level };
    }

    internal Viewport Fit(GeoBounds box)
    {
        var span = box.East - box.West;
        if (span < 0) span += 360;
        var north = Y(box.North);
        var south = Y(box.South);
        var scale = Math.Min(Math.Max(1, Width - 96) / Math.Max(1e-8, span / 360),
            Math.Max(1, Height - 96) / Math.Max(1e-8, south - north));
        return this with
        {
            Latitude = Lat((north + south) / 2),
            Longitude = Wrap(box.West + span / 2),
            Zoom = Math.Clamp((int)Math.Floor(Math.Log2(scale / 256)), 0, 16)
        };
    }
}

