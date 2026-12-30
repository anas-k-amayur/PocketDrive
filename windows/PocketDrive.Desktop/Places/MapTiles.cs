using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PocketDrive.Server;

namespace PocketDrive.Desktop.Places;

public sealed partial class MapSurface
{
    internal sealed record TileImage(BitmapSource Image, int Levels)
    {
        internal static TileImage From(BitmapSource source, int levels, int x, int y)
        {
            if (levels == 0) return new TileImage(source, 0);
            int mask = (1 << levels) - 1;
            int side = source.PixelWidth >> levels;
            // Low bits select the quadrant even when x wraps west of the date line.
            var region = new Int32Rect((x & mask) * side, (y & mask) * side, side, side);
            var child = new CroppedBitmap(source, region);
            child.Freeze();
            return new TileImage(child, levels);
        }
    }

    internal IReadOnlyDictionary<(int Zoom, int X, int Y), TileImage> Tiles { get; set; } =
        new Dictionary<(int, int, int), TileImage>();

    private void DrawTiles(DrawingContext dc)
    {
        foreach (var (key, bitmap) in Tiles)
        {
            if (key.Zoom != viewport.Zoom) continue;
            var x = viewport.Left + 256 * key.X;
            var y = viewport.Top + 256 * key.Y;
            dc.DrawImage(bitmap.Image, new Rect(Math.Round(x), Math.Round(y), 256, 256));
        }
    }
}

public partial class PlacesView
{
    private sealed record MapChoice(string? Id, string Name);
    private const string Earth = "earth";
    private const string Install = "install";
    private string? basemapId;
    private bool settingBasemap;

    private void ClearTiles()
    {
        Cancel(ref viewJob);
        Surface.Tiles = new Dictionary<(int, int, int), MapSurface.TileImage>();
        MapStatus.Text = "Natural Earth";
        Surface.InvalidateVisual();
    }

    private void SetBasemap(string? id)
    {
        if (server == null) return;
        var choices = new List<MapChoice> { new(null, "Automatic"), new(Earth, "Natural Earth") };
        choices.AddRange(server.Maps.Installed.Select(p => new MapChoice(p.Id, $"{p.Name} · v{p.Version} · {p.Id[..6]}")));
        var choice = choices.FirstOrDefault(c => c.Id == id) ?? choices[1];
        choices.Add(new(Install, "Add offline map…"));
        settingBasemap = true;
        try
        {
            basemapId = choice.Id;
            Basemap.ItemsSource = choices;
            Basemap.SelectedItem = choice;
            ClearTiles();
        }
        finally { settingBasemap = false; }
    }

    private void BasemapChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (settingBasemap || Basemap.SelectedItem is not MapChoice choice) return;
        if (choice.Id == Install)
        {
            SetBasemap(basemapId);
            ManageMaps();
            return;
        }
        basemapId = choice.Id;
        ClearTiles();
        SavePreferences();
        RefreshMap();
    }

    internal void ManageMaps()
    {
        if (server == null) return;
        var window = new OfflineMapsWindow(server) { Owner = Host };
        window.ShowDialog();
        SetBasemap(window.Coverage?.Id ?? window.UpdatedId(basemapId));
        if (window.Coverage is { } package)
        {
            var b = package.Bounds;
            var fit = Surface.View.Fit(new GeoBounds(b[1], b[0], b[3], b[2]));
            Surface.SetView(fit with { Zoom = Math.Clamp(fit.Zoom,package.MinZoom,package.MaxZoom) });
        }
        Suggestions();
        SavePreferences();
        RefreshMap();
    }

    private async Task TilesAsync(Viewport view, CancellationToken ct)
    {
        if (server == null) return;
        var maps = server.Maps;
        var id = basemapId;
        var sources = maps.Installed.Where(p => id == null || p.Id == id).ToArray();
        var previous = Surface.Tiles;
        var tiles = new Dictionary<(int, int, int), MapSurface.TileImage>();
        var z = view.Zoom;
        var count = 1 << z;
        var left = (int)Math.Floor(-view.Left / 256);
        var right = (int)Math.Floor((view.Width - view.Left) / 256);
        if (view.Width > view.Scale) { left = 0; right = count - 1; }
        var top = Math.Max(0, (int)Math.Floor(-view.Top / 256));
        var bottom = Math.Min(count - 1, (int)Math.Floor((view.Height - view.Top) / 256));
        try
        {
            var detail = await Task.Run(() => AtlasDetail.Load(view, ct), ct);
            if (ct.IsCancellationRequested) return;
            Surface.Detail = detail;
            Surface.InvalidateVisual();
            if (sources.Length != 0)
                await Task.Run(() =>
                {
                    var pending = new List<(int X, int Y)>();
                    for (var y = top; y <= bottom && pending.Count + tiles.Count < 180; y++)
                    for (var x = left; x <= right && pending.Count + tiles.Count < 180; x++)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (previous.TryGetValue((z, x, y), out var cached)) tiles[(z, x, y)] = cached;
                        else pending.Add((x, y));
                    }
                    foreach (var raster in maps.ReadTiles(z, pending, id, ct))
                    {
                        if (FormatHelpers.DecodeBitmap(raster.Data) is not { } bitmap) continue;
                        foreach (var (x, y) in raster.Cells)
                        {
                            ct.ThrowIfCancellationRequested();
                            tiles[(z, x, y)] = MapSurface.TileImage.From(bitmap, raster.Levels, x, y);
                        }
                    }
                }, ct);
            if (ct.IsCancellationRequested) return;
            Surface.Tiles = tiles;
            Surface.InvalidateVisual();
            var fallback = id == Earth ? "Built-in map" : tiles.Count == 0 ? "For street detail, add an offline regional map for this area and zoom."
                : tiles.Count < (right - left + 1) * (bottom - top + 1) ? "Regional map · partial coverage" : "Regional map";
            if (tiles.Values.Any(tile => tile.Levels > 0)) fallback += " · Magnified tiles";
            MapStatus.Text = $"{fallback}  ·  Natural Earth  {string.Join(" · ", sources.Select(p => p.Attribution).Distinct())} {server.Places.Regions.Credit}";
        }
        catch (Exception) { if (!ct.IsCancellationRequested) MapStatus.Text = "Map package is damaged or unsupported."; }
    }
}
