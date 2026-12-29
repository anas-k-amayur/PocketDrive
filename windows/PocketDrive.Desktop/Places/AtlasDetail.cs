using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Windows;
using System.Windows.Media;

namespace PocketDrive.Desktop.Places;

// Only decode visible 1/32-world cells. Geometry is frozen off the dispatcher.
internal static class AtlasDetail
{
    internal sealed record Label(int Zoom, Point Position, string Text);
    internal sealed record Cell(StreamGeometry[] Shapes, List<Label> Labels);
    internal sealed record Placement(int X, int Y, Cell Cell);
    private static readonly Dictionary<int, Cell> Cache = new();
    private static readonly Queue<int> Order = new();
    private static readonly Lazy<byte[]> Packed = new(() =>
    {
        using var file = typeof(AtlasDetail).Assembly.GetManifestResourceStream("detail.atlas")!;
        var data = new byte[file.Length];
        file.ReadExactly(data);
        if (!data.AsSpan(0,4).SequenceEqual("PDA1"u8)) throw new InvalidDataException();
        return data;
    });

    private static Cell? Read(int index)
    {
        var data = Packed.Value;
        int Offset(int i) => 4104 + BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(4 + 4*i));
        var start = Offset(index);
        var length = Offset(index+1) - start;
        if (length == 0) return null;
        lock (Cache)
        {
            if (Cache.TryGetValue(index, out var cached)) return cached;
            using var compressed = new MemoryStream(data, start, length, false);
            using var stream = new GZipStream(compressed, CompressionMode.Decompress);
            using var input = new BinaryReader(new BufferedStream(stream));
            int Number() => BinaryPrimitives.ReverseEndianness(input.ReadUInt16());
            Point Coordinate() => new(Number(), Number());
            var shapes = new StreamGeometry[7];
            for (var layer = 0; layer < shapes.Length; layer++)
            {
                var geo = shapes[layer] = new StreamGeometry { FillRule = FillRule.EvenOdd };
                using (var path = geo.Open())
                {
                    for (var i = Number(); i > 0; i--)
                    {
                        var n = Number();
                        path.BeginFigure(Coordinate(), layer < 2, layer < 2);
                        for (var j = 1; j < n; j++) path.LineTo(Coordinate(), true, false);
                    }
                }
                geo.Freeze();
            }
            var labels = new List<Label>();
            for (var i = Number(); i > 0; i--)
                labels.Add(new Label(input.ReadByte(), Coordinate(), Encoding.UTF8.GetString(input.ReadBytes(input.ReadByte()))));
            if (Order.Count == 48) Cache.Remove(Order.Dequeue());
            Order.Enqueue(index);
            return Cache[index] = new Cell(shapes, labels);
        }
    }

    internal static List<Placement> Load(Viewport view, CancellationToken ct)
    {
        List<Placement> result = [];
        if (view.Zoom < 4) return result;
        var width = view.Scale / 32;
        var bottom = Math.Min(31, (int)Math.Floor((view.Height-view.Top)/width));
        var right = (int)Math.Floor((view.Width-view.Left)/width);
        for (var y = Math.Max(0, (int)Math.Floor(-view.Top/width)); y <= bottom; y++)
        for (var x = (int)Math.Floor(-view.Left/width); x <= right; x++)
        {
            ct.ThrowIfCancellationRequested();
            if (Read(y*32+(x & 31)) is { } cell) result.Add(new(x,y,cell));
        }
        return result;
    }
}

public sealed partial class MapSurface
{
    internal IReadOnlyList<AtlasDetail.Placement> Detail { get; set; } = [];

    private void DrawDetail(DrawingContext dc, Rect clip, Brush land)
    {
        double size = viewport.Scale / 32, scale = size / 32768;
        var lake = Night ? Brushes.SteelBlue : Brushes.LightBlue;
        var ink = Night ? Brushes.WhiteSmoke : Brushes.DarkSlateGray;
        Pen[] pens = [
            new(Night ? Brushes.LightSlateGray : Brushes.DarkSeaGreen, 1 / scale),
            new(Night ? Brushes.SlateGray : Brushes.RosyBrown, .85 / scale) { DashStyle=DashStyles.Dash },
            new(Night ? Brushes.SteelBlue : Brushes.SkyBlue, 1.15 / scale),
            new(Night ? Brushes.LightSlateGray : Brushes.Tan, 1.1 / scale),
            new(Night ? Brushes.Goldenrod : Brushes.Peru, 1.75 / scale)
        ];
        List<(Point P,AtlasDetail.Label Label)> names = [];
        foreach (var (x,y,cell) in Detail)
        {
            var left = viewport.Left + x*size;
            var top = viewport.Top + y*size;
            if (!clip.IntersectsWith(new Rect(left,top,size,size))) continue;
            var matrix = new Matrix(scale,0,0,scale,left,top);
            dc.PushTransform(new MatrixTransform(matrix));
            dc.DrawGeometry(land,null,cell.Shapes[0]);
            dc.DrawGeometry(lake,null,cell.Shapes[1]);
            for (int layer=2; layer<7; layer++)
            {
                if (viewport.Zoom < (layer switch { 4=>6, 5=>7, 6=>5, _=>4 })) continue;
                dc.DrawGeometry(null,pens[layer-2],cell.Shapes[layer]);
            }
            dc.Pop();
            foreach (var label in cell.Labels)
            {
                if (label.Zoom > viewport.Zoom) break;
                var p = matrix.Transform(label.Position);
                if (clip.Contains(p)) names.Add((p,label));
            }
        }
        List<Rect> occupied = [];
        foreach (var (p,label) in names.OrderBy(n=>n.Label.Zoom))
        {
            var text=Text(label.Text,ink,label.Zoom <= 5 ? 13 : 11);
            var rect=new Rect(p.X-3,p.Y-text.Height/2-2,text.Width+12,text.Height+4);
            if (occupied.Any(rect.IntersectsWith)) continue;
            occupied.Add(rect);
            dc.DrawRoundedRectangle(land,null,rect,4,4);
            dc.DrawEllipse(ink,null,p,2,2);
            dc.DrawText(text,new Point(p.X+5,p.Y-text.Height/2));
        }
    }
}
