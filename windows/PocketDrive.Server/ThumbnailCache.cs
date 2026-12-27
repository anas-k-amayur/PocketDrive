using System.Runtime.Versioning;

namespace PocketDrive.Server;

[SupportedOSPlatform("windows")]
internal sealed class ThumbnailCache
{
    public const long DefaultBudgetBytes = 512L * 1024 * 1024;
    private readonly string root;
    private readonly long budgetBytes;
    private readonly object sync = new();

    public ThumbnailCache(LocalState state, long budgetBytes = DefaultBudgetBytes)
    {
        root = state.SubdirectoryPath("thumbnails");
        this.budgetBytes = budgetBytes;
    }

    public BackupThumbnail? TryGet(string sha256)
    {
        if (!IsValidDigest(sha256))
            return null;
        foreach (var (ext, contentType) in Formats)
        {
            var path = PathFor(sha256, ext);
            try
            {
                if (!File.Exists(path))
                    continue;
                LocalState.CheckReparsePoint(path);
                var bytes = File.ReadAllBytes(path);
                if (bytes.Length == 0)
                    continue;
                try { File.SetLastAccessTimeUtc(path, DateTime.UtcNow); } catch { }
                return new BackupThumbnail(bytes, contentType);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return null;
    }

    public bool Exists(string sha256)
    {
        if (!IsValidDigest(sha256))
            return false;
        return Formats.Any(format => File.Exists(PathFor(sha256, format.Extension)));
    }

    public void Delete(string sha256)
    {
        if (!IsValidDigest(sha256))
            return;
        lock (sync)
        {
            foreach (var (ext, _) in Formats)
            {
                var path = PathFor(sha256, ext);
                try
                {
                    if (File.Exists(path))
                        File.Delete(path);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    public string? Save(string sha256, BackupThumbnail thumbnail)
    {
        if (!IsValidDigest(sha256) || thumbnail.Bytes.Length is 0 or > 2 * 1024 * 1024)
            return null;
        var extension = thumbnail.ContentType switch
        {
            "image/jpeg" => ".jpg",
            "image/png" => ".png",
            "image/webp" => ".webp",
            _ => null
        };
        if (extension is null)
            return null;

        lock (sync)
        {
            var shard = sha256[..2];
            var shardDir = Path.Combine(root, shard);
            Directory.CreateDirectory(root);
            LocalState.CheckReparsePoint(root);
            Directory.CreateDirectory(shardDir);
            LocalState.CheckReparsePoint(shardDir);

            var target = PathFor(sha256, extension);
            var temp = Path.Combine(shardDir, Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    stream.Write(thumbnail.Bytes);
                    stream.Flush(flushToDisk: true);
                }
                File.Move(temp, target, overwrite: true);
            }
            finally
            {
                if (File.Exists(temp))
                    File.Delete(temp);
            }
            PruneIfNeeded();
            return Path.Combine(shard, sha256 + extension);
        }
    }

    public ThumbnailCacheStats GetStats()
    {
        if (!Directory.Exists(root))
            return new ThumbnailCacheStats(0, 0);
        var count = 0;
        long total = 0;
        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            if (file.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                continue;
            try
            {
                var info = new FileInfo(file);
                count++;
                total += info.Length;
            }
            catch (IOException) { }
        }
        return new ThumbnailCacheStats(count, total);
    }

    public void Clear()
    {
        lock (sync)
        {
            if (!Directory.Exists(root))
                return;
            foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            {
                try { File.Delete(file); } catch (IOException) { }
            }
        }
    }

    private void PruneIfNeeded()
    {
        if (!Directory.Exists(root))
            return;
        var files = new List<FileInfo>();
        long total = 0;
        foreach (var path in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            if (path.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                continue;
            try
            {
                var info = new FileInfo(path);
                files.Add(info);
                total += info.Length;
            }
            catch (IOException) { }
        }
        if (total <= budgetBytes)
            return;
        var targetBudget = budgetBytes * 85 / 100;
        foreach (var info in files.OrderBy(file => file.LastAccessTimeUtc))
        {
            if (total <= targetBudget)
                break;
            try
            {
                var length = info.Length;
                info.Delete();
                total -= length;
            }
            catch (IOException) { }
        }
    }

    private string PathFor(string sha256, string extension) => Path.Combine(root, sha256[..2], sha256 + extension);

    private static bool IsValidDigest(string sha256) =>
        sha256.Length == 64 && sha256.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static readonly (string Extension, string ContentType)[] Formats =
    [
        (".jpg", "image/jpeg"),
        (".png", "image/png"),
        (".webp", "image/webp")
    ];
}
