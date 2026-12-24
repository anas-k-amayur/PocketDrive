using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using PocketDrive.Server;

namespace PocketDrive.Desktop.Views;

public partial class FoldersView : UserControl
{
    private PhaseZeroServer? server;
    public event Action? Changed;

    public FoldersView()
    {
        InitializeComponent();
    }

    public void Attach(PhaseZeroServer server)
    {
        this.server = server;
        Refresh();
    }

    public void Refresh()
    {
        if (server is null)
            return;
        var profiles = server.ListProfiles(includeArchived: true);
        var folders = server.ListFolders(includeArchived: ShowArchivedCheck.IsChecked == true);
        var locations = server.ListLocations(refreshHealth: false);
        var locNames = locations.ToDictionary(l => l.Id, l => l.DisplayName);

        ProfilesPanel.ItemsSource = profiles.Select(profile => BuildProfileCard(profile, locNames)).ToArray();
        FoldersPanel.ItemsSource = folders.Select(folder => BuildFolderCard(folder, profiles, locations, locNames)).ToArray();
    }

    private Border BuildProfileCard(UserProfileInfo profile, Dictionary<Guid, string> locNames)
    {
        var pref = profile.PreferredLocationId is { } lid && locNames.TryGetValue(lid, out var lname)
            ? lname : "Active destination";
        var stack = new StackPanel();
        var header = new DockPanel();
        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        var rename = new Button { Content = "Rename", Margin = new Thickness(0, 0, 6, 0) };
        rename.Click += (_, _) => RenameProfile(profile);
        var prefs = new Button { Content = "Preferences", Margin = new Thickness(0) };
        prefs.Click += (_, _) => EditProfilePreferences(profile);
        buttons.Children.Add(rename);
        buttons.Children.Add(prefs);
        DockPanel.SetDock(buttons, Dock.Right);
        header.Children.Add(buttons);
        header.Children.Add(new TextBlock { Text = profile.DisplayName, FontSize = 15, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        stack.Children.Add(header);
        stack.Children.Add(new TextBlock
        {
            Text = $"{profile.FolderCount} folder(s) · {profile.AssetCount:N0} items ({FormatHelpers.FormatSize(profile.TotalBytes)}) · " +
                   $"{profile.VerifiedCount:N0} available · {profile.OfflineCount:N0} offline · {profile.MissingCount:N0} missing",
            Style = (Style)Application.Current.FindResource("SubtleText"),
            FontSize = 12,
            Margin = new Thickness(0, 4, 0, 0)
        });
        stack.Children.Add(new TextBlock
        {
            Text = $"Preferred location: {pref} · Year/month folders default: {(profile.GroupByDate ? "On" : "Off")}",
            Style = (Style)Application.Current.FindResource("SubtleText"),
            FontSize = 12
        });
        return new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(248, 250, 252)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(217, 225, 235)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12, 10, 12, 10),
            Margin = new Thickness(0, 0, 0, 8),
            Child = stack
        };
    }

