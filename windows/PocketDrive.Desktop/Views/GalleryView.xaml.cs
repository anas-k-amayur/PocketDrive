using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PocketDrive.Server;

namespace PocketDrive.Desktop.Views;

public partial class GalleryView : UserControl
{
    private const int PageSize = 60;
    private PhaseZeroServer? server;
    private bool suppressingFilters;
    private int pageOffset;
    private int totalMatched;
    private IReadOnlyList<GalleryItemView> currentItems = [];
    private CancellationTokenSource? thumbCts;
    private readonly SemaphoreSlim thumbGate = new(4);
    private readonly Dictionary<Guid, BitmapImage> thumbMemory = new();
    private readonly Queue<Guid> thumbOrder = new();

    public GalleryView()
    {
        InitializeComponent();
        StatusFilter.Items.Add(new FilterOption<string>("All statuses", "all"));
        StatusFilter.Items.Add(new FilterOption<string>("Available", "available"));
        StatusFilter.Items.Add(new FilterOption<string>("Offline", "offline"));
        StatusFilter.Items.Add(new FilterOption<string>("Missing", "missing"));
        StatusFilter.SelectedIndex = 0;

        TypeFilter.Items.Add(new FilterOption<string>("All types", "all"));
        TypeFilter.Items.Add(new FilterOption<string>("Photos", "image"));
        TypeFilter.Items.Add(new FilterOption<string>("Videos", "video"));
        TypeFilter.SelectedIndex = 0;
    }

    public void Attach(PhaseZeroServer server)
    {
        this.server = server;
        RefreshAll();
    }

    public void RefreshAll()
    {
        if (server is null)
            return;
        PopulateFilterDropdowns();
        LoadPage();
    }

    public void Locate(GalleryItemView photo)
    {
        suppressingFilters = true;
        try
        {
            SelectByValue<Guid?>(ProfileFilter, photo.ProfileId);
            RepopulateFolders(photo.ProfileId, photo.FolderId);
            RepopulateAlbums(photo.ProfileId, photo.FolderId, photo.Album);
            TypeFilter.SelectedIndex = StatusFilter.SelectedIndex = LocationFilter.SelectedIndex = 0;
            SearchBox.Text = photo.Name;
            pageOffset = 0;
        }
        finally { suppressingFilters = false; }
        LoadPage();
    }

    public void CancelPending()
    {
        thumbCts?.Cancel();
        thumbCts?.Dispose();
        thumbCts = null;
    }

    private void PopulateFilterDropdowns()
    {
        if (server is null)
            return;
        suppressingFilters = true;
        try
        {
            var prevProfile = (ProfileFilter.SelectedItem as FilterOption<Guid?>)?.Value;
            var prevFolder = (FolderFilter.SelectedItem as FilterOption<Guid?>)?.Value;
            var prevAlbum = (AlbumFilter.SelectedItem as FilterOption<string?>)?.Value;
            var prevLocation = (LocationFilter.SelectedItem as FilterOption<Guid?>)?.Value;

            ProfileFilter.Items.Clear();
            ProfileFilter.Items.Add(new FilterOption<Guid?>("All profiles", null));
            foreach (var profile in server.ListProfiles(includeArchived: true))
                ProfileFilter.Items.Add(new FilterOption<Guid?>(profile.DisplayName, profile.ProfileId));
            SelectByValue(ProfileFilter, prevProfile);

            RepopulateFolders(prevProfile, prevFolder);
            RepopulateAlbums(prevProfile, (FolderFilter.SelectedItem as FilterOption<Guid?>)?.Value, prevAlbum);

            LocationFilter.Items.Clear();
            LocationFilter.Items.Add(new FilterOption<Guid?>("All locations", null));
            foreach (var loc in server.ListLocations(refreshHealth: false))
            {
                var suffix = loc.Health == LocationHealth.Available ? "" : " [Offline]";
                LocationFilter.Items.Add(new FilterOption<Guid?>($"{loc.DisplayName}{suffix}", loc.Id));
            }
            SelectByValue(LocationFilter, prevLocation);
        }
        finally
        {
            suppressingFilters = false;
        }
    }

    private void RepopulateFolders(Guid? profileId, Guid? previousFolder)
    {
        if (server is null)
            return;
        FolderFilter.Items.Clear();
        FolderFilter.Items.Add(new FilterOption<Guid?>("All folders", null));
        foreach (var folder in server.ListFolders(profileId, includeArchived: true))
        {
            var archived = folder.Archived ? " [Archived]" : "";
            var label = profileId is null ? $"{folder.ProfileName} / {folder.DisplayName}{archived}" : $"{folder.DisplayName}{archived}";
            FolderFilter.Items.Add(new FilterOption<Guid?>(label, folder.FolderId));
        }
        SelectByValue(FolderFilter, previousFolder);
    }

