using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using PocketDrive.Server;

namespace PocketDrive.Desktop.Places;

public partial class PlacesView
{
    private const int PageSize = 32;
    private PlaceQuery panelQuery = new(Guid.Empty);
    private string category = "map", title = "";
    private int offset, totalPhotos;
    private bool sequence, allMatching;
    private IReadOnlyList<PlacePhoto> panelPhotos = [];
    private readonly HashSet<Guid> selected = [];
    private Button? selectionButton;
    private (double Lat, double Lon, string? Name)? copied;

    private void PopulateBrowse()
    {
        Browse.Items.Clear();
        void Add(string key, string name) => Browse.Items.Add(new ComboBoxItem { Content = name, Tag = key });
        Add("", "Browse photos…");
        Add("map", "All on map");
        Add("without", "Photos Without Location");
        Add("pending", "Pending inspection");
        Add("failed", "Unavailable or failed");
        Add("hidden", "Hidden locations");
        if (settings.Identify)
        {
            Add("country", "Countries");
            Add("state", "States");
            Add("district", "Districts");
            Add("city", "Cities");
        }
        Add("place", "Places");
        Add("frequent", "Frequently visited");
        Add("recent", "Recently visited");
        Add("manual", "Manually named");
        if (settings.Timeline)
        {
            Add("year", "Timeline · Year");
            Add("month", "Timeline · Month");
            Add("day", "Timeline · Day");
            Add("trip", "Trips");
        }
        Browse.SelectedIndex = 0;
    }

