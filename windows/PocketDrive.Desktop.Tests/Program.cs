using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using PocketDrive.Desktop;
using PocketDrive.Desktop.Places;
using PocketDrive.Server;
using System.IO;
using System.Net;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.Data.Sqlite;

internal static class Program
{
    // Pump the dispatcher with the desktop styles but never invoke production
    // startup, default local state discovery, a tray icon or an external listener.
    static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    [STAThread]
    static void Main(string[] args)
    {
        var app = new App(resourcesOnly: true);
        app.InitializeComponent();
        app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        var view = new Viewport(-10, 179, 4, 800, 600);
        var point = view.Pixel(-23, -170);
        var magnified = view.Magnify(3, point).Pixel(-23, -170);
        Check((point - magnified).Length < .0001, "zoom anchored at photo");
        Check(view.Bounds.West > view.Bounds.East, "crossing bounds");
        var fit = view.Fit(new GeoBounds(-5, 175, 5, -175));
        Check(fit.Longitude == -180 && fit.Zoom >= 4, "short arc fit");
        Check(view.Pixel(90, 0) == view.Pixel(Viewport.Limit, 0), "pole clamping");
        var region = view.Fit(new GeoBounds()).Bounds;
        Check(region.North == 90 && region.South == -90, "full world includes polar assets");
        foreach (var side in new[] { 256, 512 })
        {
            var pixels = new byte[side * side];
            for (var i = 0; i < pixels.Length; i++)
                pixels[i] = (byte)((i % side) / (side / 32) + (i / side) / (side / 32) * 5);
            var parent = BitmapSource.Create(side,side,96,96,PixelFormats.Gray8,null,pixels,side);
            parent.Freeze();
            foreach (var (level,x,y) in new[] { (0,0,0), (1,-1,0), (2,6,7), (5,-1,31) })
            {
                var child = MapSurface.TileImage.From(parent,level,x,y);
                int width = side >> level;
                var data = new byte[width * width];
                child.Image.CopyPixels(data,width,0);
                int mask = (1 << level) - 1;
                int start = ((y & mask) * side + (x & mask)) * width;
                Check(child.Image.IsFrozen && child.Image.PixelWidth == width && child.Image.PixelHeight == width &&
                    child.Levels == level && data[0] == pixels[start] &&
                    data[^1] == pixels[start + (width - 1) * (side + 1)], "Parent crop offset and scale");
            }
        }
        var map = new MapSurface();
        map.Measure(new Size(800, 600));
        map.Arrange(new Rect(0, 0, 800, 600));
        map.UpdateLayout();
        map.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
        timer.Start();
        Dispatcher.PushFrame(frame);
        int[] Render()
        {
            map.UpdateLayout();
            var bitmap = new RenderTargetBitmap(800, 600, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(map);
            var pixels = new int[800 * 600];
            bitmap.CopyPixels(pixels, 800 * 4, 0);
            return pixels;
        }
        var world = Render();
        var initial = map.View;
        Check(world.Distinct().Count() > 10, "local country rendering");
        var close = new Viewport(10,76.3,8,800,600);
        map.Detail = AtlasDetail.Load(close,default);
        Check(map.Detail.Any(d => d.Cell.Shapes[6].Bounds.Width > 0 && d.Cell.Labels.Count > 0), "Built-in roads and towns");
        map.SetView(close);
        Check(Render().Distinct().Count() > 30, "Regional geography rendering");
        map.SetView(initial);
        map.ShowPins([new PlaceCluster(new GeoBounds(), 0, 0, Guid.NewGuid(), 3, 1, 1, 1, 0, 0, 0)]);
        var markers = Render();
        Check(!markers.SequenceEqual(world), "draw mixed cluster");
        map.Heat = true;
        map.InvalidateVisual();
        var heat = Render();
        Check(!heat.SequenceEqual(world) && !heat.SequenceEqual(markers), "draw density");
        var test = ProfileSwitch(args.Contains("--benchmark"));
        var run = new DispatcherFrame();
        test.ContinueWith(_ => run.Continue = false, TaskScheduler.FromCurrentSynchronizationContext());
        Dispatcher.PushFrame(run);
        test.GetAwaiter().GetResult();
        Console.WriteLine("WPF Places map loading, profile switching, rendering and projection tests passed.");
    }

    private static async Task ProfileSwitch(bool benchmark)
    {
        var root = Directory.CreateTempSubdirectory("places-wpf-");
        try
        {
            await using var server = await PhaseZeroServer.StartAsync(root.FullName, IPAddress.Loopback, 0);
            if (!benchmark) await OsmRegression.Run(server.Maps, root.FullName);
            var first = server.CreateProfile("First");
            var second = server.CreateProfile("Second");
            var folder = server.CreateFolder(first.ProfileId, "Synthetic");
            var previous = new TrustedDevice("Synthetic handset", DateTimeOffset.UtcNow, Guid.NewGuid(),
                folder.FolderId, folder.DisplayName, first.ProfileId, first.DisplayName);
            var choices = PhoneRecovery.Candidates([previous, previous with { RevokedAt = DateTimeOffset.UtcNow },
                previous with { ProfileId = second.ProfileId }], [folder]);
            Check(choices.Length == 1 && choices.Single().Device == previous &&
                PhoneRecovery.Candidates([previous], [folder with { Archived = true }]).Length == 0,
                "Recovery must list active pairings in their original profile and folder.");
            var session = server.CreatePairingSession();
            using (var normal = JsonDocument.Parse(PairingQrPayload.Encode(server, ["192.168.0.1"], session, false)))
            using (var recovery = JsonDocument.Parse(PairingQrPayload.Encode(server, ["192.168.0.1"], session, true)))
            {
                Check(!normal.RootElement.TryGetProperty("pairingMode", out _) &&
                    recovery.RootElement.GetProperty("pairingMode").GetString() == "recover",
                    "Recovery mode must only be included in recovery QR codes.");
                var fields = new HashSet<string> { "protocolVersion", "serverId", "serverName", "endpoints", "port",
                    "pairingToken", "expiresAt", "certificateFingerprint", "pairingMode" };
                Check(fields.SetEquals(recovery.RootElement.EnumerateObject().Select(p => p.Name)),
                    "Local recovery context must stay off the wire.");
            }
            server.CancelPairingSession();
            Check(!server.HasActivePairingSession, "Clearing a QR must invalidate it.");
            var disk = server.ConfigureStorage(root.CreateSubdirectory("backups").FullName);
            server.Places.Configure(first.ProfileId, new PlacesSettings(Enabled: true, Paused: true));
            var size = benchmark ? 100000 : 48;
            using (var db = new SqliteConnection(new SqliteConnectionStringBuilder
                       { DataSource = Path.Combine(server.DataDirectory, "pocketdrive.db"), Pooling = false }.ToString()))
            {
                db.Open();
                using var cmd = db.CreateCommand();
                cmd.CommandText = """
                    BEGIN;
                    CREATE TEMP TABLE fixtures AS WITH RECURSIVE seq(i) AS
                      (SELECT 1 UNION ALL SELECT i+1 FROM seq WHERE i<$size)
                      SELECT i,printf('deae0000-0000-0000-0000-%012d',i) id FROM seq;
                    CREATE INDEX bench_ids ON fixtures(id);
                    INSERT INTO media_assets(asset_id,profile_id,folder_id,source_key,name,relative_path,album,
                        mime_type,size,sha256,captured_at,modified_at,created_at)
                      SELECT id,$profile,$folder,id,'Synthetic','Test','Benchmark','image/jpeg',1,zeroblob(32),i,i,i FROM fixtures;
                    INSERT INTO media_replicas(replica_id,asset_id,location_id,file_path,write_stamp,state,
                        backed_up_at,verified_at,revision)
                      SELECT id,id,$disk,'Synthetic',0,'verified',0,1,i FROM fixtures;
                    UPDATE media_location SET status='indexed',native_source='exif',
                        native_lat=(CAST(substr(asset_id,-12) AS INTEGER)*739)%16000/100.0-80,
                        native_lon=(CAST(substr(asset_id,-12) AS INTEGER)*3307)%36000/100.0-180;
                    COMMIT;
                    """;
                cmd.Parameters.AddWithValue("$size", size);
                cmd.Parameters.AddWithValue("$profile", first.ProfileId.ToString());
                cmd.Parameters.AddWithValue("$folder", folder.FolderId.ToString());
                cmd.Parameters.AddWithValue("$disk", disk.Id.ToString());
                cmd.ExecuteNonQuery();
            }
            var places = new PlacesView();
            places.Attach(server);
            var window = new Window
            {
                Content = places, Width = 980, Height = 720, Left = -32000, Top = -32000,
                ShowInTaskbar = false, ShowActivated = false
            };
            window.Show();
            async Task Select(UserProfileInfo profile, string expected)
            {
                var timer = Stopwatch.StartNew();
                places.Profiles.SelectedItem = places.Profiles.Items.Cast<UserProfileInfo>().First(p => p.ProfileId == profile.ProfileId);
                while (!places.Status.Text.Contains(expected) && timer.ElapsedMilliseconds < 15000) await Task.Delay(25);
                Check(places.Status.Text.Contains(expected), "Synthetic profile query failed. " + places.Status.Text);
            }
            await Select(first, $"{size:N0} matching");
            places.Basemap.SelectedIndex = 1;
            places.Browse.SelectedIndex = 1;
            await Task.Delay(400);
            Check(places.Sheet.IsVisible, "Photos panel");
            await Select(second, "No photos");
            Check(places.Basemap.SelectedIndex == 0, "Profile inherited another profile's basemap");
            Check(!places.Sheet.IsVisible && places.Cards.Children.Count == 0, "Photos cleared between profiles");
            var warm = Stopwatch.StartNew();
            await Select(first, $"{size:N0} matching");
            Check(places.Basemap.SelectedIndex == 1, "Base map selection was lost on profile switch");
            if (benchmark) Console.WriteLine($"100k warm profile selection to WPF map counts {warm.ElapsedMilliseconds} ms");
            places.Detach();
            window.Close();
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            root.Delete(recursive: true);
        }
    }
}
