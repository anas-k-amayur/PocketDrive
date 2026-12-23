using System.Globalization;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Http;
using Microsoft.Net.Http.Headers;

namespace PocketDrive.Server;

public sealed record BackupHistoryItem(string Name, long Size, long VerifiedAt);
public sealed record BackupActivity(int ActiveTransfers, IReadOnlyList<BackupHistoryItem> Recent);
public sealed record BackupThumbnail(byte[] Bytes, string ContentType);

internal sealed record MediaSource(string Key, string Name, string RelativePath, string Album, string MimeType,
    long CapturedAt, long ModifiedAt, Guid DestinationId, Guid OperationId)
{
    public bool IsValid() => Field(Key, 240) && Field(Name, 255) && Field(RelativePath, 500, allowEmpty: true) &&
        Field(Album, 255) && Field(MimeType, 100) && DestinationId != Guid.Empty && OperationId != Guid.Empty &&
        CapturedAt is >= 0 and <= 253402300799999 && ModifiedAt is >= 0 and <= 253402300799999 &&
        (MimeType.StartsWith("image/", StringComparison.Ordinal) || MimeType.StartsWith("video/", StringComparison.Ordinal)) &&
        MimeType.AsSpan(6).Length > 0 && MimeType.AsSpan(6).ToString().All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '+' or '-');

    private static bool Field(string? value, int max, bool allowEmpty = false) =>
        value is not null && value.Length <= max && (allowEmpty || !string.IsNullOrWhiteSpace(value)) && !value.Any(char.IsControl);
}

internal sealed record MediaEntry(Guid Id, string Key, string Name, string RelativePath, string Album, string MimeType,
    long CapturedAt, long ModifiedAt, long Size, string Sha256, long VerifiedAt, string State, long BackedUpAt);

[SupportedOSPlatform("windows")]
internal sealed class MediaBackups
{
    private readonly LocalState state;
    private readonly object sync = new();
    private readonly SemaphoreSlim reconciliation = new(1);
    private readonly Dictionary<Guid, IndexedMedia> entries = new();
    private readonly Dictionary<(Guid Owner, Guid Destination, long Size, string Sha256), HashSet<Guid>> digests = new();
    private long revision;
    private long recentRevision = -1;
    private IReadOnlyList<BackupHistoryItem> recent = [];

    public MediaBackups(LocalState state, StorageDestination destinations)
    {
        this.state = state;
        Destinations = destinations;
        foreach (var file in state.List("*.media.json"))
        {
            var item = state.Read<IndexedMedia>(Path.GetFileName(file))!;
            if (item.Entry.BackedUpAt == 0)
                item = item with { Entry = item.Entry with { BackedUpAt = item.Entry.VerifiedAt } };
            entries.Add(item.Entry.Id, item);
            AddDigest(item);
            revision = Math.Max(item.Revision, revision);
        }
    }

    public StorageDestination Destinations { get; }

    public IReadOnlyList<BackupHistoryItem> Recent()
    {
        lock (sync)
        {
            if (recentRevision != revision)
            {
                recent = entries.Values.OrderByDescending(item => item.Entry.BackedUpAt).Take(10)
                    .Select(item => new BackupHistoryItem(item.Entry.Name, item.Entry.Size, item.Entry.BackedUpAt)).ToArray();
                recentRevision = revision;
            }
            return recent;
        }
    }

    public IResult History(Guid owner)
    {
        lock (sync)
            return Results.Ok(new
            {
                entries = entries.Values.Where(item => item.Owner == owner).OrderByDescending(item => item.Entry.BackedUpAt)
                    .Take(50).Select(item => item.Entry).ToArray()
            });
    }

