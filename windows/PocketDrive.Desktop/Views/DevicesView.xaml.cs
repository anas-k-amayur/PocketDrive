using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PocketDrive.Server;

namespace PocketDrive.Desktop.Views;

public partial class DevicesView : UserControl
{
    private PhaseZeroServer? server;
    public event Action<Guid?, Guid?>? RequestNewQr;
    public event Action<TrustedDevice>? RequestRecovery;
    public event Action? Changed;

    public DevicesView()
    {
        InitializeComponent();
    }

    public void Attach(PhaseZeroServer server)
    {
        this.server = server;
        Refresh();
    }

    public void UpdateQr(BitmapImage? bitmap, string status, string placeholder, bool canGenerate)
    {
        PairingQr.Source = bitmap;
        PairingStatus.Text = status;
        PairingPlaceholder.Text = placeholder;
        PairingPlaceholder.Visibility = bitmap is null ? Visibility.Visible : Visibility.Collapsed;
        PairButton.IsEnabled = canGenerate;
        if (bitmap != null) Page.ScrollToTop();
    }

    public void Refresh()
    {
        if (server is null)
            return;
        PopulateTargets();
        var devices = server.GetTrustedDevices(includeRevoked: ShowRevokedCheck.IsChecked == true);
        var folders = server.ListFolders(includeArchived: false);
        var now = DateTimeOffset.Now;

        DeviceEmpty.Visibility = devices.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        RevokeAllButton.IsEnabled = devices.Any(d => d.RevokedAt is null);
        DevicesPanel.ItemsSource = devices.Select(device => BuildDeviceCard(device, folders, now)).ToArray();
    }

    private void PopulateTargets()
    {
        if (server is null) return;
        var prev = PairingTargetBox.SelectedItem as PairingTarget;
        PairingTargetBox.Items.Clear();
        PairingTargetBox.Items.Add(new PairingTarget("Create new device folder (Default Profile)", null, null));
        foreach (var profile in server.ListProfiles())
            PairingTargetBox.Items.Add(new PairingTarget($"New folder in profile: {profile.DisplayName}", null, profile.ProfileId));
        foreach (var folder in server.ListFolders())
            PairingTargetBox.Items.Add(new PairingTarget($"Existing folder: {folder.ProfileName} / {folder.DisplayName}", folder.FolderId, null));
        var idx = prev is null ? 0 : Math.Max(0, PairingTargetBox.Items.Cast<PairingTarget>().ToList()
            .FindIndex(t => t.FolderId == prev.FolderId && t.ProfileId == prev.ProfileId));
        PairingTargetBox.SelectedIndex = idx;
    }

