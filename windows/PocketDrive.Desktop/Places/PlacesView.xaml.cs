using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using PocketDrive.Server;

namespace PocketDrive.Desktop.Places;

public partial class PlacesView : UserControl
{
    private sealed record Preferences(PlaceQuery Query, double Latitude, double Longitude, int Zoom, bool Night, int Mode, string[] History, string? BasemapId = null);
    private readonly DispatcherTimer progressTimer = new() { Interval = TimeSpan.FromSeconds(10) };
    private PhaseZeroServer? server;
    private IPlacesService Places => server!.Places;
    private UserProfileInfo? Profile => Profiles.SelectedItem as UserProfileInfo;
    private PlacesSettings settings = new();
    private PlaceQuery filter = new(Guid.Empty);
    private PlacesProgress? progress;
    private bool ready, changing, progressBusy, dirty;
    private readonly List<string> history = [];
    private readonly CancellationTokenSource lifetime = new();
    private CancellationTokenSource scope = new(), viewJob = new(), panelJob = new();
    private readonly SemaphoreSlim readers = new(2);
    private readonly Queue<Guid> eviction = new();
    private readonly Dictionary<Guid, ImageSource> cache = [];
    private Window Host => Window.GetWindow(this);
    private int? matching;

    public event Action<GalleryItemView>? Locate;
    public event Action? Fullscreen;

