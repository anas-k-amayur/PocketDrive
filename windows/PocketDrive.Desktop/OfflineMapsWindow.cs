using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using PocketDrive.Server;

namespace PocketDrive.Desktop;

public sealed class OfflineMapsWindow : Window
{
    private readonly OfflineMaps maps;
    private readonly PlacesService places;
    private readonly StackPanel list = new();
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(6) };
    internal MapPackage? Coverage { get; private set; }
    private readonly Dictionary<string,string> replacements = new();

    internal string? UpdatedId(string? selected)
    {
        if (selected == null) return null;
        return replacements.GetValueOrDefault(selected, selected);
    }
    private CancellationTokenSource? running;
    private readonly Button cancel;

    public OfflineMapsWindow(PhaseZeroServer server)
    {
        maps = server.Maps;
        places = server.Places;
        Title = "PocketDrive  ·  Offline Maps";
        Width = 580; Height = 600;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var panel = new DockPanel { Margin = new Thickness(20) };
        cancel = ActionButton("Cancel operation", () => running?.Cancel());
        DockPanel.SetDock(cancel, Dock.Bottom);
        DockPanel.SetDock(status, Dock.Bottom);
        panel.Children.Add(cancel);
        panel.Children.Add(status);
        panel.Children.Add(new ScrollViewer { Content = list, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        Content = panel;
        Closed += (_, _) => running?.Cancel();
        Refresh();
    }
    private static Button ActionButton(string text, Action action)
    {
        var button = new Button { Content = text, Padding = new Thickness(10,6,10,6), Margin = new Thickness(3) };
        button.Click += (_, _) => action();
        return button;
    }
    private void Refresh()
    {
        cancel.Visibility = running == null ? Visibility.Collapsed : Visibility.Visible;
        list.Children.Clear();
        list.Children.Add(new TextBlock { Text = "Offline Maps", FontSize = 24, FontWeight = FontWeights.SemiBold });
        list.Children.Add(new TextBlock { Text = "World overview  ·  Natural Earth 5.1.2\nImport a flat raster MBTiles file with bounds and attribution. Install only maps from trusted providers. Shared maps are available to all paired devices.", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(5,10,5,10) });
        list.Children.Add(ActionButton("Build street map from local OpenStreetMap XML…", () =>
            Run(token => OfflineOsmBuilder.InstallAsync(this, maps, token, message => status.Text = message))));
        list.Children.Add(ActionButton("Import MBTiles…", () => Import(null)));
        if (maps.Installed.Count == 0)
            list.Children.Add(new TextBlock
            {
                Text = "For more detail, import a licensed regional map from this PC or a USB drive. To use it on a phone, confirm sharing rights here, then choose this paired PC in Offline Maps on Android.",
                TextWrapping = TextWrapping.Wrap, Margin = new Thickness(5)
            });
        list.Children.Add(ActionButton("Build from a local XYZ tile folder…", BuildRegion));
        list.Children.Add(ActionButton("Import regional place boundaries…", () =>
        {
            var file = new OpenFileDialog { Filter = "PocketDrive boundaries|*.tsv" };
            if (file.ShowDialog(this) != true || !Confirm("Replace the regional place dataset for all profiles? This recalculates cached administrative labels.")) return;
            var path = file.FileName;
            Run(token => Task.Run(() => { places.SetRegions(path); return "Regional labels installed."; },token));
        }));
        if (places.Regions.Credit.Length>0)
        {
            list.Children.Add(new TextBlock { Text = places.Regions.Credit, TextWrapping = TextWrapping.Wrap });
            list.Children.Add(ActionButton("Remove regional labels", () => Run(token =>
                Task.Run(() => { places.SetRegions(null); return "Regional labels removed."; },token))));
        }
        foreach (var p in maps.Installed)
        {
            var b = p.Bounds;
            list.Children.Add(new TextBlock { Text = $"{p.Name}  ·  v{p.Version}  ·  {p.Size:N0} bytes\nZoom {p.MinZoom}–{p.MaxZoom}   [{string.Join(", ",b)}]\n{p.Attribution}\nInstalled {p.Installed.LocalDateTime:d} in PocketDrive / Maps  ·  {(p.Shared ? "Shared" : "Private")}",
                TextWrapping = TextWrapping.Wrap, Margin = new Thickness(6,22,6,6) });
            var row = new WrapPanel();
            list.Children.Add(row);
            row.Children.Add(ActionButton("Show coverage on map", () => { Coverage = p; Close(); }));
            row.Children.Add(ActionButton("Verify", () => Run(async token =>
                await maps.Verify(p, token) ? "SHA-256 verified." : "Checksum mismatch. Replace this package.")));
            row.Children.Add(ActionButton("Update…", () => Import(p)));
            row.Children.Add(ActionButton(p.Shared ? "Stop sharing" : "Share with paired devices", () =>
            {
                if (!p.Shared && !Confirm("Does this license allow redistribution? Confirm to share this package with all paired devices and enable export.")) return;
                Run(_ => Task.Run(() => { maps.Share(p.Id,!p.Shared); return "Sharing updated."; }));
            }));
            if (p.Shared) row.Children.Add(ActionButton("Export…", () =>
            {
                var save = new SaveFileDialog { Filter = "MBTiles|*.mbtiles", FileName = "region.mbtiles" };
                if (save.ShowDialog(this) == true) Run(_ => Task.Run(() => { maps.Export(p,save.FileName); return "Exported."; }));
            }));
            row.Children.Add(ActionButton("Delete", () =>
            {
                if (Confirm("Delete this map package? Photos and locations will be kept."))
                    Run(_ => Task.Run(() => { maps.Remove(p.Id); return "Map deleted."; }));
            }));
        }
    }
    private bool Confirm(string question) => MessageBox.Show(this,question,Title,MessageBoxButton.YesNo) == MessageBoxResult.Yes;
    private void BuildRegion()
    {
        var folder = new OpenFolderDialog { Title = "Select the folder containing z/x/y.png or z/x/y.jpg" };
        if (folder.ShowDialog(this) != true) return;
        var source = folder.FolderName;
        var form = new Places.MapForm(this, "Build a regional map");
        form.Label("Use tiles you own or have permission to store offline. The app reads local files only.");
        var name = form.Input("Region name");
        var version = form.Input("Version", "1");
        var credit = form.Input("Attribution including any required license URL");
        credit.MaxLength = 240;
        if (!form.Confirm("Review size")) return;
        Run(async token =>
        {
            var input = await Task.Run(() => maps.InspectRegion(source, token), token);
            token.ThrowIfCancellationRequested();
            if (!Confirm($"Build and install {name.Text} from {input.Tiles:N0} tiles ({input.Bytes:N0} bytes)? Allow space for staging and a second copy.")) return "Cancelled.";
            var progress = new Progress<double>(v => status.Text = $"Building {v:P0}");
            await maps.BuildRegion(source, input, name.Text, version.Text, credit.Text, token, progress);
            return "Region installed. Confirm redistribution rights before sharing.";
        });
    }
    private void Import(MapPackage? old)
    {
        var dialog = new OpenFileDialog { Filter = "Raster MBTiles|*.mbtiles" };
        if (dialog.ShowDialog(this) != true) return;
        var file = dialog.FileName;
        try
        {
            if (!Confirm($"Install {new System.IO.FileInfo(file).Length:N0} bytes locally? " +
                (old == null ? "" : $"This replaces {old.Name} and resets sharing."))) return;
        }
        catch (System.IO.IOException) { status.Text = "Source unavailable."; return; }
        Run(async token =>
        {
            var progress = new Progress<double>(v => status.Text = $"Importing {v:P0}");
            var installed = await maps.Import(file, token, progress, old?.Id);
            if (old != null)
            {
                foreach (var key in replacements.Keys.Where(k => replacements[k] == old.Id).ToArray())
                    replacements[key] = installed.Id;
                replacements[old.Id] = installed.Id;
            }
            return "Map installed.";
        });
    }
    private async void Run(Func<CancellationToken,Task<string>> operation)
    {
        if (running != null) return;
        using var source = running = new();
        list.IsEnabled = false;
        cancel.Visibility = Visibility.Visible;
        status.Text = "Working…";
        try { status.Text = await operation(source.Token); }
        catch (OperationCanceledException) { status.Text = "Cancelled."; }
        catch (Exception e)
        {
            status.Text = e.Message is "Map already installed." or "Not enough storage for this offline map."
                or "Choose a smaller OpenStreetMap extract." or "No supported map features were found."
                ? e.Message : "Map package is damaged, inaccessible or unsupported.";
        }
        finally { running = null; list.IsEnabled = true; Refresh(); }
    }
}