    private void BrowseChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ready || Browse.SelectedItem is not ComboBoxItem item || item.Tag is not string key || key.Length == 0) return;
        Browse.SelectedIndex = 0;
        ShowPanel(filter, key, (string)item.Content);
    }

    private static string Date(long time) => time is > 0 and <= 253402300799999
        ? DateTimeOffset.FromUnixTimeMilliseconds(time).UtcDateTime.ToString("dd MMM yyyy") : "Unknown date";
    private static string Dates(long start, long end) => Date(start) == Date(end) ? Date(start) : $"{Date(start)} – {Date(end)}";

    private void BrowseArea(GeoBounds box) => BrowseArea(box, "Selected area");
    private void BrowseArea(GeoBounds box, string caption)
    {
        if (ready) ShowPanel(filter with { Bounds = box }, "map", caption);
    }

    private void ShowPanel(PlaceQuery query, string type, string caption)
    {
        title = caption;
        panelQuery = type is "without" or "pending" or "failed" or "hidden" ? query with { Section = type } : query;
        category = type;
        offset = 0;
        ResetSelection();
        Sheet.Visibility = Visibility.Visible;
        LoadPanel();
    }

    private void HideSheet()
    {
        Cancel(ref panelJob);
        ResetSelection();
        panelPhotos = [];
        sequence = false;
        Surface.Sequence = [];
        Surface.InvalidateVisual();
        Cards.Children.Clear();
        Actions.Children.Clear();
        Sheet.Visibility = Visibility.Collapsed;
    }

    private void ResetSelection()
    {
        selected.Clear();
        allMatching = false;
    }

    private async void LoadPanel()
    {
        if (!ready) return;
        var ct = Cancel(ref panelJob);
        var query = panelQuery;
        var key = category;
        var skip = offset;
        Heading.Text = title;
        Cards.Children.Clear();
        Actions.Children.Clear();
        Scroller.ScrollToTop();
        Prev.IsEnabled = Next.IsEnabled = false;
        Page.Text = "Loading…";
        panelPhotos = [];
        Surface.Sequence = [];
        Surface.InvalidateVisual();
        try
        {
            if (key is "map" or "without" or "pending" or "failed" or "hidden")
            {
                var result = await Task.Run(() => (Places.Photos(query, skip, PageSize, ct), Places.Count(query, ct)), ct);
                if (ct.IsCancellationRequested) return;
                (panelPhotos, totalPhotos) = result;
                if (sequence) ShowSequence();
                ShowActions();
                foreach (var photo in panelPhotos) PhotoCard(photo, ct);
                Next.IsEnabled = skip + PageSize < totalPhotos;
                Page.Text = $"{totalPhotos:N0} items";
            }
            else if (key == "trip")
            {
                var trips = await Task.Run(() => Places.Trips(query.ProfileId, skip, query), ct);
                if (ct.IsCancellationRequested) return;
                ShowTrips(trips);
                Next.IsEnabled = trips.Count > PageSize;
                Page.Text = $"From {skip + 1}";
            }
            else
            {
                var groups = await Task.Run(() => Places.Groups(query, key, skip, PageSize + 1, ct), ct);
                if (ct.IsCancellationRequested) return;
                foreach (var group in groups.Take(PageSize))
                {
                    var line = new DockPanel();
                    var thumb = Preview(group.AssetId, ct);
                    DockPanel.SetDock(thumb, Dock.Left);
                    line.Children.Add(thumb);
                    line.Children.Add(Note($"{group.Name} · {group.Count:N0}\n{Dates(group.First, group.Last)}"));
                    var button = ActionButton(Cards, "", () => OpenGroup(group));
                    button.Content = line;
                    button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
                }
                Next.IsEnabled = groups.Count > PageSize;
                Page.Text = $"Page {1 + skip / PageSize}";
            }
            Prev.IsEnabled = skip > 0;
            if (Cards.Children.Count == 0) Cards.Children.Add(Note("No photos match the selected filters."));
        }
        catch (Exception) { if (!ct.IsCancellationRequested) Page.Text = "Could not load."; }
    }

    private void OpenGroup(PlaceGroup group)
    {
        var next = category switch
        {
            "country" => filter with { Country = group.Name },
            "state" => filter with { State = group.Name },
            "district" => filter with { District = group.Name },
            "city" => filter with { City = group.Name },
            "manual" => filter with { Place = group.Name, Source = "manual" },
            "year" or "month" or "day" => filter with { CaptureDay = group.Name, Ascending = true },
            _ => filter with { Place = group.Name }
        };
        Apply(next);
        ShowPanel(next, "map", group.Name);
        Surface.Fit(group.Bounds);
    }

    private void ShowSequence()
    {
        Surface.Sequence = panelPhotos.Where(p => p.Latitude != null && p.CapturedAt > 0)
            .OrderBy(p => p.CapturedAt).Select(p => new Point(p.Longitude!.Value, p.Latitude!.Value)).ToArray();
        Surface.InvalidateVisual();
    }

    private static TextBlock Note(string text) => new() { Text = text, FontSize = 12, Margin = new Thickness(0, 1, 0, 5) };

    private static Button ActionButton(Panel owner, string caption, Action action)
    {
        var button = new Button { Content = caption, FontSize = 12 };
        button.Click += (_, _) => action();
        owner.Children.Add(button);
        return button;
    }

    private Image Preview(Guid assetId, CancellationToken ct)
    {
        var image = new Image { Width = 70, Height = 62, Stretch = Stretch.UniformToFill, Margin = new Thickness(0, 0, 8, 5) };
        _ = LoadThumbnail(assetId, bitmap => image.Source = bitmap, ct);
        return image;
    }

    private void ShowActions()
    {
        selectionButton = ActionButton(Actions, "", () =>
        {
            allMatching = !allMatching;
            selected.Clear();
            LoadPanel();
        });
        SelectionText();
        ActionButton(Actions, panelQuery.Ascending ? "Newest" : "Oldest", () =>
        {
            panelQuery = panelQuery with { Ascending = !panelQuery.Ascending };
            offset = 0;
            LoadPanel();
        });
        ActionButton(Actions, "Edit location", () => Edit("manual"));
        ActionButton(Actions, "Restore original", () => Edit("clear"));
        ActionButton(Actions, "Hide", () => Edit("hidden"));
        ActionButton(Actions, "Remove location", () => Edit("removed"));
        if (settings.Timeline && category == "map")
        {
            ActionButton(Actions, "Trip…", TripSelection);
            ActionButton(Actions, sequence ? "Stop sequence" : "Sequence", () => { sequence = !sequence; LoadPanel(); });
            if (sequence) Actions.Children.Add(Note("Approximate photo sequence for this page, sorted by capture time."));
        }
    }

    private void SelectionText()
    {
        if (selectionButton != null) selectionButton.Content = allMatching ? "Deselect all" : $"Select all ({selected.Count} selected)";
    }

    private void PhotoCard(PlacePhoto photo, CancellationToken ct)
    {
        var stack = new StackPanel();
        var box = new CheckBox { Content = Note(photo.Name), IsChecked = allMatching || selected.Contains(photo.AssetId),
            IsEnabled = !allMatching, FontWeight = FontWeights.SemiBold };
        box.Click += (_, _) =>
        {
            if (box.IsChecked == true) selected.Add(photo.AssetId);
            else selected.Remove(photo.AssetId);
            SelectionText();
        };
        stack.Children.Add(box);
        var line = new DockPanel();
        line.Children.Add(Preview(photo.AssetId, ct));
        var place = string.Join(", ", new[] { photo.PlaceName, photo.Country }.Where(n => n != null).Distinct());
        var location = photo.Latitude != null ? FormattableString.Invariant($"{photo.Latitude:F5}, {photo.Longitude:F5} · {photo.Source}") : photo.Status;
        line.Children.Add(Note($"{Date(photo.CapturedAt)} · {photo.Album}\n{place}\n{location}"));
        stack.Children.Add(line);
        var status = photo.Availability switch
        {
            "offline" => "Backup drive disconnected.",
            "missing" => "Backup file missing.",
            _ => $"{photo.AvailableCopies} available copies"
        };
        var summary = Note(status);
        stack.Children.Add(summary);
        var buttons = new WrapPanel();
        GalleryItemView? detail = null;
        var open = ActionButton(buttons, "Open photo", () =>
        {
            if (detail == null || server == null || ct.IsCancellationRequested) return;
            var viewer = new MediaViewerWindow(server, [detail], 0) { Owner = Host };
            viewer.ShowDialog();
            if (viewer.MediaStateChanged) { LoadPanel(); matching = null; RefreshMap(); }
        });
        var locate = ActionButton(buttons, "Gallery", () => { if (detail != null) Locate?.Invoke(detail); });
        open.IsEnabled = locate.IsEnabled = false;
        if (photo.Latitude is double lat && photo.Longitude is double lon)
            ActionButton(buttons, "Copy point", () => { copied = (lat, lon, photo.PlaceName); Status.Text = "Point copied for Edit location."; });
        stack.Children.Add(buttons);
        Cards.Children.Add(new Border { Child = stack, BorderBrush = Brushes.LightGray, BorderThickness = new Thickness(0, 0, 0, 1), Padding = new Thickness(0, 6, 0, 5) });
        _ = ResolveAsync();
        async Task ResolveAsync()
        {
            try
            {
                var item = await Task.Run(() => server!.GetAssetDetail(photo.AssetId), ct);
                if (ct.IsCancellationRequested || item == null || item.ProfileId != filter.ProfileId) return;
                detail = item;
                open.IsEnabled = locate.IsEnabled = true;
                summary.Text = $"{status} · {item.OriginDeviceName ?? item.FolderName} · " +
                    string.Join(", ", item.Replicas.Select(r => r.LocationName).Distinct());
            }
            catch (Exception) { /* Leave metadata visible if media details are unavailable. */ }
        }
    }

    private void CloseSheet(object sender, RoutedEventArgs e) => HideSheet();
    private void PrevClick(object sender, RoutedEventArgs e) { offset = Math.Max(0, offset - PageSize); LoadPanel(); }
    private void NextClick(object sender, RoutedEventArgs e) { offset += PageSize; LoadPanel(); }
}
