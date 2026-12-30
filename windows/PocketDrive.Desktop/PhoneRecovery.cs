using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows;
using System.Windows.Controls;
using PocketDrive.Server;

namespace PocketDrive.Desktop;

internal sealed record PhoneRecovery(TrustedDevice Device, UserFolderInfo Folder)
{
    internal string Target => $"{Folder.ProfileName} / {Folder.DisplayName}";
    internal string Description => $"{Device.Name} · {Target}\n" +
        $"{Folder.AssetCount:N0} items · Last seen {Device.LastSeen?.LocalDateTime.ToString("g") ?? "unknown"}\n" +
        $"Disk folder · {Folder.DiskFolderName}";

    internal static PhoneRecovery[] Candidates(IEnumerable<TrustedDevice> devices, IEnumerable<UserFolderInfo> folders) =>
        (from device in devices
         where device.RevokedAt == null
         join folder in folders on device.ActiveFolderId equals folder.FolderId
         where !folder.Archived && folder.ProfileId == device.ProfileId
         orderby device.LastSeen descending
         select new PhoneRecovery(device, folder)).ToArray();

    internal static PhoneRecovery? Choose(Window owner, IReadOnlyList<PhoneRecovery> choices)
    {
        var panel = new DockPanel { Margin = new Thickness(20) };
        var dialog = new Window
        {
            Owner = owner, Content = panel, Width = 520, Height = 425, MinHeight = 260, MinWidth = 360,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Title = "Reconnect reinstalled phone"
        };
        var lead = new TextBlock
        {
            Text = "Select the previous pairing for this phone. Check its folder and last activity before continuing.",
            Margin = new Thickness(0,0,0,12)
        };
        DockPanel.SetDock(lead, Dock.Top);
        panel.Children.Add(lead);
        var buttons = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0,12,0,0) };
        DockPanel.SetDock(buttons, Dock.Bottom);
        var review = new Button { Content = "Review access", IsEnabled = false, IsDefault = true };
        review.Click += (_, _) => dialog.DialogResult = true;
        buttons.Children.Add(review);
        buttons.Children.Add(new Button { Content = "Cancel", IsCancel = true });
        panel.Children.Add(buttons);
        var list = new ListBox { SelectionMode = SelectionMode.Single };
        ScrollViewer.SetHorizontalScrollBarVisibility(list, ScrollBarVisibility.Disabled);
        foreach (var option in choices)
            list.Items.Add(new TextBlock { Text = option.Description, Margin = new Thickness(6), TextWrapping = TextWrapping.Wrap });
        list.SelectionChanged += (_, _) => review.IsEnabled = list.SelectedIndex >= 0;
        panel.Children.Add(list);
        return dialog.ShowDialog() == true && list.SelectedIndex >= 0 ? choices[list.SelectedIndex] : null;
    }
}

internal static class PairingQrPayload
{
    // Recovery targets stay inside the server's short-lived session. Only
    // the mode flag is added to the standard pinned pairing payload.
    internal static string Encode(PhaseZeroServer server, string[] endpoints, PairingSession session, bool recovery) =>
        JsonSerializer.Serialize(new
        {
            protocolVersion = PhaseZeroServer.ProtocolVersion,
            serverId = server.ServerId,
            serverName = server.ServerName,
            endpoints,
            port = server.Port,
            pairingToken = session.Token,
            expiresAt = session.ExpiresAt.ToUnixTimeSeconds(),
            certificateFingerprint = server.CertificateFingerprint,
            pairingMode = recovery ? "recover" : null
        }, new JsonSerializerOptions { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull });
}