    private void RepopulateAlbums(Guid? profileId, Guid? folderId, string? previousAlbum)
    {
        if (server is null)
            return;
        AlbumFilter.Items.Clear();
        AlbumFilter.Items.Add(new FilterOption<string?>("All albums", null));
        foreach (var album in server.ListAlbums(profileId, folderId))
            AlbumFilter.Items.Add(new FilterOption<string?>(album, album));
        SelectByValue(AlbumFilter, previousAlbum);
    }

    private async void LoadPage()
    {
        if (server is null)
            return;
        CancelPending();
        thumbCts = new CancellationTokenSource();
        var ct = thumbCts.Token;

        var query = new GalleryQuery(
            ProfileId: (ProfileFilter.SelectedItem as FilterOption<Guid?>)?.Value,
            FolderId: (FolderFilter.SelectedItem as FilterOption<Guid?>)?.Value,
            LocationId: (LocationFilter.SelectedItem as FilterOption<Guid?>)?.Value,
            Album: (AlbumFilter.SelectedItem as FilterOption<string?>)?.Value,
            MediaType: (TypeFilter.SelectedItem as FilterOption<string>)?.Value ?? "all",
            Availability: (StatusFilter.SelectedItem as FilterOption<string>)?.Value ?? "all",
            Search: SearchBox.Text,
            Offset: pageOffset,
            Limit: PageSize);

        var page = await Task.Run(() => server.QueryGallery(query));
        if (ct.IsCancellationRequested)
            return;

        currentItems = page.Items;
        totalMatched = page.TotalMatched;
        var s = page.Summary;
        SummaryText.Text = $"{s.TotalAssets:N0} items ({FormatHelpers.FormatSize(s.TotalBytes)}) · " +
                           $"{s.AvailableAssets:N0} available · {s.OfflineAssets:N0} offline · {s.MissingAssets:N0} missing";

        TilePanel.Children.Clear();
        EmptyText.Visibility = page.Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        var imageTargets = new List<(GalleryItemView Item, Image Target, TextBlock Placeholder)>();
        for (var i = 0; i < page.Items.Count; i++)
        {
            var idx = i;
            var item = page.Items[i];
            var (tile, img, placeholder) = CreateTile(item, () => OpenViewer(idx));
            TilePanel.Children.Add(tile);
            imageTargets.Add((item, img, placeholder));
        }

        var pageCount = Math.Max(1, (totalMatched + PageSize - 1) / PageSize);
        var currentPage = (pageOffset / PageSize) + 1;
        PageText.Text = $"Page {currentPage} of {pageCount} ({totalMatched:N0} matched)";
        PrevPageButton.IsEnabled = pageOffset > 0;
        NextPageButton.IsEnabled = pageOffset + PageSize < totalMatched;

        _ = LoadThumbnailsAsync(imageTargets, ct);
    }

    private (Border Tile, Image Image, TextBlock Placeholder) CreateTile(GalleryItemView item, Action onOpen)
    {
        var image = new Image
        {
            Stretch = Stretch.UniformToFill,
            Visibility = Visibility.Collapsed
        };
        var placeholder = new TextBlock
        {
            Text = item.IsVideo ? "VIDEO" : "PHOTO",
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(Color.FromRgb(100, 116, 139)),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        var mediaBox = new Grid
        {
            Width = 156,
            Height = 108,
            Background = new SolidColorBrush(Color.FromRgb(233, 239, 245))
        };
        mediaBox.Children.Add(placeholder);
        mediaBox.Children.Add(image);

        if (item.IsVideo)
        {
            mediaBox.Children.Add(new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(190, 24, 38, 58)),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(5, 1, 5, 1),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(4),
                Child = new TextBlock { Text = "Video", FontSize = 10, Foreground = Brushes.White, FontWeight = FontWeights.SemiBold }
            });
        }

        var badgeInfo = FormatHelpers.StatusBadge(item);
        var badge = new Border
        {
            Background = badgeInfo.Background,
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(6, 2, 6, 2),
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(0, 4, 0, 0),
            Child = new TextBlock
            {
                Text = badgeInfo.Label,
                Foreground = badgeInfo.Foreground,
                FontSize = 10,
                FontWeight = FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis
            }
        };

