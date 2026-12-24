using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using PocketDrive.Server;

namespace PocketDrive.Desktop;

public partial class MediaViewerWindow : Window
{
    private readonly PhaseZeroServer server;
    private readonly List<GalleryItemView> items;
    private int index;
    private bool isPlaying;
    private CancellationTokenSource? loadCts;
    private string? activeLivePath;
    public bool MediaStateChanged { get; private set; }

    public MediaViewerWindow(PhaseZeroServer server, IReadOnlyList<GalleryItemView> items, int startIndex)
    {
        InitializeComponent();
        this.server = server;
        this.items = items.ToList();
        index = Math.Clamp(startIndex, 0, Math.Max(0, this.items.Count - 1));
        Closing += (_, _) =>
        {
            loadCts?.Cancel();
            loadCts?.Dispose();
            StopVideo();
        };
        Loaded += async (_, _) => await ShowCurrentAsync();
    }

    private async Task ShowCurrentAsync()
    {
        loadCts?.Cancel();
        loadCts?.Dispose();
        loadCts = new CancellationTokenSource();
        var ct = loadCts.Token;

        StopVideo();
        PreviewImage.Source = null;
        PreviewImage.Visibility = Visibility.Collapsed;
        PreviewVideo.Visibility = Visibility.Collapsed;
        PlayPauseButton.Visibility = Visibility.Collapsed;
        EmptyPreviewText.Visibility = Visibility.Collapsed;
        ActionStatusText.Text = "";
        activeLivePath = null;

        if (items.Count == 0)
            return;

        var item = items[index];
        var refreshed = await Task.Run(() => server.GetAssetDetail(item.AssetId));
        if (ct.IsCancellationRequested)
            return;
        if (refreshed is not null)
            items[index] = item = refreshed;

        Title = $"{item.Name} — PocketDrive";
        FileNameText.Text = item.Name;
        CounterText.Text = $"{index + 1} of {items.Count}";
        PrevButton.IsEnabled = index > 0;
        NextButton.IsEnabled = index < items.Count - 1;

        var badge = FormatHelpers.StatusBadge(item);
        BadgeText.Text = badge.Label;
        BadgeText.Foreground = badge.Foreground;
        BadgeBorder.Background = badge.Background;

        var lines = new List<string>
        {
            $"Profile: {item.ProfileName}",
            $"Device folder: {item.FolderName}",
            item.OriginDeviceName is not null ? $"Origin device: {item.OriginDeviceName}" : null!,
            $"Album: {item.Album}",
            $"Type: {item.MimeType}",
            $"Size: {FormatHelpers.FormatSize(item.Size)}",
            $"Captured: {FormatHelpers.FormatTimestamp(item.CapturedAt)}",
            $"Modified: {FormatHelpers.FormatTimestamp(item.ModifiedAt)}",
            $"SHA-256: {item.Sha256[..16]}…"
        };
        MetadataText.Text = string.Join("\n", lines.Where(l => !string.IsNullOrEmpty(l)));

        RenderReplicas(item.Replicas);

        var primaryAvailable = item.Replicas.FirstOrDefault(r => r.State == "verified" && r.LocationHealth == LocationHealth.Available);
        if (primaryAvailable is not null)
        {
            activeLivePath = await Task.Run(() => server.GetLiveFilePath(primaryAvailable.ReplicaId));
            if (ct.IsCancellationRequested)
                return;
        }

        RevealButton.IsEnabled = activeLivePath is not null;
        OpenExternalButton.IsEnabled = activeLivePath is not null;
        VerifyButton.IsEnabled = primaryAvailable is not null;

        if (activeLivePath is not null && File.Exists(activeLivePath))
        {
            StatusBanner.Visibility = Visibility.Collapsed;
            if (item.IsVideo)
            {
                PreviewVideo.Source = new Uri(activeLivePath);
                PreviewVideo.Visibility = Visibility.Visible;
                PlayPauseButton.Visibility = Visibility.Visible;
                PlayPauseButton.Content = "Play";
                isPlaying = false;
            }
            else
            {
                var path = activeLivePath;
                var full = await Task.Run(() => FormatHelpers.LoadBitmapFromFile(path, decodePixelWidth: 1600));
                if (ct.IsCancellationRequested)
                    return;
                if (full is not null)
                {
                    PreviewImage.Source = full;
                    PreviewImage.Visibility = Visibility.Visible;
                }
                else
                {
                    EmptyPreviewText.Text = "Preview codec unavailable. Use Open file to view externally.";
                    EmptyPreviewText.Visibility = Visibility.Visible;
                }
            }
        }
        else
        {
            if (item.ComputedStatus == "offline")
            {
                var rep = item.Replicas.FirstOrDefault(r => r.State == "verified");
                var where = rep is not null
                    ? (!string.IsNullOrWhiteSpace(rep.LastMountPath) ? $"{rep.LastMountPath.TrimEnd('\\')} ({rep.LocationName})" : rep.LocationName)
                    : "external storage";
                StatusBanner.Background = new SolidColorBrush(Color.FromRgb(161, 79, 16));
                StatusBannerText.Text = $"Previously backed up to {where} — drive is currently unavailable. Showing cached preview.";
            }
            else
            {
                StatusBanner.Background = new SolidColorBrush(Color.FromRgb(163, 34, 39));
                StatusBannerText.Text = "Backup file is missing or failed integrity verification on the mounted storage location.";
            }
            StatusBanner.Visibility = Visibility.Visible;

            var thumb = await server.GetAssetThumbnailAsync(item.AssetId, ct);
            if (ct.IsCancellationRequested)
                return;
            if (thumb is not null && FormatHelpers.DecodeBitmap(thumb.Bytes) is { } cachedBitmap)
            {
                PreviewImage.Source = cachedBitmap;
                PreviewImage.Visibility = Visibility.Visible;
            }
            else
            {
                EmptyPreviewText.Text = item.ComputedStatus == "offline"
                    ? "Drive disconnected and no cached thumbnail is stored yet."
                    : "Original file unavailable and no cached thumbnail is stored.";
                EmptyPreviewText.Visibility = Visibility.Visible;
            }
        }
    }

