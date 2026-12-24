using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;
using PocketDrive.Server;

namespace PocketDrive.Desktop.Views;

public partial class StorageLocationsView : UserControl
{
    private PhaseZeroServer? server;
    public event Action? Changed;

    public StorageLocationsView()
    {
        InitializeComponent();
    }

    public void Attach(PhaseZeroServer server)
    {
        this.server = server;
        server.CopyProgressChanged += OnCopyProgressChanged;
        Refresh(refreshHealth: false);
    }

    public void Detach()
    {
        if (server is not null)
            server.CopyProgressChanged -= OnCopyProgressChanged;
    }

    private void OnCopyProgressChanged() =>
        Dispatcher.InvokeAsync(() =>
        {
            if (server is not null)
                RefreshCopySection();
        });

    public async void Refresh(bool refreshHealth = false)
    {
        if (server is null)
            return;
        RefreshButton.IsEnabled = false;
        try
        {
            var locations = await Task.Run(() => refreshHealth ? server.RefreshStorageHealth() : server.ListLocations(false));
            EmptyText.Visibility = locations.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            LocationsPanel.ItemsSource = locations.Select(BuildLocationCard).ToArray();
            RefreshCopySection();
        }
        finally
        {
            RefreshButton.IsEnabled = true;
        }
    }

    private void RefreshCopySection()
    {
        if (server is null)
            return;
        var summary = server.GetCopySummary();
        var hasWork = summary.Queued + summary.Copying + summary.Verifying + summary.WaitingForSource +
                      summary.Paused + summary.Failed + summary.Complete + summary.SkippedDuplicate > 0;
        if (!hasWork)
        {
            CopySummaryText.Text = "No copy jobs yet. Use 'Copy backups to another location…' to duplicate verified backups safely (originals stay untouched).";
            CopyJobsPanel.ItemsSource = null;
            PauseCopyButton.IsEnabled = false;
            ResumeCopyButton.IsEnabled = false;
            CancelCopyButton.IsEnabled = false;
            return;
        }

        CopySummaryText.Text =
            $"{summary.Complete:N0} copied · {summary.SkippedDuplicate:N0} skipped (already present/dedup) · " +
            $"{summary.Copying + summary.Verifying:N0} active · {summary.Queued:N0} queued · " +
            $"{summary.WaitingForSource:N0} waiting for source · {summary.Paused:N0} paused · {summary.Failed:N0} failed " +
            $"({FormatHelpers.FormatSize(summary.BytesCopied)} / {FormatHelpers.FormatSize(summary.TotalBytes)})";
        PauseCopyButton.IsEnabled = summary.Queued + summary.Copying + summary.Verifying > 0;
        ResumeCopyButton.IsEnabled = summary.Paused + summary.WaitingForSource + summary.Failed > 0;
        CancelCopyButton.IsEnabled = summary.Queued + summary.Copying + summary.Verifying + summary.WaitingForSource + summary.Paused + summary.Failed > 0;

        var jobs = server.ListCopyJobs(limit: 20);
        CopyJobsPanel.ItemsSource = jobs.Select(j =>
        {
            var label = j.SkippedDuplicate ? "Skipped (duplicate)" : j.State;
            var err = string.IsNullOrWhiteSpace(j.Error) ? "" : $" · {j.Error}";
            return new TextBlock
            {
                Text = $"{j.AssetName} ({j.FolderName}) · {j.SourceLocationName} → {j.TargetLocationName} · {label} ({FormatHelpers.FormatSize(j.BytesCopied)}/{FormatHelpers.FormatSize(j.Size)}){err}",
                Style = (Style)Application.Current.FindResource("SubtleText"),
                FontSize = 11,
                Margin = new Thickness(0, 1, 0, 1)
            };
        }).ToArray();
    }