    public PlacesView()
    {
        InitializeComponent();
        progressTimer.Tick += (_, _) => UpdateProgress();
        Surface.Changed += RefreshMap;
        Surface.Selected += BrowseArea;
        Surface.PinClicked += pin => BrowseArea(pin.Bounds, $"{pin.Count:N0} items · {Dates(pin.First, pin.Last)}");
        Surface.PointChosen += (lat, lon) =>
        {
            if (!ready) return;
            if (selected.Count > 0 || allMatching) Edit("manual", lat, lon);
            else EditSaved(new SavedPlace(Guid.NewGuid(), "", lat, lon));
        };
        Mode.SelectedIndex = 0;
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible) Activate();
            else Suspend();
        };
    }

    public void Attach(PhaseZeroServer value)
    {
        server = value;
        if (IsVisible) Activate();
    }

    private void Activate()
    {
        if (server == null || lifetime.IsCancellationRequested) return;
        changing = true;
        var current = Profile?.ProfileId;
        Profiles.ItemsSource = server.ListProfiles();
        Profiles.SelectedItem = Profiles.Items.OfType<UserProfileInfo>().FirstOrDefault(p => p.ProfileId == current);
        if (Profile == null && Profiles.Items.Count > 0) Profiles.SelectedIndex = 0;
        changing = false;
        if (Profile != null) LoadProfile(Profile.ProfileId);
        else
        {
            SetBasemap(null);
            Status.Text = "Choose a profile in Folders to start indexing.";
            RefreshMap();
        }
    }

    private void ProfileChanged(object sender, SelectionChangedEventArgs e)
    {
        if (changing || Profile == null) return;
        Suspend();
        LoadProfile(Profile.ProfileId);
    }

    private void LoadProfile(Guid id)
    {
        filter = new PlaceQuery(id);
        settings = Places.Settings(id);
        history.Clear();
        Preferences? prefs = null;
        try
        {
            if (File.Exists(PrefsFile)) prefs = JsonSerializer.Deserialize<Preferences>(File.ReadAllText(PrefsFile));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
        if (prefs?.Query?.ProfileId == id && prefs.Latitude is >= -90 and <= 90 && prefs.Longitude is >= -180 and <= 180)
        {
            filter = prefs.Query;
            history.AddRange(prefs.History ?? []);
            Surface.SetView(Surface.View with { Latitude = prefs.Latitude, Longitude = prefs.Longitude, Zoom = Math.Clamp(prefs.Zoom, 0, Viewport.MaxZoom) });
            Surface.Night = prefs.Night;
            Mode.SelectedIndex = Math.Clamp(prefs.Mode, 0, 2);
        }
        else
        {
            Surface.Reset();
            Surface.Night = false;
            Mode.SelectedIndex = 0;
        }
        SetBasemap(prefs?.Query?.ProfileId == id ? prefs.BasemapId : null);
        Search.Text = filter.Search ?? "";
        Suggestions();
        Welcome.Visibility = settings.Enabled ? Visibility.Collapsed : Visibility.Visible;
        ready = true;
        PopulateBrowse();
        progressTimer.Start();
        UpdateProgress();
        RefreshMap();
    }

    private string PrefsFile => Path.Combine(server!.DataDirectory, $"map-{filter.ProfileId:N}.json");

    private void SavePreferences()
    {
        if (!ready || server == null) return;
        var view = Surface.View;
        var value = new Preferences(filter, view.Latitude, view.Longitude, view.Zoom, Surface.Night, Mode.SelectedIndex, history.ToArray(), basemapId);
        try
        {
            var json = JsonSerializer.Serialize(value);
            File.WriteAllText(PrefsFile + ".tmp", json);
            File.Move(PrefsFile + ".tmp", PrefsFile, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Status.Text = "Could not save map preferences."; }
    }

    private void Suspend()
    {
        SavePreferences();
        ready = false;
        progress = null;
        progressTimer.Stop();
        Cancel(ref scope);
        Cancel(ref viewJob);
        HideSheet();
        matching = null;
        cache.Clear();
        eviction.Clear();
        Surface.ShowPins([]);
        ClearTiles();
        Search.Text = "";
        Search.ItemsSource = null;
        history.Clear();
        copied = null;
        Welcome.Visibility = Visibility.Collapsed;
        IndexStatus.Text = Status.Text = "";
    }

    public void Detach()
    {
        lifetime.Cancel();
        Suspend();
    }

    private static CancellationToken Cancel(ref CancellationTokenSource source)
    {
        source.Cancel();
        source.Dispose();
        source = new CancellationTokenSource();
        return source.Token;
    }

    internal void LibraryChanged() => dirty = true;

    private async void UpdateProgress()
    {
        if (!ready || progressBusy) return;
        var ct = scope.Token;
        var id = filter.ProfileId;
        progressBusy = true;
        try
        {
            var totals = await Task.Run(() => Places.Progress(id), ct);
            if (ct.IsCancellationRequested) return;
            var label = !settings.Enabled ? "Indexing off" : settings.Paused ? "Paused" :
                totals.Pending == 0 ? "Indexed" : "Indexing your photos";
            IndexStatus.Text = $"{label} · {totals.Processed:N0} of {totals.Total:N0} · {totals.WithGps:N0} with GPS · " +
                $"{totals.WithoutGps:N0} without · {totals.Failed:N0} failed · {totals.Pending:N0} pending · {totals.Paused:N0} paused";
            if ((progress != null && totals != progress) || dirty)
            {
                matching = null;
                dirty = false;
                RefreshMap();
            }
            progress = totals;
        }
        catch (Exception) { if (!ct.IsCancellationRequested) IndexStatus.Text = "Index status unavailable."; }
        finally { progressBusy = false; }
    }

    private async void RefreshMap()
    {
        if (server == null || !IsVisible || lifetime.IsCancellationRequested) return;
        var ct = Cancel(ref viewJob);
        var view = Surface.View;
        var query = filter;
        var heat = Mode.SelectedIndex == 2;
        Surface.Heat = heat;
        var spacing = Mode.SelectedIndex switch { 1 => 48, 2 => 35, _ => 84 };
        var step = 360 * spacing / view.Scale;
        var total = matching;
        FilterButton.Content = $"Filters ({ActiveFilters(query)})";
        Legend.Text = heat ? "Density · Blue low / Violet medium / Orange high" :
            "✓ Available    × Replicas    – Offline    ! Missing    ± Mixed";
        try
        {
            await Task.Delay(135, ct);
            _ = TilesAsync(view, ct);
            if (!ready) return;
            var result = await Task.Run(() =>
            {
                var pins = Places.Clusters(query with { Bounds = view.Bounds }, step, ct);
                return (pins, count: total ?? Places.Count(query, ct));
            }, ct);
            if (ct.IsCancellationRequested) return;
            matching = result.count;
            Surface.ShowPins(result.pins);
            var count = result.pins.Sum(p => p.Count);
            Status.Text = matching == 0 ? ActiveFilters(query) > 0 ? "No photos match the selected filters." :
                "No photos with location information found." :
                $"{matching:N0} matching · {count:N0} in view · Zoom {view.Zoom} · Shift-drag to select · Right-click to set a point";
            if (sequence && panelPhotos.Count > 0) ShowSequence();
            if (!heat)
                foreach (var pin in result.pins.OrderByDescending(p => p.Count).Take(200))
                    _ = LoadThumbnail(pin.AssetId, image => Surface.Preview(pin.AssetId, image), ct);
        }
        catch (Exception) { if (!ct.IsCancellationRequested) Status.Text = "Could not load this area. Pan or zoom to retry."; }
    }

    private async Task LoadThumbnail(Guid id, Action<ImageSource> display, CancellationToken ct)
    {
        if (server == null || ct.IsCancellationRequested) return;
        if (cache.TryGetValue(id, out var hit)) { display(hit); return; }
        try
        {
            await readers.WaitAsync(ct);
            try
            {
                if (cache.TryGetValue(id, out hit)) { display(hit); return; }
                var image = await Task.Run(async () =>
                {
                    var thumb = await server.GetAssetThumbnailAsync(id, ct);
                    return thumb == null ? null : FormatHelpers.DecodeBitmap(thumb.Bytes);
                }, ct);
                if (ct.IsCancellationRequested || image == null) return;
                if (cache.TryAdd(id, image))
                {
                    eviction.Enqueue(id);
                    while (eviction.Count > 180) cache.Remove(eviction.Dequeue());
                }
                display(image);
            }
            finally { readers.Release(); }
        }
        catch (Exception) { /* Keep the status badge visible when no preview can be loaded. */ }
    }

    private async void FitClick(object? sender, RoutedEventArgs? e)
    {
        if (!ready) return;
        var query = filter;
        var ct = scope.Token;
        try
        {
            var box = await Task.Run(() => Places.Extent(query, ct), ct);
            if (!ct.IsCancellationRequested && query == filter && box != null) Surface.Fit(box);
        }
        catch (Exception) { if (!ct.IsCancellationRequested) Status.Text = "Could not fit this selection."; }
    }

    private void ModeChanged(object sender, SelectionChangedEventArgs e) => RefreshMap();
    private void NightClick(object sender, RoutedEventArgs e) { Surface.Night = !Surface.Night; Surface.InvalidateVisual(); }
    private void FullClick(object sender, RoutedEventArgs e) => Fullscreen?.Invoke();
    private void AreaClick(object sender, RoutedEventArgs e) => BrowseArea(Surface.View.Bounds);
    private void WorldClick(object sender, RoutedEventArgs e) => Surface.Reset();
    private void ZoomIn(object sender, RoutedEventArgs e) => Surface.Zoom(1);
    private void ZoomOut(object sender, RoutedEventArgs e) => Surface.Zoom(-1);
    private void MapsClick(object sender, RoutedEventArgs e) => ManageMaps();
    private void PrivacyClick(object sender, RoutedEventArgs e) => OpenPrivacy();
}