    public IResult Status(Guid owner)
    {
        var (storage, _) = Destinations.Current();
        lock (sync)
        {
            var items = entries.Values.Where(item => item.Owner == owner && item.DestinationId == storage.Id).ToArray();
            return Results.Ok(new
            {
                destinationId = storage.Id, storage.Available,
                verified = items.Count(item => item.Entry.State == "verified"),
                missing = items.Count(item => item.Entry.State == "missing"),
                lastBackupAt = items.Select(item => (long?)item.Entry.BackedUpAt).Max()
            });
        }
    }

    public async Task<IResult> Manifest(Guid owner, long after, int limit, bool includeMissing, bool reconcile,
        CancellationToken cancellationToken)
    {
        if (after < 0 || limit is < 1 or > 1000)
            return Problem(400, "Use a nonnegative revision and a page size between 1 and 1000.");

        var (storage, root) = Destinations.Current();
        var available = root is not null && (!reconcile || await Reconcile(owner, storage.Id, root, cancellationToken));
        if (!available)
            return Results.Ok(new { destinationId = storage.Id, available = false, nextRevision = after, hasMore = false, entries = Array.Empty<MediaEntry>() });

        lock (sync)
        {
            var page = entries.Values.Where(item => item.Owner == owner && item.DestinationId == storage.Id &&
                    item.Revision > after && (includeMissing || item.Entry.State == "verified"))
                .OrderBy(item => item.Revision).Take(limit + 1).ToArray();
            var result = page.Take(limit).ToArray();
            return Results.Ok(new
            {
                destinationId = storage.Id, available = true,
                nextRevision = result.Length > 0 ? result[^1].Revision : after, hasMore = page.Length > limit,
                entries = result.Select(item => item.Entry).ToArray()
            });
        }
    }

    public async Task<string?> FindDuplicate(Guid owner, Guid destinationId, string root, long size, string sha256,
        CancellationToken cancellationToken)
    {
        IndexedMedia[] candidates;
        lock (sync)
            candidates = digests.TryGetValue((owner, destinationId, size, sha256), out var matches)
                ? matches.Select(id => entries[id]).Where(item => item.Entry.State == "verified").ToArray() : [];
        foreach (var item in candidates)
        {
            if (await CheckFile(root, item, rehash: true, cancellationToken) is not null)
                return item.FilePath;
        }
        return null;
    }

    public BackupHistoryItem? Record(Guid owner, Guid id, MediaSource source, string path, long size, string sha256,
        string root)
    {
        var file = new FileInfo(StorageDestination.FilePath(root, path));
        if (file.Length != size)
            throw new IOException("The verified backup file has changed size.");
        lock (sync)
        {
            if (entries.ContainsKey(id))
                return null;
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var record = new MediaEntry(id, source.Key, source.Name, source.RelativePath, source.Album, source.MimeType,
                source.CapturedAt, source.ModifiedAt, size, sha256, now, "verified", now);
            var indexed = new IndexedMedia(owner, source.DestinationId, record, path, file.LastWriteTimeUtc.Ticks, ++revision);
            Persist(indexed);
            AddDigest(indexed);
            return new BackupHistoryItem(source.Name, size, now);
        }
    }

    public async Task<IResult> Verify(Guid owner, Guid id, Guid destinationId, CancellationToken cancellationToken)
    {
        var (storage, root) = Destinations.Current();
        if (root is null || storage.Id != destinationId)
            return Problem(503, "The backup destination is unavailable.");
        var item = Find(owner, id, destinationId);
        if (item is null)
            return Problem(404, "Backup media was not found.");
        try
        {
            var stamp = await CheckFile(root, item, rehash: true, cancellationToken);
            if (!StillMounted(destinationId, root))
                return Problem(503, "The backup destination is unavailable.");
            var updated = Update(item, stamp, verifiedNow: true);
            return stamp is not null && updated.Entry.State == "verified" ? Results.Ok(updated.Entry)
                : Problem(409, "The backup file is missing or its integrity check failed.");
        }
        catch (IOException) { return Problem(503, "The backup file could not be read."); }
        catch (UnauthorizedAccessException) { return Problem(503, "The backup file could not be read."); }
    }