    private Border BuildFolderCard(UserFolderInfo folder, IReadOnlyList<UserProfileInfo> profiles,
        IReadOnlyList<StorageLocationInfo> locations, Dictionary<Guid, string> locNames)
    {
        var pref = folder.PreferredLocationId is { } lid && locNames.TryGetValue(lid, out var lname)
            ? lname : "Inherit";
        var groupText = folder.GroupByDate is null ? "Inherit" : folder.GroupByDate.Value ? "On" : "Off";

        var stack = new StackPanel();
        var header = new DockPanel();
        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        var rename = new Button { Content = "Rename", Margin = new Thickness(0, 0, 6, 0) };
        rename.Click += (_, _) => RenameFolder(folder);
        var move = new Button { Content = "Move profile", Margin = new Thickness(0, 0, 6, 0) };
        move.Click += (_, _) => MoveFolder(folder, profiles);
        var prefs = new Button { Content = "Options", Margin = new Thickness(0, 0, 6, 0) };
        prefs.Click += (_, _) => EditFolderOptions(folder, locations);
        var archive = new Button { Content = folder.Archived ? "Unarchive" : "Archive", Margin = new Thickness(0) };
        archive.Click += (_, _) => ToggleArchive(folder);
        buttons.Children.Add(rename);
        buttons.Children.Add(move);
        buttons.Children.Add(prefs);
        buttons.Children.Add(archive);
        DockPanel.SetDock(buttons, Dock.Right);
        header.Children.Add(buttons);

        var titleText = folder.Archived ? $"{folder.DisplayName} [Archived]" : folder.DisplayName;
        header.Children.Add(new TextBlock { Text = titleText, FontSize = 15, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        stack.Children.Add(header);
        stack.Children.Add(new TextBlock
        {
            Text = $"Profile: {folder.ProfileName} · Disk folder: {folder.DiskFolderName}",
            Style = (Style)Application.Current.FindResource("SubtleText"),
            FontSize = 12,
            Margin = new Thickness(0, 4, 0, 0)
        });
        stack.Children.Add(new TextBlock
        {
            Text = $"{folder.AssetCount:N0} items ({FormatHelpers.FormatSize(folder.TotalBytes)}) · " +
                   $"{folder.VerifiedCount:N0} available · {folder.OfflineCount:N0} offline · {folder.MissingCount:N0} missing · " +
                   $"Location: {pref} · Year/month: {groupText}",
            Style = (Style)Application.Current.FindResource("SubtleText"),
            FontSize = 12
        });

        return new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(248, 250, 252)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(217, 225, 235)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12, 10, 12, 10),
            Margin = new Thickness(0, 0, 0, 8),
            Child = stack
        };
    }