    private void RenderReplicas(IReadOnlyList<ReplicaInfo> replicas)
    {
        var cards = new List<Border>();
        foreach (var rep in replicas)
        {
            var mount = !string.IsNullOrWhiteSpace(rep.LastMountPath)
                ? (!string.IsNullOrWhiteSpace(rep.VolumeLabel) ? $"{rep.LastMountPath.TrimEnd('\\')} ({rep.VolumeLabel})" : rep.LastMountPath.TrimEnd('\\'))
                : rep.VolumeLabel ?? "Unmounted";
            var stack = new StackPanel();
            stack.Children.Add(new TextBlock { Text = rep.LocationName, FontWeight = FontWeights.SemiBold, FontSize = 13 });
            stack.Children.Add(new TextBlock
            {
                Text = $"{mount} · {rep.LocationHealth.ToDisplayLabel()} · Replica: {rep.State}",
                Foreground = FormatHelpers.HealthBrush(rep.LocationHealth),
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap
            });
            stack.Children.Add(new TextBlock
            {
                Text = $"Backed up: {FormatHelpers.FormatTimestamp(rep.BackedUpAt)}\nVerified: {FormatHelpers.FormatTimestamp(rep.VerifiedAt)}\nPath: {rep.FilePath}",
                Foreground = (Brush)Application.Current.FindResource("MutedInk"),
                FontSize = 11,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 3, 0, 0)
            });
            cards.Add(new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(244, 247, 250)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(217, 225, 235)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(10, 8, 10, 8),
                Margin = new Thickness(0, 0, 0, 8),
                Child = stack
            });
        }
        ReplicasList.ItemsSource = cards;
    }

    private async void Verify_Click(object sender, RoutedEventArgs e)
    {
        var item = items[index];
        var rep = item.Replicas.FirstOrDefault(r => r.LocationHealth == LocationHealth.Available);
        if (rep is null)
            return;
        VerifyButton.IsEnabled = false;
        ActionStatusText.Text = "Verifying SHA-256 on disk…";
        var (ok, message, _) = await server.VerifyReplicaNowAsync(rep.ReplicaId);
        ActionStatusText.Text = message;
        MediaStateChanged = true;
        if (!ok)
            await ShowCurrentAsync();
        else
            VerifyButton.IsEnabled = true;
    }

    private void Reveal_Click(object sender, RoutedEventArgs e)
    {
        if (activeLivePath is null || !File.Exists(activeLivePath))
            return;
        try { Process.Start("explorer.exe", $"/select,\"{activeLivePath}\""); }
        catch (Exception ex) { ActionStatusText.Text = ex.Message; }
    }

    private void OpenExternal_Click(object sender, RoutedEventArgs e)
    {
        if (activeLivePath is null || !File.Exists(activeLivePath))
            return;
        try { Process.Start(new ProcessStartInfo(activeLivePath) { UseShellExecute = true }); }
        catch (Exception ex) { ActionStatusText.Text = ex.Message; }
    }

    private void CopyHash_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(items[index].Sha256);
            ActionStatusText.Text = "SHA-256 copied to clipboard.";
        }
        catch { }
    }

    private void PlayPause_Click(object sender, RoutedEventArgs e)
    {
        if (isPlaying)
        {
            PreviewVideo.Pause();
            PlayPauseButton.Content = "Play";
            isPlaying = false;
        }
        else
        {
            PreviewVideo.Play();
            PlayPauseButton.Content = "Pause";
            isPlaying = true;
        }
    }

    private void StopVideo()
    {
        isPlaying = false;
        try
        {
            PreviewVideo.Stop();
            PreviewVideo.Source = null;
        }
        catch { }
    }

    private async void Prev_Click(object sender, RoutedEventArgs e)
    {
        if (index > 0)
        {
            index--;
            await ShowCurrentAsync();
        }
    }

    private async void Next_Click(object sender, RoutedEventArgs e)
    {
        if (index < items.Count - 1)
        {
            index++;
            await ShowCurrentAsync();
        }
    }
}
