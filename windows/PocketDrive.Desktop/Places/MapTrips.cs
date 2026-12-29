using System.Windows;
using System.Windows.Controls;
using PocketDrive.Server;

namespace PocketDrive.Desktop.Places;

public partial class PlacesView
{
    private void ShowTrips(IReadOnlyList<PlaceTrip> trips)
    {
        var profile = filter.ProfileId;
        if (settings.Suggestions) ActionButton(Actions, "Regenerate suggestions", Generate);
        else Actions.Children.Add(Note("Allow trip suggestions in Privacy to generate groups."));
        foreach (var t in trips.Take(PageSize))
        {
            var title = $"{t.Name} · {t.Count:N0}\n{Dates(t.First, t.Last)}" + (t.Automatic ? " · Suggested" : "");
            var open = ActionButton(Cards, "", () =>
            {
                Apply(filter with { TripId = t.Id, Ascending = true });
                ShowPanel(filter, "map", t.Name);
                FitClick(null, null);
            });
            open.Content = Note(title);
            var buttons = new WrapPanel();
            ActionButton(buttons, "Rename", () =>
            {
                var value = PromptDialog.AskText(Host, "Rename trip", "Trip name", t.Name);
                if (value != null) Change(() => Places.RenameTrip(profile, t.Id, value), LoadPanel);
            });
            ActionButton(buttons, "Merge", async () =>
            {
                var into = await ChooseTrip(t.Id);
                if (into != null && Confirm($"Merge {t.Name} into {into.Name}?"))
                    Change(() => Places.MergeTrips(profile, t.Id, into.Id), LoadPanel);
            });
            ActionButton(buttons, "Delete", () =>
            {
                if (!Confirm("Delete this trip grouping? Photos and backups will remain.")) return;
                Change(() => Places.DeleteTrip(profile, t.Id), () =>
                {
                    if (filter.TripId == t.Id) Apply(filter with { TripId = null });
                    else LoadPanel();
                });
            });
            Cards.Children.Add(buttons);
        }
    }

    private void Generate()
    {
        var dialog = new MapForm(Host, "Trip suggestions");
        dialog.Label("Regenerate automatic groups across this profile using photos with capture dates. Edited trips are preserved.");
        var inactivity = dialog.Input("Maximum gap (hours)", "48");
        var distance = dialog.Input("Maximum distance between consecutive photos (km)", "100");
        var minimum = dialog.Input("Minimum photos", "3");
        var minutes = dialog.Input("Minimum duration (minutes)", "30");
        if (!dialog.Confirm("Regenerate")) return;
        var profile = filter.ProfileId;
        var ct = scope.Token;
        if (int.TryParse(inactivity.Text, out var gap) && Number(distance.Text, out var km) &&
            int.TryParse(minimum.Text, out var count) && int.TryParse(minutes.Text, out var duration))
            Change(() => Places.GenerateTrips(profile, gap, km, count, duration, ct), LoadPanel);
        else MessageBox.Show(Host, "Enter numeric thresholds.");
    }

    private async Task<PlaceTrip?> ChooseTrip(Guid? exclude = null)
    {
        var ct = panelJob.Token;
        var id = filter.ProfileId;
        for (int skip = 0; ; skip += 100)
        {
            IReadOnlyList<PlaceTrip> list;
            try { list = await Task.Run(() => Places.Trips(id, skip), ct); }
            catch (Exception) { return null; }
            if (ct.IsCancellationRequested) return null;
            var choices = list.Where(t => t.Id != exclude).ToArray();
            var form = new MapForm(Host, "Choose another trip");
            var options = choices.Select(t => $"{t.Name} · {Date(t.First)}").ToList();
            if (list.Count == 100) options.Add("Next page…");
            if (options.Count == 0) { Status.Text = "No other trips available."; return null; }
            var choice = form.Choice("Trip", options);
            if (!form.Confirm()) return null;
            if (choice.SelectedIndex < choices.Length) return choices[choice.SelectedIndex];
        }
    }

    private async void TripSelection()
    {
        var query = panelQuery;
        var ids = allMatching ? null : selected.ToArray();
        if (ids is { Length: 0 }) { Status.Text = "Select photos to group."; return; }
        List<string> choices = ["Create a trip", "Add to trip"];
        if (query.TripId != null) choices.AddRange(["Remove from this trip", "Split into new trip"]);
        var dialog = new MapForm(Host, "Edit trip");
        var operation = dialog.Choice($"{ids?.Length ?? totalPhotos} photos selected", choices);
        if (!dialog.Confirm()) return;
        switch (operation.SelectedIndex)
        {
            case 1:
                var target = await ChooseTrip(query.TripId);
                if (target != null) Change(() => Places.ChangeTrip(query, ids, target.Id, true), HideSheet);
                break;
            case 2:
                Change(() => Places.ChangeTrip(query, ids, query.TripId!.Value, false), HideSheet);
                break;
            default:
                var name = PromptDialog.AskText(Host, "New trip", "Trip name");
                bool split = operation.SelectedIndex == 3;
                if (name != null) Change(() => Places.CreateTrip(query, ids, name, split), HideSheet);
                break;
        }
    }
}
