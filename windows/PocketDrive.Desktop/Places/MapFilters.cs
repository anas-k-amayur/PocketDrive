using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using PocketDrive.Server;

namespace PocketDrive.Desktop.Places;

public partial class PlacesView
{
    private static int ActiveFilters(PlaceQuery q) => new object?[] { q.FolderId, q.DeviceId, q.LocationId, q.Album,
        q.MediaType, q.Availability, q.Source, q.From ?? q.Until, q.CaptureDay, q.Search, q.Country, q.State, q.District, q.City, q.Place, q.Near, q.TripId }.Count(i => i != null);

    private void Apply(PlaceQuery query)
    {
        if (!ready || query.ProfileId != filter.ProfileId) return;
        filter = query;
        Search.Text = query.Search ?? "";
        HideSheet();
        matching = null;
        Surface.ShowPins([]);
        RefreshMap();
    }

    private void ClearFilters(object sender, RoutedEventArgs e) => Apply(new PlaceQuery(filter.ProfileId));

    private void Suggestions()
    {
        var term = Search.Text;
        Search.ItemsSource = history.Concat(server!.Places.Regions.Names).Concat(World.Countries.Select(c => c.Name)).Concat(
            World.Towns.Select(t => t.Name)).Distinct().ToArray();
        Search.Text = term;
    }

