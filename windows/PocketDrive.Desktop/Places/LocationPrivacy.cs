using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using PocketDrive.Server;

namespace PocketDrive.Desktop.Places;

public partial class PlacesView
{
    private bool Confirm(string message) => MessageBox.Show(Host, message, "PocketDrive Places",
        MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;

    // Keep long writes off the dispatcher, and reject stale results after profile changes.
    private async void Change(Action action, Action? done = null)
    {
        if (!ready) return;
        var ct = scope.Token;
        try
        {
            IsEnabled = false;
            Status.Text = "Updating Places…";
            await Task.Run(action, ct);
            if (ct.IsCancellationRequested) return;
            settings = Places.Settings(filter.ProfileId);
            Welcome.Visibility = settings.Enabled ? Visibility.Collapsed : Visibility.Visible;
            PopulateBrowse();
            UpdateProgress();
            matching = null;
            RefreshMap();
            done?.Invoke();
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested)
                MessageBox.Show(Host, ex is ArgumentException ? "Check the name, coordinates and selection." :
                    "The change could not be saved. Refresh and try again.", "PocketDrive Places");
        }
        finally { IsEnabled = true; }
    }

    private void EnableClick(object sender, RoutedEventArgs e)
    {
        var id = filter.ProfileId;
        var next = settings with { Enabled = true, Paused = false };
        Change(() => Places.Configure(id, next));
    }

    internal void OpenPrivacy()
    {
        if (!ready || server == null) return;
        var id = filter.ProfileId;
        var dialog = new MapForm(Host, "Privacy · Photo Locations · " + Profile!.DisplayName);
        dialog.Label("Location information is read from your photos and processed locally on your device. Disabling indexing stops new reads and keeps existing records until you clear them.");
        var index = dialog.Choice("Indexing", ["Disabled / cancel", "Start or resume", "Paused"],
            !settings.Enabled ? 0 : settings.Paused ? 2 : 1);
        var scan = dialog.Choice("When running", ["Continue incremental scan", "Rescan changed photos", "Rebuild index and keep manual edits"]);
        var identify = dialog.Check("Identify places with offline data", settings.Identify);
        var timeline = dialog.Check("Travel timeline", settings.Timeline);
        var suggest = dialog.Check("Allow trip suggestions", settings.Suggestions);
        dialog.Label("Synchronization shares GPS metadata, manual edits and removals only with paired phones authorized for each folder. Previously shared records can remain on other devices.");
        var sync = dialog.Check("Synchronize photo locations", settings.Sync);
        dialog.Label("Exclude folders from Places independently of backups");
        var exclusions = server.ListFolders(id).Select(f => (f.FolderId,
            Toggle: dialog.Check(f.DisplayName, settings.ExcludedFolders?.Contains(f.FolderId) == true))).ToArray();
        dialog.Label("These actions take effect separately from the settings above.");
        void Command(string name, Action action) => dialog.Button(name, () => { dialog.DialogResult = false; action(); });
        Command("Manage manual locations", () =>
        {
            Apply(new PlaceQuery(id, Source: "manual"));
            ShowPanel(filter, "map", "Manual locations");
        });
        Command("Manage hidden locations", () => ShowPanel(new PlaceQuery(id), "hidden", "Hidden locations"));
        Command("Clear search history", () =>
        {
            history.Clear();
            Apply(filter with { Search = null });
            Suggestions();
            SavePreferences();
        });
        Command("Clear place cache", () => Change(() => Places.ClearPlaceCache(id), HideSheet));
        Command("Clear timeline and trips", () =>
        {
            if (Confirm("Delete all trip groupings for this profile? Capture dates remain available."))
                Change(() => Places.ClearTimeline(id), () => Apply(filter with { TripId = null }));
        });
        var keep = dialog.Check("Keep manual locations when clearing GPS", true);
        Command("Clear indexed GPS metadata", () =>
        {
            bool retain = keep.IsChecked == true;
            if (!Confirm($"Stop indexing and clear extracted and synchronized GPS, place cache, trips and map history for this profile? " +
                (retain ? "Manual locations will remain." : "Manual locations will be removed.") +
                " Original photos and verified backups remain. Synchronized removals may propagate to paired devices.")) return;
            Change(() => Places.Clear(id, retain), () =>
            {
                copied = null;
                history.Clear();
                Apply(new PlaceQuery(id));
                Suggestions();
                Surface.Reset();
                SavePreferences();
            });
        });
        if (!dialog.Confirm()) return;
        var options = new PlacesSettings(index.SelectedIndex != 0, index.SelectedIndex == 2, sync.IsChecked == true,
            identify.IsChecked == true, timeline.IsChecked == true, timeline.IsChecked == true && suggest.IsChecked == true,
            exclusions.Where(f => f.Toggle.IsChecked == true).Select(f => f.FolderId).ToArray());
        var rescan = scan.SelectedIndex;
        HideSheet();
        Surface.ShowPins([]);
        Cancel(ref viewJob);
        copied = null;
        cache.Clear();
        eviction.Clear();
        Change(() =>
        {
            Places.Configure(id, options);
            if (options.Enabled && !options.Paused && rescan != 0) Places.Rescan(id, rescan == 2);
        }, () => Apply(filter with { TripId = options.Timeline ? filter.TripId : null }));
    }

    private static string Decimal(double number) => number.ToString("G", CultureInfo.InvariantCulture);
    private static string? Optional(TextBox field) => string.IsNullOrWhiteSpace(field.Text) ? null : field.Text.Trim();

