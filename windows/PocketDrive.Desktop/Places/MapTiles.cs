using System.Windows;
using System.Windows.Media;
using PocketDrive.Server;

namespace PocketDrive.Desktop.Places;

public sealed partial class MapSurface
{
    internal IReadOnlyDictionary<(int Zoom, int X, int Y), ImageSource> Tiles { get; set; } =
        new Dictionary<(int, int, int), ImageSource>();

    private void DrawTiles(DrawingContext dc)
    {
        foreach (var (key, bitmap) in Tiles)
        {
            if (key.Zoom != viewport.Zoom) continue;
            var x = viewport.Left + 256 * key.X;
            var y = viewport.Top + 256 * key.Y;
            dc.DrawImage(bitmap, new Rect(Math.Round(x), Math.Round(y), 256, 256));
        }
    }
}

public partial class PlacesView
{
    internal void ManageMaps()
    {
        if (server == null) return;
        new OfflineMapsWindow(server, (s, w, n, e) => Surface.Fit(new GeoBounds(s, w, n, e))) { Owner = Host }.ShowDialog();
        Surface.Tiles = new Dictionary<(int, int, int), ImageSource>();
        Surface.InvalidateVisual();
        Suggestions();
        RefreshMap();
    }

    private async Task TilesAsync(Viewport view, CancellationToken ct)
    {
        if (server == null) return;
        var maps = server.Maps;
        var previous = Surface.Tiles;
        var tiles = new Dictionary<(int, int, int), ImageSource>();
        var z = view.Zoom;
        var count = 1 << z;
        var left = (int)Math.Floor(-view.Left / 256);
        var right = (int)Math.Floor((view.Width - view.Left) / 256);
        if (view.Width > view.Scale) { left = 0; right = count - 1; }
        var top = Math.Max(0, (int)Math.Floor(-view.Top / 256));
        var bottom = Math.Min(count - 1, (int)Math.Floor((view.Height - view.Top) / 256));
        try
        {
            if (maps.Installed.Count != 0)
                await Task.Run(() =>
                {
                    for (var y = top; y <= bottom; y++)
                    for (var x = left; x <= right && tiles.Count < 180; x++)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (previous.TryGetValue((z, x, y), out var cached)) tiles[(z, x, y)] = cached;
                        else if (maps.Tile(z, x, y) is byte[] data && FormatHelpers.DecodeBitmap(data) is { } bitmap)
                            tiles[(z, x, y)] = bitmap;
                    }
                }, ct);
            if (ct.IsCancellationRequested) return;
            Surface.Tiles = tiles;
            Surface.InvalidateVisual();
            var fallback = tiles.Count == 0 ? "Detailed offline map unavailable for this area. Import a regional map."
                : tiles.Count < (right - left + 1) * (bottom - top + 1) ? "Regional map · partial coverage" : "Regional map";
            MapStatus.Text = $"{fallback}  ·  Natural Earth  {maps.Attribution} {server.Places.Regions.Credit}";
        }
        catch (Exception) { if (!ct.IsCancellationRequested) MapStatus.Text = "Map package is damaged or unsupported."; }
    }
}
