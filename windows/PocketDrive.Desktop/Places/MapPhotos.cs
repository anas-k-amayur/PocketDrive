using System.Windows;
using System.Windows.Media;
using PocketDrive.Server;

namespace PocketDrive.Desktop.Places;

public sealed partial class MapSurface
{
    private IReadOnlyList<PlaceCluster> pins = [];
    private readonly Dictionary<Guid, ImageSource> previews = [];
    internal bool Heat { get; set; }
    internal IReadOnlyList<Point> Sequence { get; set; } = [];

    internal void ShowPins(IReadOnlyList<PlaceCluster> items)
    {
        pins = items;
        previews.Clear();
        Sequence = [];
        InvalidateVisual();
    }

    internal void Preview(Guid id, ImageSource source)
    {
        previews[id] = source;
        InvalidateVisual();
    }

    private void DrawPhotos(DrawingContext dc)
    {
        var max = pins.Count == 0 ? 0 : pins.Max(p => p.Count);
        Point? previous = null;
        foreach (var location in Sequence)
        {
            var here = viewport.Pixel(location.Y, location.X);
            if (previous is Point last && Math.Abs(here.X - last.X) <= viewport.Scale / 2)
                dc.DrawLine(new Pen(Brushes.Indigo, 2) { DashStyle = DashStyles.Dash }, last, here);
            previous = here;
        }
        foreach (var pin in pins)
        {
            var center = viewport.Pixel(pin.Latitude, pin.Longitude);
            if (Heat)
            {
                var intensity = Math.Log(1 + pin.Count) / Math.Log(1 + max);
                var color = intensity > .7 ? Colors.DarkOrange : intensity > .35 ? Colors.MediumVioletRed : Colors.DarkBlue;
                var radius = 17 + intensity * 17;
                dc.DrawEllipse(new RadialGradientBrush(color, Color.FromArgb(0, color.R, color.G, color.B)), null,
                    center, radius, radius);
                continue;
            }
            var (badge, colorBrush) = pin switch
            {
                { Missing: > 0 } when pin.Missing == pin.Count => ("!", Brushes.Firebrick),
                { Offline: > 0 } when pin.Offline == pin.Count => ("–", Brushes.DimGray),
                { Multiple: > 0 } when pin.Multiple == pin.Count => ("×", Brushes.DarkGreen),
                _ when pin.Available == pin.Count && pin.Multiple == 0 => ("✓", Brushes.DarkSlateBlue),
                _ => ("±", Brushes.DarkCyan)
            };
            var rect = new Rect(center.X - 21, center.Y - 24, 42, 42);
            dc.DrawRoundedRectangle(Brushes.WhiteSmoke, new Pen(colorBrush, 3), rect, 8, 8);
            if (previews.TryGetValue(pin.AssetId, out var image))
            {
                var scale = Math.Max(rect.Width / image.Width, rect.Height / image.Height);
                dc.PushClip(new RectangleGeometry(rect, 7, 7));
                dc.DrawImage(image, new Rect(center.X - image.Width * scale / 2, center.Y - image.Height * scale / 2 - 3,
                    image.Width * scale, image.Height * scale));
                dc.Pop();
            }
            else dc.DrawEllipse(colorBrush, null, center + new Vector(0, -6), 5, 5);
            var caption = Text($"{badge} {pin.Count:N0}", Brushes.White, 12);
            var tab = new Rect(center.X - caption.Width / 2 - 5, center.Y + 8, caption.Width + 10, caption.Height + 2);
            dc.DrawRoundedRectangle(colorBrush, null, tab, 5, 5);
            dc.DrawText(caption, new Point(tab.Left + 5, tab.Top + 1));
        }
    }
}
