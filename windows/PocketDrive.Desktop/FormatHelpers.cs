using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PocketDrive.Server;

namespace PocketDrive.Desktop;

internal static class FormatHelpers
{
    public static string FormatSize(long bytes)
    {
        const long MiB = 1024L * 1024;
        const long GiB = 1024 * MiB;
        if (bytes >= GiB)
            return $"{(double)bytes / GiB:N1} GiB";
        if (bytes >= MiB)
            return $"{(double)bytes / MiB:N1} MiB";
        if (bytes >= 1024)
            return $"{bytes / 1024d:N1} KiB";
        return $"{bytes:N0} B";
    }

    public static string FormatTimestamp(long? unixMs) =>
        unixMs is > 0
            ? DateTimeOffset.FromUnixTimeMilliseconds(unixMs.Value).LocalDateTime.ToString("g")
            : "Never";

    public static Brush HealthBrush(LocationHealth health) => health switch
    {
        LocationHealth.Available => new SolidColorBrush(Color.FromRgb(26, 105, 59)),
        LocationHealth.Disconnected or LocationHealth.Unconfigured => new SolidColorBrush(Color.FromRgb(161, 79, 16)),
        _ => new SolidColorBrush(Color.FromRgb(163, 34, 39))
    };

    public static Brush HealthBackground(LocationHealth health) => health switch
    {
        LocationHealth.Available => new SolidColorBrush(Color.FromRgb(220, 242, 228)),
        LocationHealth.Disconnected or LocationHealth.Unconfigured => new SolidColorBrush(Color.FromRgb(253, 239, 217)),
        _ => new SolidColorBrush(Color.FromRgb(252, 226, 227))
    };

    public static (string Label, Brush Foreground, Brush Background) StatusBadge(GalleryItemView item)
    {
        switch (item.ComputedStatus)
        {
            case "available":
            {
                var rep = item.Replicas.FirstOrDefault(r => r.State == "verified" && r.LocationHealth == LocationHealth.Available);
                var mount = rep?.LastMountPath?.TrimEnd('\\');
                var label = string.IsNullOrWhiteSpace(mount) ? "Available" : $"Available · {mount}";
                return (label, new SolidColorBrush(Color.FromRgb(26, 105, 59)), new SolidColorBrush(Color.FromRgb(220, 242, 228)));
            }
            case "offline":
            {
                var rep = item.Replicas.FirstOrDefault(r => r.State == "verified");
                var mount = rep?.LastMountPath?.TrimEnd('\\');
                var label = !string.IsNullOrWhiteSpace(mount) ? $"Offline · {mount}"
                    : rep is not null ? $"Offline · {rep.LocationName}" : "Offline";
                return (label, new SolidColorBrush(Color.FromRgb(161, 79, 16)), new SolidColorBrush(Color.FromRgb(253, 239, 217)));
            }
            default:
                return ("Missing", new SolidColorBrush(Color.FromRgb(163, 34, 39)), new SolidColorBrush(Color.FromRgb(252, 226, 227)));
        }
    }

    public static BitmapImage? DecodeBitmap(byte[] bytes)
    {
        try
        {
            using var stream = new MemoryStream(bytes, writable: false);
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.StreamSource = stream;
            bitmap.EndInit();
            bitmap.Freeze();
            return bitmap;
        }
        catch
        {
            return null;
        }
    }

    public static BitmapImage? LoadBitmapFromFile(string path, int decodePixelWidth = 0)
    {
        try
        {
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.UriSource = new Uri(path);
            if (decodePixelWidth > 0)
                bitmap.DecodePixelWidth = decodePixelWidth;
            bitmap.EndInit();
            bitmap.Freeze();
            return bitmap;
        }
        catch
        {
            return null;
        }
    }
}

internal static class PromptDialog
{
    public static string? AskText(Window owner, string title, string message, string initialValue = "")
    {
        var dialog = new Window
        {
            Title = title,
            Owner = owner,
            Width = 420,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize,
            Background = new SolidColorBrush(Color.FromRgb(244, 247, 250))
        };
        var input = new TextBox { Text = initialValue, Margin = new Thickness(0, 8, 0, 14) };
        string? result = null;

        var ok = new Button { Content = "Save", IsDefault = true, Style = (Style)Application.Current.FindResource("PrimaryButton") };
        ok.Click += (_, _) => { result = input.Text.Trim(); dialog.DialogResult = true; };
        var cancel = new Button { Content = "Cancel", IsCancel = true };

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);

        var root = new StackPanel { Margin = new Thickness(20) };
        root.Children.Add(new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap });
        root.Children.Add(input);
        root.Children.Add(buttons);
        dialog.Content = root;
        dialog.Loaded += (_, _) => { input.Focus(); input.SelectAll(); };
        return dialog.ShowDialog() == true && !string.IsNullOrWhiteSpace(result) ? result : null;
    }

    public static T? AskChoice<T>(Window owner, string title, string message, IReadOnlyList<(string Label, T Value)> choices, int defaultIndex = 0)
    {
        if (choices.Count == 0)
            return default;
        var dialog = new Window
        {
            Title = title,
            Owner = owner,
            Width = 440,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize,
            Background = new SolidColorBrush(Color.FromRgb(244, 247, 250))
        };
        var combo = new ComboBox { Margin = new Thickness(0, 8, 0, 14) };
        foreach (var (label, _) in choices)
            combo.Items.Add(label);
        combo.SelectedIndex = Math.Clamp(defaultIndex, 0, choices.Count - 1);

        var ok = new Button { Content = "Apply", IsDefault = true, Style = (Style)Application.Current.FindResource("PrimaryButton") };
        ok.Click += (_, _) => dialog.DialogResult = true;
        var cancel = new Button { Content = "Cancel", IsCancel = true };

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);

        var root = new StackPanel { Margin = new Thickness(20) };
        root.Children.Add(new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap });
        root.Children.Add(combo);
        root.Children.Add(buttons);
        dialog.Content = root;
        return dialog.ShowDialog() == true && combo.SelectedIndex >= 0 ? choices[combo.SelectedIndex].Value : default;
    }
}