    public IResult Download(Guid owner, Guid id, bool attachment)
    {
        var (storage, root) = Destinations.Current();
        if (root is null)
            return Problem(503, "The backup destination is unavailable.");
        var item = Find(owner, id, storage.Id);
        if (item?.Entry.State != "verified")
            return Problem(404, "Verified backup media was not found.");
        try
        {
            var path = ReadablePath(root, item);
            if (path is null)
                return Problem(409, "The backup file needs to be verified again.");
            var stream = Open(path);
            return Results.File(stream, item.Entry.MimeType, attachment ? item.Entry.Name : null,
                enableRangeProcessing: true, entityTag: new EntityTagHeaderValue($"\"{item.Entry.Sha256}\""));
        }
        catch (IOException) { return Problem(503, "The backup file could not be read."); }
        catch (UnauthorizedAccessException) { return Problem(503, "The backup file could not be read."); }
    }

    public async Task<IResult> Thumbnail(Guid owner, Guid id, Func<string, CancellationToken, Task<BackupThumbnail?>>? provider,
        CancellationToken cancellationToken)
    {
        var (storage, root) = Destinations.Current();
        if (root is null)
            return Problem(503, "The backup destination is unavailable.");
        var item = Find(owner, id, storage.Id);
        if (item?.Entry.State != "verified" || provider is null)
            return Problem(404, "No thumbnail is available for this media.");
        try
        {
            var path = ReadablePath(root, item);
            if (path is null)
                return Problem(409, "The backup file needs to be verified again.");
            var thumbnail = await provider(path, cancellationToken);
            return thumbnail is null ? Problem(404, "No thumbnail is available for this media.") :
                Results.File(thumbnail.Bytes, thumbnail.ContentType,
                    entityTag: new EntityTagHeaderValue($"\"{item.Entry.Sha256}-thumbnail\""));
        }
        catch (IOException) { return Problem(503, "The backup file could not be read."); }
        catch (UnauthorizedAccessException) { return Problem(503, "The backup file could not be read."); }
    }

    private async Task<bool> Reconcile(Guid owner, Guid destinationId, string root, CancellationToken cancellationToken)
    {
        await reconciliation.WaitAsync(cancellationToken);
        try
        {
            IndexedMedia[] items;
            lock (sync)
                items = entries.Values.Where(item => item.Owner == owner && item.DestinationId == destinationId).ToArray();
            var changes = new List<(IndexedMedia Item, long? Stamp)>();
            // Shared files are examined once even when multiple media records refer to them.
            var observed = new Dictionary<(string Path, long Size, string Digest, long Stamp, bool Rehash), long?>();
            foreach (var item in items)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var rehash = item.Entry.State != "verified";
                var key = (item.FilePath, item.Entry.Size, item.Entry.Sha256, item.WriteStamp, rehash);
                if (!observed.TryGetValue(key, out var stamp))
                {
                    stamp = await CheckFile(root, item, rehash, cancellationToken);
                    observed.Add(key, stamp);
                }
                if (stamp is null ? item.Entry.State != "missing" :
                    item.Entry.State != "verified" || item.WriteStamp != stamp.Value)
                    changes.Add((item, stamp));
            }
            if (!StillMounted(destinationId, root))
                return false;
            foreach (var (item, stamp) in changes)
                Update(item, stamp, verifiedNow: false);
            return true;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
        finally { reconciliation.Release(); }
    }