    private void SearchKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) SearchClick(sender, e);
    }

    private void SearchClick(object sender, RoutedEventArgs e)
    {
        if (!ready) return;
        var term = Search.Text.Trim();
        if (term.Length == 0) { Apply(filter with { Search = null }); return; }
        history.Remove(term);
        history.Insert(0, term);
        if (history.Count > 12) history.RemoveAt(12);
        Suggestions();
        var ll = term.Split(',');
        if (ll.Length == 2 && Coordinates(ll[0], ll[1], out var lat, out var lon))
        {
            Apply(filter with { Search = null });
            Surface.SetView(Surface.View with { Latitude = lat, Longitude = lon, Zoom = 14 });
            return;
        }
        var query = filter with { Search = term };
        Apply(query);
        var country = World.Countries.FirstOrDefault(c => c.Name.Equals(term, StringComparison.CurrentCultureIgnoreCase));
        var town = World.Towns.FirstOrDefault(t => t.Name.Equals(term, StringComparison.CurrentCultureIgnoreCase));
        ShowPanel(query, "map", term);
        if (country != null)
        {
            var points = country.Rings.SelectMany(r => r).ToArray();
            Surface.Fit(new GeoBounds(points.Min(p => p.Latitude), points.Min(p => p.Longitude),
                points.Max(p => p.Latitude), points.Max(p => p.Longitude)));
        }
        else if (town != null)
            Surface.SetView(Surface.View with { Latitude = town.Center.Latitude, Longitude = town.Center.Longitude, Zoom = 10 });
        else FitClick(null, null);
    }

    private static bool Coordinates(string a, string b, out double lat, out double lon)
    {
        lon = 0;
        return Number(a, out lat) && Number(b, out lon) && lat is >= -90 and <= 90 && lon is >= -180 and <= 180;
    }
    internal static bool Number(string text, out double result) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out result) && double.IsFinite(result);

    private async void FiltersClick(object sender, RoutedEventArgs e)
    {
        if (!ready || server == null) return;
        var q = filter;
        var ct = scope.Token;
        try
        {
            var choices = await Task.Run(() => (
                folders: server.ListFolders(q.ProfileId),
                devices: server.GetTrustedDevices(true).Where(d => d.ProfileId == q.ProfileId).ToList(),
                locations: server.ListLocations(),
                albums: server.ListAlbums(q.ProfileId)), ct);
            if (ct.IsCancellationRequested || filter != q) return;
            var form = new MapForm(Host, "Filter photos · " + Profile!.DisplayName);
            Func<Guid?> ById(string label, IEnumerable<(Guid Id, string Name)> rows, Guid? id)
            {
                var items = rows.ToList();
                var picker = form.Choice(label, items.Select(r => r.Name).Prepend("Any"), items.FindIndex(r => r.Id == id) + 1);
                return () => picker.SelectedIndex <= 0 ? null : items[picker.SelectedIndex - 1].Id;
            }
            Func<string?> ByName(string label, IEnumerable<string> names, string? current)
            {
                var items = names.ToList();
                var picker = form.Choice(label, items.Prepend("Any"), items.IndexOf(current ?? "") + 1);
                return () => picker.SelectedIndex <= 0 ? null : items[picker.SelectedIndex - 1];
            }
            if (q.Near != null || q.TripId != null || q.Search != null) form.Label("Clear all filters on the map to remove radius, trip and search constraints.");
            var folder = ById("Device folder", choices.folders.Select(f => (f.FolderId, f.DisplayName)), q.FolderId);
            var device = ById("Source device", choices.devices.Select(d => (d.DeviceId, d.Name)), q.DeviceId);
            var destination = ById("Backup destination", choices.locations.Select(l => (l.Id, l.DisplayName)), q.LocationId);
            var album = ByName("Album", choices.albums, q.Album);
            var type = ByName("Media type", ["photo", "video"], q.MediaType);
            var availability = ByName("Backup availability", ["available", "offline", "missing", "multiple"], q.Availability);
            var source = ByName("Location source", ["original", "manual", "exif", "video", "sync"], q.Source);
            var country = ByName("Country", World.Countries.Select(c => c.Name).Order(), q.Country);
            var state = form.Input("State (regional dataset)", q.State);
            var district = form.Input("District (regional dataset)", q.District);
            var city = form.Input("City (regional dataset)", q.City);
            var place = form.Input("Place name (exact)", q.Place);
            var date = form.Choice("Capture date (UTC)", ["Any", "Today", "Yesterday", "Last 7 days", "Last 30 days",
                "Current month", "Current year", "Custom range", "Year of start date", "Month of start date"],
                q.From != null || q.Until != null ? 7 : 0);
            form.Label("Start date");
            var start = form.Add(new DatePicker { SelectedDate = q.From.HasValue ? DateTimeOffset.FromUnixTimeMilliseconds(q.From.Value).UtcDateTime : DateTime.UtcNow.Date });
            form.Label("End date (inclusive)");
            var end = form.Add(new DatePicker { SelectedDate = q.Until.HasValue ? DateTimeOffset.FromUnixTimeMilliseconds(q.Until.Value - 1).UtcDateTime : DateTime.UtcNow.Date });
            if (!form.Confirm()) return;
            var today = DateTime.UtcNow.Date;
            var first = start.SelectedDate ?? today;
            (DateTime? from, DateTime? until) = date.SelectedIndex switch
            {
                1 => (today, today.AddDays(1)),
                2 => (today.AddDays(-1), today),
                3 => (today.AddDays(-6), today.AddDays(1)),
                4 => (today.AddDays(-29), today.AddDays(1)),
                5 => (today.AddDays(1 - today.Day), today.AddDays(1 - today.Day).AddMonths(1)),
                6 => (new DateTime(today.Year, 1, 1), new DateTime(today.Year + 1, 1, 1)),
                7 => (first, (end.SelectedDate ?? today).AddDays(1)),
                8 => (new DateTime(first.Year, 1, 1), new DateTime(first.Year + 1, 1, 1)),
                9 => (first.AddDays(1 - first.Day), first.AddDays(1 - first.Day).AddMonths(1)),
                _ => ((DateTime?)null, (DateTime?)null)
            };
            if (until <= from) { Status.Text = "End date must be on or after the start date."; return; }
            static long? Milliseconds(DateTime? date) => date == null ? null :
                new DateTimeOffset(DateTime.SpecifyKind(date.Value, DateTimeKind.Utc)).ToUnixTimeMilliseconds();
            static string? Value(TextBox text) => string.IsNullOrWhiteSpace(text.Text) ? null : text.Text.Trim();
            Apply(q with { State = Value(state), District = Value(district), City = Value(city), FolderId = folder(), DeviceId = device(), LocationId = destination(), Album = album(),
                MediaType = type(), Source = source(), Availability = availability(), From = Milliseconds(from),
                Until = Milliseconds(until), CaptureDay = null, Country = country(), Place = string.IsNullOrWhiteSpace(place.Text) ? null : place.Text.Trim() });
        }
        catch (Exception) { if (!ct.IsCancellationRequested) Status.Text = "Could not apply these filters."; }
    }
}