    private async void Edit(string action, double? latitude = null, double? longitude = null)
    {
        var ids = allMatching ? null : selected.ToArray();
        if (ids is { Length: 0 }) { Status.Text = "Select photos to edit."; return; }
        var query = panelQuery;
        var ct = panelJob.Token;
        string? name = null;
        try
        {
            var counts = await Task.Run(() => (count: ids?.Length ?? Places.Count(query, ct),
                located: Places.LocatedCount(query, ids)), ct);
            if (ct.IsCancellationRequested || counts.count == 0) return;
            string summary;
            if (action == "manual")
            {
                var dialog = new MapForm(Host, "Edit photo location");
                dialog.Label("Enter decimal degrees or right-click the map with photos selected. Originals are never changed.");
                var lat = dialog.Input("Latitude", Decimal(latitude ?? Surface.View.Latitude));
                var lon = dialog.Input("Longitude", Decimal(longitude ?? Surface.View.Longitude));
                var place = dialog.Input("Optional place name");
                void Fill(double a, double b, string? label) { lat.Text = Decimal(a); lon.Text = Decimal(b); place.Text = label ?? ""; }
                if (copied is { } point) dialog.Button("Use copied point", () => Fill(point.Lat, point.Lon, point.Name));
                var saved = Places.Saved(query.ProfileId);
                if (saved.Count > 0)
                {
                    var favorite = dialog.Choice("Saved place", saved.Select(s => s.Name).Prepend("Choose…"));
                    favorite.SelectionChanged += (_, _) =>
                    {
                        if (favorite.SelectedIndex <= 0) return;
                        var s = saved[favorite.SelectedIndex - 1];
                        Fill(s.Latitude, s.Longitude, s.Name);
                    };
                }
                var town = dialog.Choice("Offline place (type to search)", World.Towns.Select(t => t.Name + " · " + t.Country).Prepend("Choose…"));
                town.IsEditable = true;
                town.SelectionChanged += (_, _) =>
                {
                    if (town.SelectedIndex <= 0) return;
                    var entry = World.Towns.ElementAt(town.SelectedIndex - 1);
                    Fill(entry.Center.Latitude, entry.Center.Longitude, entry.Name);
                };
                if (!dialog.Confirm("Review")) return;
                if (!Coordinates(lat.Text, lon.Text, out var a, out var b))
                {
                    MessageBox.Show(Host, "Enter latitude from −90 to 90 and longitude from −180 to 180.");
                    return;
                }
                name = Optional(place);
                latitude = a;
                longitude = b;
                summary = $"Set {name ?? "manual location"} at latitude {Decimal(a)}, longitude {Decimal(b)}? This overrides any existing location.";
            }
            else summary = action switch
            {
                "hidden" => "Hide selected locations from the map?",
                "removed" => "Remove indexed coordinates and overrides from PocketDrive? Synced devices may receive the removal. Original files keep their EXIF.",
                _ => "Remove overrides and show original coordinates when available?"
            };
            if (!Confirm($"{counts.count:N0} selected · {counts.located:N0} already located\n{summary}\nMedia files remain unchanged.")) return;
            Change(() => Places.Edit(query, ids, action, latitude, longitude, name, counts.count), () =>
            {
                ResetSelection();
                offset = 0;
                LoadPanel();
            });
        }
        catch (Exception) { if (!ct.IsCancellationRequested) Status.Text = "Could not prepare this selection."; }
    }

    private void SavedClick(object sender, RoutedEventArgs e)
    {
        if (!ready) return;
        var id = filter.ProfileId;
        var saved = Places.Saved(id);
        var dialog = new MapForm(Host, "Saved places");
        var choice = dialog.Choice("Choose a place", saved.Select(s => $"{s.Icon} {s.Name} · {s.RadiusKm} km").Prepend("New place at map center"));
        var operation = dialog.Choice("Action", ["Filter by radius", "Edit", "Delete"]);
        if (!dialog.Confirm()) return;
        if (choice.SelectedIndex <= 0)
        {
            EditSaved(new SavedPlace(Guid.NewGuid(), "", Surface.View.Latitude, Surface.View.Longitude));
            return;
        }
        var place = saved[choice.SelectedIndex - 1];
        switch (operation.SelectedIndex)
        {
            case 1: EditSaved(place); break;
            case 2:
                if (Confirm("Remove this saved place?")) Change(() => Places.DeleteSaved(id, place.Id),
                    () => Apply(filter with { Near = filter.Near?.Id == place.Id ? null : filter.Near }));
                break;
            default:
                Apply(filter with { Near = place });
                ShowPanel(filter, "map", place.Name);
                Surface.SetView(Surface.View with { Latitude = place.Latitude, Longitude = place.Longitude, Zoom = 11 });
                FitClick(null, null);
                break;
        }
    }

    private void EditSaved(SavedPlace s)
    {
        var id = filter.ProfileId;
        var dialog = new MapForm(Host, "Save a place");
        var name = dialog.Input("Name", s.Name);
        var lat = dialog.Input("Latitude", Decimal(s.Latitude));
        var lon = dialog.Input("Longitude", Decimal(s.Longitude));
        var radius = dialog.Input("Radius (km)", Decimal(s.RadiusKm));
        var icon = dialog.Input("Optional icon", s.Icon);
        if (!dialog.Confirm("Save")) return;
        if (!Coordinates(lat.Text, lon.Text, out var a, out var b) || !Number(radius.Text, out var km) ||
            km is <= 0 or > 20100 || Optional(name) == null)
        {
            MessageBox.Show(Host, "Enter a name, valid coordinates and a positive radius up to 20,100 km.");
            return;
        }
        var place = new SavedPlace(s.Id, name.Text.Trim(), a, b, km, Optional(icon));
        Change(() => Places.Save(id, place), () =>
        {
            if (filter.Near?.Id == s.Id) Apply(filter with { Near = place });
        });
    }
}