    private bool StillMounted(Guid destinationId, string root)
    {
        var (storage, active) = Destinations.Current();
        return storage.Id == destinationId && active != null && root.Equals(active, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<long?> CheckFile(string root, IndexedMedia item, bool rehash, CancellationToken cancellationToken)
    {
        try
        {
            var path = StorageDestination.FilePath(root, item.FilePath);
            if ((File.GetAttributes(path) & FileAttributes.Directory) != 0)
                return null;
            var file = new FileInfo(path);
            if (file.Length != item.Entry.Size)
                return null;
            var stamp = file.LastWriteTimeUtc.Ticks;
            if (!rehash && stamp == item.WriteStamp)
                return stamp;
            await using var stream = Open(path);
            var digest = await SHA256.HashDataAsync(stream, cancellationToken);
            return Convert.ToHexStringLower(digest) == item.Entry.Sha256 ? stamp : null;
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private IndexedMedia? Find(Guid owner, Guid id, Guid destinationId)
    {
        lock (sync)
            return entries.TryGetValue(id, out var item) && item.Owner == owner && item.DestinationId == destinationId ? item : null;
    }

    private IndexedMedia Update(IndexedMedia previous, long? stamp, bool verifiedNow)
    {
        lock (sync)
        {
            var item = entries[previous.Entry.Id];
            if (item.Revision != previous.Revision)
                return item;
            var record = item.Entry with { State = stamp is null ? "missing" : "verified" };
            if (verifiedNow && stamp is not null)
                record = record with { VerifiedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() };
            if (record == item.Entry && (stamp is null || stamp.Value == item.WriteStamp))
                return item;
            var updated = item with { Entry = record, WriteStamp = stamp ?? item.WriteStamp, Revision = ++revision };
            Persist(updated);
            return updated;
        }
    }

    private void AddDigest(IndexedMedia item)
    {
        var key = (item.Owner, item.DestinationId, item.Entry.Size, item.Entry.Sha256);
        if (!digests.TryGetValue(key, out var matches))
            digests.Add(key, matches = []);
        matches.Add(item.Entry.Id);
    }

    private void Persist(IndexedMedia item)
    {
        state.Write(item.Entry.Id.ToString("N") + ".media.json", item);
        entries[item.Entry.Id] = item;
    }

    public static string PlanPath(string root, Guid owner, Guid id, MediaSource source, bool groupByDate)
    {
        var parent = Path.Combine("PocketDrive", "Backups", "Device_" + owner.ToString("N")[..12],
            SafeName(source.Album));
        if (groupByDate)
        {
            var stamp = DateTimeOffset.FromUnixTimeMilliseconds(source.CapturedAt > 0 ? source.CapturedAt : source.ModifiedAt);
            parent = Path.Combine(parent, stamp.ToString("yyyy", CultureInfo.InvariantCulture),
                stamp.ToString("MM", CultureInfo.InvariantCulture));
        }
        var name = SafeName(source.Name);
        var path = Path.Combine(parent, name);
        var destination = StorageDestination.FilePath(root, path);
        if (!Path.Exists(destination))
            return path;
        return Path.Combine(parent, Path.GetFileNameWithoutExtension(name) + " (" + id.ToString("N") + ")" + Path.GetExtension(name));
    }

    private static string SafeName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var clean = string.Concat(name.EnumerateRunes().Take(100).Select(rune =>
            rune.IsBmp && invalid.Contains((char)rune.Value) ? "_" : rune.ToString())).Trim(' ', '.');
        var stem = clean.Split('.')[0].TrimEnd().ToUpperInvariant();
        if (stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
            stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) && "0123456789¹²³".Contains(stem[3]))
            clean = "_" + clean;
        return clean.Length == 0 ? "Media" : clean;
    }

    private static FileStream Open(string path) => new(path, FileMode.Open, FileAccess.Read, FileShare.Read,
        128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);

    private static string? ReadablePath(string root, IndexedMedia item)
    {
        var file = new FileInfo(StorageDestination.FilePath(root, item.FilePath));
        return file.Exists && file.Length == item.Entry.Size && file.LastWriteTimeUtc.Ticks == item.WriteStamp
            ? file.FullName : null;
    }

    private static IResult Problem(int code, string message) => Results.Problem(statusCode: code, title: message);

    private sealed record IndexedMedia(Guid Owner, Guid DestinationId, MediaEntry Entry, string FilePath, long WriteStamp, long Revision);
}
