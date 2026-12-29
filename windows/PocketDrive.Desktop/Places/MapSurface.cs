using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using PocketDrive.Server;

namespace PocketDrive.Desktop.Places;

/// <summary>Immediate-mode WPF map. One surface for all countries, tiles and photo markers.</summary>
public sealed partial class MapSurface : FrameworkElement
{
    private sealed record Region(string Name, StreamGeometry Geometry, Point Label);
    private static readonly Lazy<Region[]> Regions = new(BuildRegions);
    private const int ReferenceScale = 4096;
    private Region[] countries = [];
    private Point? dragStart;
    private Point pointer;
    private Rect? selection;
    private Viewport viewport = new(17, 0, 1, 1, 1);
    internal Viewport View => viewport;
    internal bool Night { get; set; }
    internal event Action? Changed;
    internal event Action<GeoBounds>? Selected;
    internal event Action<PlaceCluster>? PinClicked;
    internal event Action<double, double>? PointChosen;

    public MapSurface()
    {
        ClipToBounds = true;
        Cursor = Cursors.Hand;
        Focusable = true;
        SizeChanged += (_, _) => SetView(viewport with { Width = ActualWidth, Height = ActualHeight });
        Loaded += async (_, _) =>
        {
            countries = await Task.Run(() => Regions.Value);
            InvalidateVisual();
        };
    }

    private static Region[] BuildRegions() => World.Countries.Select(country =>
    {
        var shape = new StreamGeometry { FillRule = FillRule.EvenOdd };
        Point label = default;
        var largest = 0;
        using (var context = shape.Open())
        {
            foreach (var ring in country.Rings)
            {
                var points = ring.Select(p => new Point((p.Longitude + 180) / 360 * ReferenceScale,
                    Viewport.Y(p.Latitude) * ReferenceScale)).ToArray();
                if (points.Length < 3) continue;
                context.BeginFigure(points[0], true, true);
                context.PolyLineTo(points[1..], true, false);
                if (points.Length > largest)
                {
                    largest = points.Length;
                    label = new Point(points.Average(p => p.X), points.Average(p => p.Y));
                }
            }
        }
        shape.Freeze();
        return new Region(country.Name, shape, label);
    }).OrderByDescending(c => c.Geometry.Bounds.Width * c.Geometry.Bounds.Height).ToArray();

    internal void SetView(Viewport view)
    {
        viewport = view;
        Changed?.Invoke();
        InvalidateVisual();
    }

    internal void Zoom(int steps) => SetView(viewport.Magnify(steps, viewport.Center));
    internal void Fit(GeoBounds bounds) => SetView(viewport.Fit(bounds));
    internal void Reset() => Fit(new GeoBounds(-56, -180, 75, 180));

    private FormattedText Text(string value, Brush brush, double size = 11) => new(value,
        CultureInfo.CurrentCulture, FlowDirection.LeftToRight, new Typeface("Segoe UI Semibold"), size,
        brush, VisualTreeHelper.GetDpi(this).PixelsPerDip);

    protected override void OnRender(DrawingContext dc)
    {
        var clip = new Rect(RenderSize);
        dc.DrawRectangle(Night ? Brushes.MidnightBlue : new SolidColorBrush(Color.FromRgb(184, 219, 234)), null, clip);
        var factor = viewport.Scale / ReferenceScale;
        var land = new SolidColorBrush(Night ? Color.FromRgb(42, 79, 88) : Color.FromRgb(241, 241, 220));
        var outline = new Pen(Night ? Brushes.SlateGray : Brushes.DarkSeaGreen, .8 / factor);
        var labels = new List<Rect>();
        var first = viewport.Scale >= ActualWidth ? (int)Math.Floor(-viewport.Left / viewport.Scale) : 0;
        var last = viewport.Scale >= ActualWidth ? (int)Math.Floor((ActualWidth - viewport.Left) / viewport.Scale) : 0;
        var detailed = viewport.Zoom >= 4 && Detail.Count != 0;
        for (var i = first; !detailed && i <= last; i++)
        {
            var x = viewport.Left + i * viewport.Scale;
            var transform = new Matrix(factor, 0, 0, factor, x, viewport.Top);
            dc.PushTransform(new MatrixTransform(transform));
            foreach (var country in countries)
            {
                var bounds = Rect.Transform(country.Geometry.Bounds, transform);
                if (clip.IntersectsWith(bounds) && bounds.Width + bounds.Height > 1)
                    dc.DrawGeometry(land, outline, country.Geometry);
            }
            dc.Pop();
            foreach (var country in countries)
            {
                var point = transform.Transform(country.Label);
                if (!clip.Contains(point) || country.Geometry.Bounds.Width * factor < 28) continue;
                var text = Text(country.Name, Night ? Brushes.White : Brushes.DarkSlateGray);
                point.Offset(-text.Width / 2, -text.Height / 2);
                var box = new Rect(point, new Size(text.Width, text.Height));
                box.Inflate(6, 3);
                if (labels.Any(box.IntersectsWith)) continue;
                dc.DrawText(text, point);
                labels.Add(box);
            }
        }
        if (detailed) DrawDetail(dc, clip, land);
        DrawTiles(dc);
        DrawPhotos(dc);
        if (selection is Rect rect)
            dc.DrawRectangle(new SolidColorBrush(Color.FromArgb(40, 34, 101, 208)), new Pen(Brushes.DodgerBlue, 2), rect);
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        SetView(viewport.Magnify(Math.Sign(e.Delta), e.GetPosition(this)));
        e.Handled = true;
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        Focus();
        var p = e.GetPosition(this);
        if (e.ClickCount == 2)
        {
            SetView(viewport.Magnify(1, p));
            return;
        }
        pointer = p;
        dragStart = p;
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
            selection = new Rect(p, p);
        CaptureMouse();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (dragStart is not Point start || !IsMouseCaptured) return;
        var p = e.GetPosition(this);
        if (selection != null)
        {
            selection = new Rect(start, p);
            InvalidateVisual();
        }
        else if ((p - start).Length > 3 || pointer != start)
        {
            SetView(viewport.Move(p - pointer));
            pointer = p;
        }
    }

    protected override void OnMouseRightButtonUp(MouseButtonEventArgs e)
    {
        var (lat, lon) = viewport.Position(e.GetPosition(this));
        PointChosen?.Invoke(lat, lon);
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        var p = e.GetPosition(this);
        var start = dragStart;
        var box = selection;
        ReleaseMouseCapture();
        if (box is { Width: > 2, Height: > 2 } region)
            Selected?.Invoke(viewport.Region(region));
        else if (start is Point from && (p - from).Length <= 3)
        {
            var pin = pins.MinBy(pin => (viewport.Pixel(pin.Latitude, pin.Longitude) - p).LengthSquared);
            if (pin != null && (viewport.Pixel(pin.Latitude, pin.Longitude) - p).Length <= 34)
                PinClicked?.Invoke(pin);
        }
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        selection = null;
        dragStart = null;
        InvalidateVisual();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Home: Reset(); break;
            case Key.OemPlus or Key.Add: Zoom(1); break;
            case Key.OemMinus or Key.Subtract: Zoom(-1); break;
            case Key.Left: SetView(viewport.Move(new Vector(80, 0))); break;
            case Key.Right: SetView(viewport.Move(new Vector(-80, 0))); break;
            case Key.Up: SetView(viewport.Move(new Vector(0, 80))); break;
            case Key.Down: SetView(viewport.Move(new Vector(0, -80))); break;
            case Key.Enter: Selected?.Invoke(viewport.Bounds); break;
            default: return;
        }
        e.Handled = true;
    }
}
