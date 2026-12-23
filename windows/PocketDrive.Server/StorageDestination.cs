using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace PocketDrive.Server;

public sealed record BackupStorage(Guid Id, string Name, bool Available, long? CapacityBytes, long? FreeBytes);

[SupportedOSPlatform("windows")]
internal sealed class StorageDestination
{
    private const string SettingsFile = "backup-destinations.json";
    private readonly LocalState state;
    private readonly object sync = new();
    private Settings settings;

    public StorageDestination(LocalState state)
    {
        this.state = state;
        settings = state.Read<Settings>(SettingsFile) ?? new Settings(Guid.Empty, []);
        if (settings.Selected == Guid.Empty)
        {
            var folder = Path.Combine(state.DirectoryPath, "Library");
            Directory.CreateDirectory(folder);
            Configure(folder);
        }
    }

    public void Configure(string folder)
    {
        var fullPath = Path.GetFullPath(folder);
        if (!Directory.Exists(fullPath))
            throw new IOException("Select an existing folder on a local disk.");
        EnsureSafe(fullPath);
        var mount = new StringBuilder(32768);
        if (!GetVolumePathName(fullPath, mount, mount.Capacity) || GetDriveType(mount.ToString()) is not (2 or 3))
            throw new IOException("Select a folder on a fixed or removable local disk.");
        var volume = new StringBuilder(64);
        if (!GetVolumeNameForVolumeMountPoint(mount.ToString(), volume, volume.Capacity))
            throw new IOException("Windows could not identify the selected disk.", new Win32Exception());
        var relative = Path.GetRelativePath(mount.ToString(), fullPath);

        lock (sync)
        {
            var existing = settings.Destinations.FirstOrDefault(item =>
                item.Volume.Equals(volume.ToString(), StringComparison.OrdinalIgnoreCase) &&
                item.RelativePath.Equals(relative, StringComparison.OrdinalIgnoreCase));
            var selected = existing ?? new Destination(Guid.NewGuid(), volume.ToString(), relative,
                relative == "." ? "Disk root" : Path.GetFileName(Path.TrimEndingDirectorySeparator(fullPath)));
            var next = new Settings(selected.Id, existing is null ? [.. settings.Destinations, selected] : settings.Destinations);
            state.Write(SettingsFile, next);
            settings = next;
        }
    }

    public bool GroupsByDate(Guid destinationId)
    {
        lock (sync)
            return settings.Destinations.FirstOrDefault(item => item.Id == destinationId)?.GroupByDate ?? true;
    }

    public void ConfigureDateGrouping(Guid destinationId, bool groupByDate)
    {
        lock (sync)
        {
            if (destinationId != settings.Selected)
                throw new IOException("The selected backup destination changed.");

            var selected = settings.Destinations.Single(item => item.Id == destinationId);
            if ((selected.GroupByDate ?? true) == groupByDate)
                return;

            var next = settings with
            {
                Destinations = settings.Destinations
                    .Select(item => item.Id == destinationId ? item with { GroupByDate = groupByDate } : item)
                    .ToList()
            };
            state.Write(SettingsFile, next);
            settings = next;
        }
    }

    public (BackupStorage Storage, string? Root) Current()
    {
        Destination selected;
        lock (sync)
            selected = settings.Destinations.Single(item => item.Id == settings.Selected);
        foreach (var mount in MountPaths(selected.Volume))
        {
            var root = Path.GetFullPath(Path.Combine(mount, selected.RelativePath));
            try
            {
                // A volume mount point itself is a reparse point. The selected folder and its
                // descendants must remain on that volume, including after a drive letter changes.
                for (var node = root; !Path.TrimEndingDirectorySeparator(node).Equals(
                         Path.TrimEndingDirectorySeparator(mount), StringComparison.OrdinalIgnoreCase);)
                {
                    RejectReparse(node);
                    node = Path.GetDirectoryName(node) ?? throw new IOException("Invalid destination mount path.");
                }
                if (Directory.Exists(root) && GetDiskFreeSpaceEx(root, out var free, out var capacity, out _))
                    return (new BackupStorage(selected.Id, selected.Name, true, checked((long)capacity), checked((long)free)), root);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return (new BackupStorage(selected.Id, selected.Name, false, null, null), null);
    }

    public static string FilePath(string root, string relative)
    {
        var path = Path.GetFullPath(Path.Combine(root, relative));
        var boundary = Path.TrimEndingDirectorySeparator(root);
        var prefix = Path.EndsInDirectorySeparator(boundary) ? boundary : boundary + "\\";
        if (Path.IsPathRooted(relative) || !path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
            path.Equals(boundary, StringComparison.OrdinalIgnoreCase))
            throw new IOException("The backup path is outside the destination.");
        for (var node = path; !node.Equals(boundary, StringComparison.OrdinalIgnoreCase);)
        {
            RejectReparse(node);
            node = Path.GetDirectoryName(node) ?? throw new IOException("The backup path is outside the destination.");
        }
        return path;
    }

    private static void EnsureSafe(string path)
    {
        for (var node = new DirectoryInfo(path); node is not null; node = node.Parent)
            RejectReparse(node.FullName);
    }

    private static void RejectReparse(string path)
    {
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("The backup destination contains a junction or symbolic link.");
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
    }

    private static IEnumerable<string> MountPaths(string volume)
    {
        var paths = new char[512];
        if (!GetVolumePathNamesForVolumeName(volume, paths, paths.Length, out var required))
        {
            if (required <= paths.Length || required > 32768)
                return [];
            paths = new char[required];
            if (!GetVolumePathNamesForVolumeName(volume, paths, paths.Length, out _))
                return [];
        }
        return new string(paths).Split('\0', StringSplitOptions.RemoveEmptyEntries);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "GetVolumePathNameW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumePathName(string fileName, StringBuilder volumePath, int capacity);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "GetVolumeNameForVolumeMountPointW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeNameForVolumeMountPoint(string root, StringBuilder volume, int capacity);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "GetVolumePathNamesForVolumeNameW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumePathNamesForVolumeName(string volume, [Out] char[] paths, int capacity, out int length);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetDriveTypeW")]
    private static extern uint GetDriveType(string root);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "GetDiskFreeSpaceExW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDiskFreeSpaceEx(string directory, out ulong freeForUser, out ulong capacity, out ulong free);

    private sealed record Destination(Guid Id, string Volume, string RelativePath, string Name, bool? GroupByDate = null);
    private sealed record Settings(Guid Selected, List<Destination> Destinations);
}