    private Border BuildLocationCard(StorageLocationInfo loc)
    {
        var stack = new StackPanel();
        var header = new DockPanel();
        var badges = new StackPanel { Orientation = Orientation.Horizontal };

        if (loc.IsSelected)
            badges.Children.Add(Pill("Active destination", Color.FromRgb(24, 79, 117), Color.FromRgb(220, 233, 244)));
        if (loc.IsLegacyInternal)
            badges.Children.Add(Pill("Legacy internal folder", Color.FromRgb(161, 79, 16), Color.FromRgb(253, 239, 217)));
        badges.Children.Add(new Border
        {
            Background = FormatHelpers.HealthBackground(loc.Health),
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(8, 2, 8, 2),
            Margin = new Thickness(6, 0, 0, 0),
            Child = new TextBlock
            {
                Text = loc.Health.ToDisplayLabel(),
                Foreground = FormatHelpers.HealthBrush(loc.Health),
                FontSize = 11,
                FontWeight = FontWeights.SemiBold
            }
        });
        DockPanel.SetDock(badges, Dock.Right);
        header.Children.Add(badges);
        header.Children.Add(new TextBlock { Text = loc.DisplayName, FontSize = 16, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        stack.Children.Add(header);

        var fsInfo = string.Join(" · ", new[]
        {
            loc.FriendlyMount,
            loc.Kind == "removable_disk" ? "Removable disk" : loc.Kind == "fixed_disk" ? "Fixed disk" : "Unknown disk",
            loc.Filesystem,
            loc.VolumeSerial is not null ? $"Serial {loc.VolumeSerial}" : null
        }.Where(s => !string.IsNullOrWhiteSpace(s)));

        stack.Children.Add(new TextBlock
        {
            Text = fsInfo,
            Style = (Style)Application.Current.FindResource("SubtleText"),
            FontSize = 13,
            Margin = new Thickness(0, 6, 0, 0)
        });
        stack.Children.Add(new TextBlock
        {
            Text = $"Folder: {loc.RelativePath} · {loc.ReplicaCount:N0} verified backup records ({FormatHelpers.FormatSize(loc.TotalBytes)}) · Last seen: {FormatHelpers.FormatTimestamp(loc.LastSeenAt)}",
            Style = (Style)Application.Current.FindResource("SubtleText"),
            FontSize = 12,
            Margin = new Thickness(0, 2, 0, 6)
        });

        if (loc.CapacityBytes is > 0 && loc.FreeBytes is { } free)
        {
            var total = loc.CapacityBytes.Value;
            var used = Math.Clamp(total - free, 0, total);
            stack.Children.Add(new ProgressBar
            {
                Maximum = 100,
                Value = 100d * used / total,
                Height = 7,
                Margin = new Thickness(0, 2, 0, 4)
            });
            var capLabel = loc.Health == LocationHealth.Available
                ? $"{FormatHelpers.FormatSize(total)} total · {FormatHelpers.FormatSize(used)} used · {FormatHelpers.FormatSize(free)} free"
                : $"Last seen capacity: {FormatHelpers.FormatSize(total)} total · {FormatHelpers.FormatSize(free)} free (drive currently unavailable)";
            stack.Children.Add(new TextBlock { Text = capLabel, Style = (Style)Application.Current.FindResource("SubtleText"), FontSize = 12 });
        }

        if (loc.Health == LocationHealth.MarkerMismatch)
        {
            stack.Children.Add(new TextBlock
            {
                Text = "Writes are paused because this disk's verification marker is missing or does not match. Use 'Relink folder…' only after verifying this is the intended backup disk.",
                Foreground = FormatHelpers.HealthBrush(loc.Health),
                FontSize = 12,
                Margin = new Thickness(0, 6, 0, 0)
            });
        }
        else if (loc.Health == LocationHealth.FolderMissing)
        {
            stack.Children.Add(new TextBlock
            {
                Text = "The disk is mounted, but the configured backup folder was moved or deleted. Use 'Relink folder…' to point PocketDrive to its new path without losing records.",
                Foreground = FormatHelpers.HealthBrush(loc.Health),
                FontSize = 12,
                Margin = new Thickness(0, 6, 0, 0)
            });
        }

        var actions = new WrapPanel { Margin = new Thickness(0, 10, 0, 0) };
        if (!loc.IsSelected)
        {
            var activate = new Button { Content = "Set as active", Style = (Style)Application.Current.FindResource("PrimaryButton") };
            activate.Click += (_, _) => SelectLocation(loc);
            actions.Children.Add(activate);
        }
        var rename = new Button { Content = "Rename" };
        rename.Click += (_, _) => RenameLocation(loc);
        actions.Children.Add(rename);

        var verify = new Button { Content = "Verify marker" };
        verify.Click += async (_, _) => await VerifyMarkerAsync(loc);
        actions.Children.Add(verify);

        var relink = new Button { Content = "Relink folder…" };
        relink.Click += (_, _) => RelinkLocation(loc);
        actions.Children.Add(relink);

        var dateBox = new CheckBox
        {
            Content = "Use year and month folders",
            IsChecked = loc.GroupByDate,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 0, 8)
        };
        dateBox.Click += (_, _) => ToggleDateGrouping(loc, dateBox.IsChecked == true);
        actions.Children.Add(dateBox);

        stack.Children.Add(actions);

        return new Border
        {
            Style = (Style)Application.Current.FindResource("Card"),
            Margin = new Thickness(0, 0, 0, 12),
            Child = stack
        };
    }

    private static Border Pill(string text, Color fg, Color bg) => new()
    {
        Background = new SolidColorBrush(bg),
        CornerRadius = new CornerRadius(5),
        Padding = new Thickness(8, 2, 8, 2),
        Margin = new Thickness(6, 0, 0, 0),
        Child = new TextBlock { Text = text, Foreground = new SolidColorBrush(fg), FontSize = 11, FontWeight = FontWeights.SemiBold }
    };

    private async void Add_Click(object sender, RoutedEventArgs e)
    {
        if (server is null) return;
        var dialog = new OpenFolderDialog { Title = "Select a backup storage location" };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true)
            return;
        AddButton.IsEnabled = false;
        try
        {
            await Task.Run(() => server.ConfigureStorage(dialog.FolderName));
            StatusText.Text = "Storage location configured and set as active. Existing backups on other locations were kept intact.";
            Refresh(refreshHealth: false);
            Changed?.Invoke();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            MessageBox.Show(Window.GetWindow(this), ex.Message, "Could not add storage location", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            AddButton.IsEnabled = true;
        }
    }

    private async void SelectLocation(StorageLocationInfo loc)
    {
        if (server is null) return;
        try
        {
            await Task.Run(() => server.SelectLocation(loc.Id));
            StatusText.Text = $"'{loc.DisplayName}' is now the active backup destination. Existing backups on all other locations remain intact.";
            Refresh(refreshHealth: true);
            Changed?.Invoke();
        }
        catch (Exception ex)
        {
            MessageBox.Show(Window.GetWindow(this), ex.Message, "Could not switch location", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void RenameLocation(StorageLocationInfo loc)
    {
        if (server is null) return;
        var name = PromptDialog.AskText(Window.GetWindow(this), "Rename storage location", "Enter a friendly name for this disk/folder:", loc.DisplayName);
        if (name is null) return;
        try
        {
            server.RenameLocation(loc.Id, name);
            Refresh(refreshHealth: false);
            Changed?.Invoke();
        }
        catch (Exception ex) { MessageBox.Show(Window.GetWindow(this), ex.Message, "PocketDrive", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    private async Task VerifyMarkerAsync(StorageLocationInfo loc)
    {
        if (server is null) return;
        var ok = await Task.Run(() => server.VerifyLocationMarker(loc.Id));
        StatusText.Text = ok
            ? $"'{loc.DisplayName}' disk marker verified and mounted."
            : $"'{loc.DisplayName}' could not be verified. Check drive connection and folder status.";
        Refresh(refreshHealth: false);
        Changed?.Invoke();
    }

    private async void RelinkLocation(StorageLocationInfo loc)
    {
        if (server is null) return;
        var dialog = new OpenFolderDialog { Title = $"Select the folder for '{loc.DisplayName}'" };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true)
            return;
        try
        {
            await Task.Run(() => server.RelinkLocation(loc.Id, dialog.FolderName, trustMarkerOrVolumeChange: false));
            StatusText.Text = $"Relinked '{loc.DisplayName}' successfully.";
            Refresh(refreshHealth: false);
            Changed?.Invoke();
        }
        catch (IOException ex)
        {
            var confirm = MessageBox.Show(Window.GetWindow(this),
                $"{ex.Message}\n\nTrust this folder and bind it to '{loc.DisplayName}'? Existing records will be preserved.",
                "Confirm relink", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
            if (confirm != MessageBoxResult.Yes)
                return;
            try
            {
                await Task.Run(() => server.RelinkLocation(loc.Id, dialog.FolderName, trustMarkerOrVolumeChange: true));
                StatusText.Text = $"Re-bound '{loc.DisplayName}' to the selected folder.";
                Refresh(refreshHealth: false);
                Changed?.Invoke();
            }
            catch (Exception inner)
            {
                MessageBox.Show(Window.GetWindow(this), inner.Message, "Could not relink location", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
    }

    private void ToggleDateGrouping(StorageLocationInfo loc, bool groupByDate)
    {
        if (server is null) return;
        try
        {
            server.SetBackupDateGrouping(loc.Id, groupByDate);
            Changed?.Invoke();
        }
        catch (Exception ex)
        {
            MessageBox.Show(Window.GetWindow(this), ex.Message, "PocketDrive", MessageBoxButton.OK, MessageBoxImage.Warning);
            Refresh(refreshHealth: false);
        }
    }

    private void StartCopy_Click(object sender, RoutedEventArgs e)
    {
        if (server is null)
            return;
        var locations = server.ListLocations(refreshHealth: false);
        if (locations.Count < 2)
        {
            MessageBox.Show(Window.GetWindow(this), "Add at least two storage locations before copying backups between locations.",
                "Copy backups", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var sourceId = PromptDialog.AskChoice(Window.GetWindow(this), "Source backup location",
            "Choose the source storage location whose verified backups you want to copy:",
            locations.Select(l => ($"{l.DisplayName} ({l.Health.ToDisplayLabel()}, {l.ReplicaCount} items)", l.Id)).ToArray());
        if (sourceId == Guid.Empty)
            return;

        var targets = locations.Where(l => l.Id != sourceId).ToArray();
        var targetId = PromptDialog.AskChoice(Window.GetWindow(this), "Target backup location",
            "Choose the destination storage location (original backups on source will NEVER be deleted):",
            targets.Select(l => ($"{l.DisplayName} ({l.Health.ToDisplayLabel()})", l.Id)).ToArray());
        if (targetId == Guid.Empty)
            return;

        try
        {
            var plan = server.PreviewCopyPlan(sourceId, targetId);
            var freeText = plan.TargetFreeBytes is long f ? FormatHelpers.FormatSize(f) : "unknown (target offline)";
            var warning = plan.TargetFreeBytes is not null && !plan.HasSufficientSpace
                ? "\n\nWARNING: Target free space may be insufficient (including 256 MiB reserve)."
                : "";
            var waitNote = plan.WaitingForSourceCount > 0
                ? $"\n• Waiting for source disk to reconnect: {plan.WaitingForSourceCount:N0}"
                : "";
            var message =
                $"Copy plan: {plan.SourceLocationName} → {plan.TargetLocationName}\n\n" +
                $"• Verified source records: {plan.TotalAssets:N0}\n" +
                $"• Already on target (skip): {plan.AlreadyOnTarget:N0}\n" +
                $"• Duplicate content on target (link only, 0 bytes): {plan.DuplicateMatchesOnTarget:N0}\n" +
                $"• Files to copy: {plan.ToCopyCount:N0} ({FormatHelpers.FormatSize(plan.BytesToCopy)})\n" +
                $"• Target free space: {freeText}{waitNote}{warning}\n\n" +
                "Originals on the source location will NOT be modified or deleted. Queue these copy jobs now?";
            if (MessageBox.Show(Window.GetWindow(this), message, "Confirm cross-location copy",
                    MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.Yes) != MessageBoxResult.Yes)
                return;

            var queued = server.QueueCopyBatch(sourceId, targetId);
            StatusText.Text = queued == 0
                ? "Everything from the source location is already backed up on the target location."
                : $"Queued {queued:N0} copy job(s) with SHA-256 verification and deduplication.";
            RefreshCopySection();
            Changed?.Invoke();
        }
        catch (Exception ex)
        {
            MessageBox.Show(Window.GetWindow(this), ex.Message, "Could not start copy", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void PauseCopy_Click(object sender, RoutedEventArgs e)
    {
        server?.PauseCopyJobs();
        RefreshCopySection();
    }

    private void ResumeCopy_Click(object sender, RoutedEventArgs e)
    {
        server?.ResumeCopyJobs();
        RefreshCopySection();
    }

    private void CancelCopy_Click(object sender, RoutedEventArgs e)
    {
        if (server is null)
            return;
        if (MessageBox.Show(Window.GetWindow(this),
                "Cancel all pending copy jobs? Only incomplete staging files on the target will be removed; original backups are untouched.",
                "Cancel copy jobs", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;
        server.CancelAllPendingCopyJobs();
        RefreshCopySection();
    }

    private void Refresh_Click(object sender, RoutedEventArgs e)
    {
        StatusText.Text = "Checking connected volumes and verification markers…";
        Refresh(refreshHealth: true);
        Changed?.Invoke();
    }
}