        var stack = new StackPanel { Width = 156 };
        stack.Children.Add(mediaBox);
        stack.Children.Add(new TextBlock
        {
            Text = item.Name,
            FontWeight = FontWeights.SemiBold,
            FontSize = 12,
            Margin = new Thickness(0, 6, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap,
            ToolTip = item.Name
        });
        stack.Children.Add(new TextBlock
        {
            Text = $"{item.FolderName} · {item.Album}",
            FontSize = 11,
            Foreground = (Brush)Application.Current.FindResource("MutedInk"),
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap,
            ToolTip = $"{item.ProfileName} / {item.FolderName} / {item.Album}"
        });
        stack.Children.Add(badge);

        var tile = new Border
        {
            Background = Brushes.White,
            BorderBrush = new SolidColorBrush(Color.FromRgb(217, 225, 235)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(8),
            Margin = new Thickness(0, 0, 10, 10),
            Cursor = Cursors.Hand,
            Child = stack
        };
        tile.MouseLeftButtonUp += (_, _) => onOpen();
        return (tile, image, placeholder);
    }

    private async Task LoadThumbnailsAsync(List<(GalleryItemView Item, Image Target, TextBlock Placeholder)> targets,
        CancellationToken ct)
    {
        if (server is null)
            return;
        foreach (var (item, image, placeholder) in targets)
        {
            if (ct.IsCancellationRequested)
                return;
            if (thumbMemory.TryGetValue(item.AssetId, out var cached))
            {
                image.Source = cached;
                image.Visibility = Visibility.Visible;
                placeholder.Visibility = Visibility.Collapsed;
                continue;
            }
            _ = Task.Run(async () =>
            {
                try
                {
                    await thumbGate.WaitAsync(ct);
                    try
                    {
                        var thumb = await server.GetAssetThumbnailAsync(item.AssetId, ct);
                        if (thumb is null || ct.IsCancellationRequested)
                            return;
                        var bmp = FormatHelpers.DecodeBitmap(thumb.Bytes);
                        if (bmp is null || ct.IsCancellationRequested)
                            return;
                        await Dispatcher.InvokeAsync(() =>
                        {
                            if (ct.IsCancellationRequested)
                                return;
                            CacheThumb(item.AssetId, bmp);
                            image.Source = bmp;
                            image.Visibility = Visibility.Visible;
                            placeholder.Visibility = Visibility.Collapsed;
                        });
                    }
                    finally
                    {
                        thumbGate.Release();
                    }
                }
                catch (OperationCanceledException) { }
            }, ct);
        }
    }

    private void CacheThumb(Guid assetId, BitmapImage bmp)
    {
        if (thumbMemory.ContainsKey(assetId))
            return;
        thumbMemory[assetId] = bmp;
        thumbOrder.Enqueue(assetId);
        while (thumbOrder.Count > 240)
            thumbMemory.Remove(thumbOrder.Dequeue());
    }

    private void OpenViewer(int startIndex)
    {
        if (server is null || currentItems.Count == 0)
            return;
        var viewer = new MediaViewerWindow(server, currentItems, startIndex)
        {
            Owner = Window.GetWindow(this)
        };
        viewer.ShowDialog();
        if (viewer.MediaStateChanged)
            LoadPage();
    }

    private void ProfileFilter_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (suppressingFilters)
            return;
        suppressingFilters = true;
        try
        {
            var pid = (ProfileFilter.SelectedItem as FilterOption<Guid?>)?.Value;
            RepopulateFolders(pid, null);
            RepopulateAlbums(pid, null, null);
        }
        finally
        {
            suppressingFilters = false;
        }
        pageOffset = 0;
        LoadPage();
    }

    private void Filter_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (suppressingFilters)
            return;
        pageOffset = 0;
        LoadPage();
    }

    private void Search_Click(object sender, RoutedEventArgs e)
    {
        pageOffset = 0;
        LoadPage();
    }

    private void SearchBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            pageOffset = 0;
            LoadPage();
        }
    }

    private void Refresh_Click(object sender, RoutedEventArgs e) => RefreshAll();

    private void PrevPage_Click(object sender, RoutedEventArgs e)
    {
        pageOffset = Math.Max(0, pageOffset - PageSize);
        LoadPage();
    }

    private void NextPage_Click(object sender, RoutedEventArgs e)
    {
        if (pageOffset + PageSize < totalMatched)
        {
            pageOffset += PageSize;
            LoadPage();
        }
    }

    private static void SelectByValue<T>(ComboBox box, T value)
    {
        for (var i = 0; i < box.Items.Count; i++)
        {
            if (box.Items[i] is FilterOption<T> opt && EqualityComparer<T>.Default.Equals(opt.Value, value))
            {
                box.SelectedIndex = i;
                return;
            }
        }
        if (box.Items.Count > 0)
            box.SelectedIndex = 0;
    }

    private sealed record FilterOption<T>(string Label, T Value)
    {
        public override string ToString() => Label;
    }
}