    private void NewProfile_Click(object sender, RoutedEventArgs e)
    {
        if (server is null) return;
        var name = PromptDialog.AskText(Window.GetWindow(this), "New user profile", "Enter a name for the new user profile:");
        if (name is null) return;
        try
        {
            server.CreateProfile(name);
            Refresh();
            Changed?.Invoke();
        }
        catch (Exception ex) { MessageBox.Show(Window.GetWindow(this), ex.Message, "PocketDrive", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    private void RenameProfile(UserProfileInfo profile)
    {
        if (server is null) return;
        var name = PromptDialog.AskText(Window.GetWindow(this), "Rename profile", "Enter the new profile name:", profile.DisplayName);
        if (name is null) return;
        try
        {
            server.RenameProfile(profile.ProfileId, name);
            Refresh();
            Changed?.Invoke();
        }
        catch (Exception ex) { MessageBox.Show(Window.GetWindow(this), ex.Message, "PocketDrive", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    private void EditProfilePreferences(UserProfileInfo profile)
    {
        if (server is null) return;
        var locations = server.ListLocations(refreshHealth: false);
        var choices = new List<(string, Guid?)> { ("Use active destination", null) };
        choices.AddRange(locations.Select(l => ($"{l.DisplayName} ({l.Health.ToDisplayLabel()})", (Guid?)l.Id)));
        var defaultIdx = profile.PreferredLocationId is { } pid ? Math.Max(0, choices.FindIndex(c => c.Item2 == pid)) : 0;
        var selected = PromptDialog.AskChoice(Window.GetWindow(this), "Profile preferred location",
            $"Select preferred storage location for '{profile.DisplayName}':", choices, defaultIdx);
        var groupAnswer = MessageBox.Show(Window.GetWindow(this),
            "Group future backups under year and month folders by default?",
            "Date grouping", MessageBoxButton.YesNoCancel, MessageBoxImage.Question,
            profile.GroupByDate ? MessageBoxResult.Yes : MessageBoxResult.No);
        if (groupAnswer == MessageBoxResult.Cancel) return;
        try
        {
            server.SetProfilePreferences(profile.ProfileId, selected, groupAnswer == MessageBoxResult.Yes);
            Refresh();
            Changed?.Invoke();
        }
        catch (Exception ex) { MessageBox.Show(Window.GetWindow(this), ex.Message, "PocketDrive", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    private void NewFolder_Click(object sender, RoutedEventArgs e)
    {
        if (server is null) return;
        var profiles = server.ListProfiles();
        if (profiles.Count == 0) return;
        var profileId = PromptDialog.AskChoice(Window.GetWindow(this), "Select profile",
            "Choose the user profile for this new device folder:",
            profiles.Select(p => (p.DisplayName, p.ProfileId)).ToArray());
        if (profileId == Guid.Empty) return;
        var name = PromptDialog.AskText(Window.GetWindow(this), "New device folder", "Enter a display name for this device folder:");
        if (name is null) return;
        try
        {
            server.CreateFolder(profileId, name);
            Refresh();
            Changed?.Invoke();
        }
        catch (Exception ex) { MessageBox.Show(Window.GetWindow(this), ex.Message, "PocketDrive", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    private void RenameFolder(UserFolderInfo folder)
    {
        if (server is null) return;
        var name = PromptDialog.AskText(Window.GetWindow(this), "Rename device folder",
            "Enter the new display name (files on disk stay in place):", folder.DisplayName);
        if (name is null) return;
        try
        {
            server.RenameFolder(folder.FolderId, name);
            Refresh();
            Changed?.Invoke();
        }
        catch (Exception ex) { MessageBox.Show(Window.GetWindow(this), ex.Message, "PocketDrive", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    private void MoveFolder(UserFolderInfo folder, IReadOnlyList<UserProfileInfo> profiles)
    {
        if (server is null || profiles.Count < 2)
        {
            MessageBox.Show(Window.GetWindow(this), "Create another user profile first to move this folder.", "PocketDrive");
            return;
        }
        var target = PromptDialog.AskChoice(Window.GetWindow(this), "Move folder to profile",
            $"Select the target profile for '{folder.DisplayName}' (no files are moved on disk):",
            profiles.Select(p => (p.DisplayName, p.ProfileId)).ToArray());
        if (target == Guid.Empty || target == folder.ProfileId) return;
        try
        {
            server.MoveFolderToProfile(folder.FolderId, target);
            Refresh();
            Changed?.Invoke();
        }
        catch (Exception ex) { MessageBox.Show(Window.GetWindow(this), ex.Message, "PocketDrive", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    private void EditFolderOptions(UserFolderInfo folder, IReadOnlyList<StorageLocationInfo> locations)
    {
        if (server is null) return;
        var locChoices = new List<(string, Guid?)> { ("Inherit from active destination", null) };
        locChoices.AddRange(locations.Select(l => ($"{l.DisplayName} ({l.Health.ToDisplayLabel()})", (Guid?)l.Id)));
        var defaultIdx = folder.PreferredLocationId is { } lid ? Math.Max(0, locChoices.FindIndex(c => c.Item2 == lid)) : 0;
        var chosenLoc = PromptDialog.AskChoice(Window.GetWindow(this), "Folder storage preference",
            $"Preferred storage location for '{folder.DisplayName}':", locChoices, defaultIdx);
        var groupChoices = new (string, bool?)[] { ("Inherit from destination", null), ("Always use year/month folders", true), ("Album folders only", false) };
        var groupIdx = folder.GroupByDate switch { true => 1, false => 2, _ => 0 };
        var chosenGroup = PromptDialog.AskChoice(Window.GetWindow(this), "Folder date grouping",
            $"Date folder layout for future backups in '{folder.DisplayName}':", groupChoices, groupIdx);
        try
        {
            server.SetFolderPreferences(folder.FolderId, chosenLoc, chosenGroup);
            Refresh();
            Changed?.Invoke();
        }
        catch (Exception ex) { MessageBox.Show(Window.GetWindow(this), ex.Message, "PocketDrive", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    private void ToggleArchive(UserFolderInfo folder)
    {
        if (server is null) return;
        var action = folder.Archived ? "Unarchive" : "Archive";
        if (!folder.Archived && MessageBox.Show(Window.GetWindow(this),
                $"Archive '{folder.DisplayName}'? Its backup metadata and files on disk remain completely intact.",
                "Archive folder", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;
        try
        {
            server.ArchiveFolder(folder.FolderId, !folder.Archived);
            Refresh();
            Changed?.Invoke();
        }
        catch (Exception ex) { MessageBox.Show(Window.GetWindow(this), ex.Message, action, MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    private void ShowArchived_Click(object sender, RoutedEventArgs e) => Refresh();
    private void Refresh_Click(object sender, RoutedEventArgs e) => Refresh();
}