    private Border BuildDeviceCard(TrustedDevice device, IReadOnlyList<UserFolderInfo> folders, DateTimeOffset now)
    {
        var activeText = device.RevokedAt is not null
            ? $"Revoked {device.RevokedAt.Value.LocalDateTime:g}"
            : device.LastSeen is not { } lastSeen
                ? "Away"
                : now - lastSeen < TimeSpan.FromSeconds(90)
                    ? "Active"
                    : $"Last active {lastSeen.LocalDateTime:g}";

        var stack = new StackPanel();
        stack.Children.Add(new TextBlock { Text = device.Name, FontSize = 14, FontWeight = FontWeights.SemiBold });
        stack.Children.Add(new TextBlock
        {
            Text = $"{device.ProfileName} / {device.ActiveFolderName} · {activeText}",
            Style = (Style)Application.Current.FindResource("SubtleText"),
            FontSize = 12,
            Margin = new Thickness(0, 2, 0, 6)
        });

        var actions = new WrapPanel();
        var rename = new Button { Content = "Rename" };
        rename.Click += (_, _) => RenameDevice(device);
        actions.Children.Add(rename);

        if (device.RevokedAt is null)
        {
            if (folders.FirstOrDefault(f => f.FolderId == device.ActiveFolderId) is { } folder)
            {
                stack.Children.Add(new TextBlock
                {
                    Text = $"{folder.AssetCount:N0} items · Last seen {device.LastSeen?.LocalDateTime.ToString("g") ?? "unknown"}",
                    Style = (Style)Application.Current.FindResource("SubtleText"),
                    FontSize = 12,
                    Margin = new Thickness(0, 0, 0, 6)
                });
                var reconnect = new Button
                {
                    Content = new TextBlock { Text = "Reconnect reinstalled phone", TextWrapping = TextWrapping.Wrap },
                    Style = (Style)Application.Current.FindResource("PrimaryButton")
                };
                reconnect.SetBinding(IsEnabledProperty, new System.Windows.Data.Binding(nameof(IsEnabled)) { Source = PairButton });
                reconnect.Click += (_, _) => RequestRecovery?.Invoke(device);
                stack.Children.Add(reconnect);
            }
            var assign = new Button { Content = "Assign folder" };
            assign.Click += (_, _) => AssignFolder(device, folders);
            actions.Children.Add(assign);

            var revoke = new Button { Content = "Revoke" };
            revoke.Click += (_, _) => RevokeDevice(device);
            actions.Children.Add(revoke);
        }
        stack.Children.Add(actions);

        return new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(248, 250, 252)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(217, 225, 235)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10, 8, 10, 8),
            Margin = new Thickness(0, 0, 0, 8),
            Child = stack
        };
    }

    private void NewQr_Click(object sender, RoutedEventArgs e)
    {
        if (PairingTargetBox.SelectedItem is PairingTarget target)
            RequestNewQr?.Invoke(target.FolderId, target.ProfileId);
    }

    private void RenameDevice(TrustedDevice device)
    {
        if (server is null) return;
        var name = PromptDialog.AskText(Window.GetWindow(this), "Rename device", "Enter a new device name:", device.Name);
        if (name is null) return;
        try
        {
            server.RenameDevice(device.DeviceId, name);
            Refresh();
            Changed?.Invoke();
        }
        catch (Exception ex) { MessageBox.Show(Window.GetWindow(this), ex.Message, "PocketDrive", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    private void AssignFolder(TrustedDevice device, IReadOnlyList<UserFolderInfo> folders)
    {
        if (server is null || folders.Count == 0) return;
        var chosen = PromptDialog.AskChoice(Window.GetWindow(this), "Assign device folder",
            $"Select which folder '{device.Name}' should back up to and browse:",
            folders.Select(f => ($"{f.ProfileName} / {f.DisplayName}", f.FolderId)).ToArray(),
            Math.Max(0, folders.ToList().FindIndex(f => f.FolderId == device.ActiveFolderId)));
        if (chosen == Guid.Empty || chosen == device.ActiveFolderId) return;
        try
        {
            server.AssignDeviceFolder(device.DeviceId, chosen);
            Refresh();
            Changed?.Invoke();
        }
        catch (Exception ex) { MessageBox.Show(Window.GetWindow(this), ex.Message, "PocketDrive", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    private void RevokeDevice(TrustedDevice device)
    {
        if (server is null) return;
        if (MessageBox.Show(Window.GetWindow(this),
                $"Revoke backup access for '{device.Name}'? Its folder and existing backups stay intact, and you can re-pair it later to the same folder.",
                "Revoke device", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;
        server.RevokeDevice(device.DeviceId);
        Refresh();
        Changed?.Invoke();
    }

    private void RevokeAll_Click(object sender, RoutedEventArgs e)
    {
        if (server is null) return;
        if (MessageBox.Show(Window.GetWindow(this),
                "Remove backup access for every paired device? Existing backup folders and metadata stay intact.",
                "Revoke all access", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;
        server.RevokeAllDevices();
        Refresh();
        Changed?.Invoke();
    }

    private void ShowRevoked_Click(object sender, RoutedEventArgs e) => Refresh();

    private sealed record PairingTarget(string Label, Guid? FolderId, Guid? ProfileId)
    {
        public override string ToString() => Label;
    }
}
