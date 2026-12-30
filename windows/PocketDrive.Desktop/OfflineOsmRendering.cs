using PocketDrive.Server;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace PocketDrive.Desktop;

internal static partial class OfflineOsmBuilder
{
    internal static async Task<MapPackage> BuildAsync(Plan plan, OfflineMaps maps, string name, string version,
        CancellationToken token, IProgress<double>? progress = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(version);
        var staging=Directory.CreateTempSubdirectory("PocketDrive.osm-");
        try
        {
            var drive = new DriveInfo(Path.GetPathRoot(staging.FullName)!);
            if (drive.AvailableFreeSpace < (32L<<20) + (plan.Tiles.Count * 524288L))
                throw new IOException("Not enough storage for this offline map.");
            // WPF bitmap encoding runs on an independent STA, never on the window dispatcher.
            var completion=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var worker=new Thread(() =>
            {
                try
                {
                    int count=0;
                    foreach (var (key,features) in plan.Tiles)
                    {
                        token.ThrowIfCancellationRequested();
                        var folder = staging.CreateSubdirectory(Path.Combine(key.Z.ToString(),key.X.ToString()));
                        Render(Path.Combine(folder.FullName,key.Y+".png"),key,features,token);
                        if (++count % 10 == 0) progress?.Report(.9*count/plan.Tiles.Count);
                    }
                    completion.SetResult();
                }
                catch (Exception ex) { completion.SetException(ex); }
            }) { IsBackground=true, Priority=ThreadPriority.BelowNormal };
            worker.SetApartmentState(ApartmentState.STA);
            worker.Start();
            await completion.Task.ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            var source=maps.InspectRegion(staging.FullName,token);
            progress?.Report(.95);
            return await maps.BuildRegion(staging.FullName,source,name,version,Credit,token,
                boundsZoom: plan.MaxZoom).ConfigureAwait(false);
        }
        finally { staging.Delete(recursive:true); }
    }

    private static void Render(string path, Key tile, List<Feature> features, CancellationToken token)
    {
        var drawing = new DrawingVisual();
        double scale = 1<<tile.Z;
        Point Pixel(Point point) => new((point.X*scale-tile.X)*256,(point.Y*scale-tile.Y)*256);
        var area = new Rect(0,0,256,256);
        using (var dc = drawing.RenderOpen())
        {
            dc.DrawRectangle(Brushes.FloralWhite,null,area);
            var road = new Pen(Brushes.BurlyWood, tile.Z>=16 ? 4 : 1.6);
            var main = new Pen(Brushes.DarkOrange, tile.Z>=16 ? 6 : 2.8);
            var water = new Pen(Brushes.DeepSkyBlue,2.2);
            var outline = new Pen(Brushes.Tan,.75);
            var center = new Pen(Brushes.White, tile.Z>=16 ? 2.6 : .7);
            var labels = new List<(Kind Priority, Point Anchor, string Text)>();
            foreach (var item in features)
            {
                token.ThrowIfCancellationRequested();
                var closed = item.Type is Kind.Lake or Kind.Park or Kind.Building;
                if (item.Type!=Kind.Place)
                {
                    var geo=new StreamGeometry();
                    using (var context = geo.Open())
                    {
                        context.BeginFigure(Pixel(item.Nodes[0]),closed,closed);
                        for (int i=1;i<item.Nodes.Length;i++) context.LineTo(Pixel(item.Nodes[i]),true,true);
                    }
                    switch(item.Type)
                    {
                        case Kind.Lake: dc.DrawGeometry(Brushes.LightBlue,null,geo); break;
                        case Kind.Park: dc.DrawGeometry(Brushes.LightGreen,null,geo); break;
                        case Kind.Stream: dc.DrawGeometry(null,water,geo); break;
                        case Kind.Building: dc.DrawGeometry(Brushes.Bisque,outline,geo); break;
                        case Kind.Main: dc.DrawGeometry(null,main,geo); break;
                        default:
                            dc.DrawGeometry(null,road,geo);
                            dc.DrawGeometry(null,center,geo);
                            break;
                    }
                }
                if (item.Name is not {} text || (item.Type!=Kind.Place && tile.Z<14) ||
                    (item.Type==Kind.Building && tile.Z<17)) continue;
                var anchor=Pixel(item.Nodes[item.Nodes.Length/2]);
                if (item.Nodes.Length==2)
                {
                    var start=Pixel(item.Nodes[0]);
                    anchor=new Point((start.X+anchor.X)/2,(start.Y+anchor.Y)/2);
                }
                if (area.Contains(anchor)) labels.Add((item.Type,anchor,text));
            }
            var occupied=new List<Rect>();
            var typeface = new Typeface("Segoe UI Semibold");
            foreach (var (priority,anchor,name) in labels.OrderByDescending(l=>l.Priority))
            {
                token.ThrowIfCancellationRequested();
                if (occupied.Count>=20) break;
                var text=new FormattedText(name,CultureInfo.InvariantCulture,FlowDirection.LeftToRight,
                    typeface,priority==Kind.Place?13:11,Brushes.DarkSlateGray,1);
                if (text.Width>244) continue;
                var box=new Rect(Math.Clamp(anchor.X-text.Width/2-2,1,251-text.Width),
                    Math.Clamp(anchor.Y-text.Height/2-1,1,253-text.Height),text.Width+4,text.Height+2);
                if (occupied.Any(box.IntersectsWith)) continue;
                occupied.Add(box);
                dc.DrawRoundedRectangle(Brushes.WhiteSmoke,null,box,3,3);
                dc.DrawText(text,new Point(box.Left+2,box.Top+1));
            }
        }
        var image=new RenderTargetBitmap(256,256,96,96,PixelFormats.Pbgra32);
        image.Render(drawing);
        var png=new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(image));
        using var output=File.Create(path);
        png.Save(output);
    }
}
