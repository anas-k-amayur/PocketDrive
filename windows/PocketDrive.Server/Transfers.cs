using System.Buffers;
using System.Collections.Concurrent;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Http;
using Microsoft.Net.Http.Headers;

namespace PocketDrive.Server;

[SupportedOSPlatform("windows")]
internal sealed class Transfers(LocalState state, MediaBackups media)
{
    public const int ChunkSize = 4 * 1024 * 1024;
    public const long MaxSize = 16L * 1024 * 1024 * 1024;
    private const long ReservedSpace = 256L * 1024 * 1024;
    private readonly object creation = new();
    private readonly object finalization = new();
    private readonly SemaphoreSlim[] gates = Enumerable.Range(0, 32).Select(_ => new SemaphoreSlim(1)).ToArray();
    private readonly ConcurrentDictionary<Guid, long> activity = new();

    public event Action<BackupHistoryItem>? BackupFinished;

    public int ActiveCount
    {
        get
        {
            foreach (var item in activity)
                if (item.Value != long.MaxValue && Environment.TickCount64 - item.Value > 30_000)
                    activity.TryRemove(item);
            return activity.Count;
        }
    }

    public async Task<IResult> Create(Guid owner, long size, string? sha256, MediaSource? source,
        CancellationToken cancellationToken)
    {
        if (size < 0 || source is null && size > MaxSize || !Pairing.TryDecode(sha256, 32, out var digest))
            return Error(400, "Specify a valid size and a 64-character SHA-256 digest.");
        var hash = Convert.ToHexStringLower(digest);
        if (source is not null)
            return source.IsValid() ? await CreateMedia(owner, size, hash, source, cancellationToken) :
                Error(400, "The media metadata is invalid.");

        lock (creation)
        {
            if (state.List("*.transfer.json").Take(128).Count() >= 128)
                return Error(409, "The Phase 0 directory has reached its 128-transfer limit.");
            if (!HasSpace(size))
                return Error(507, "The test destination cannot fit the file while keeping 256 MiB free.");

            var job = new Job(Guid.NewGuid(), owner, size, hash, 0, "uploading");
            Save(job);
            return Results.Created($"/api/v1/transfers/{job.Id}", Status(job));
        }
    }

    private async Task<IResult> CreateMedia(Guid owner, long size, string sha256, MediaSource source,
        CancellationToken cancellationToken)
    {
        var id = source.OperationId;
        var gate = Gate(id);
        await gate.WaitAsync(cancellationToken);
        try
        {
            var (storage, root) = media.Destinations.Current();
            if (root is null || storage.Id != source.DestinationId)
                return Error(503, "The selected backup destination is unavailable.");
            if (Read(id) is { } existing)
            {
                if (existing.Owner != owner || existing.Size != size || existing.Sha256 != sha256 || existing.Source != source)
                    return Error(409, "This operation identifier is already in use.");
                if (existing.State == "verified")
                    lock (finalization)
                        existing = Finalize(existing, root);
                return Results.Created($"/api/v1/transfers/{id}", Status(existing));
            }

            var job = new Job(id, owner, size, sha256, 0, "uploading", source,
                GroupByDate: media.Destinations.GroupsByDate(storage.Id));
            activity[id] = long.MaxValue;
            var duplicate = await media.FindDuplicate(owner, storage.Id, root, size, sha256, cancellationToken);
            if (duplicate is not null)
            {
                job = job with { ReceivedBytes = size, State = "verified", FinalPath = duplicate, Reused = true };
                Save(job);
                lock (finalization)
                    job = Finalize(job, root);
            }
            else
            {
                if (!HasMediaSpace(storage, size))
                    return Error(507, "The backup destination cannot fit this file.");
                Save(job);
            }
            return Results.Created($"/api/v1/transfers/{id}", Status(job));
        }
        catch (IOException) { return Error(503, "The backup destination could not start this transfer."); }
        catch (UnauthorizedAccessException) { return Error(503, "The backup destination could not start this transfer."); }
        finally
        {
            activity.TryUpdate(id, Environment.TickCount64, long.MaxValue);
            gate.Release();
        }
    }

    public Task<IResult> Get(Guid owner, Guid id, CancellationToken cancellationToken)
        => WithJob(owner, id, (job, _) => Task.FromResult(Results.Ok(Status(job))), cancellationToken);

    public Task<IResult> Put(Guid owner, Guid id, long index, HttpRequest request, CancellationToken cancellationToken)
        => WithJob(owner, id, async (job, root) =>
        {
            if (job.State != "uploading" || job.ReceivedBytes == job.Size || index != job.ReceivedBytes / ChunkSize)
                return Error(409, "Read transfer status and send the next uncommitted chunk.");

            var count = (int)Math.Min(ChunkSize, job.Size - job.ReceivedBytes);
            if (request.ContentLength != count)
                return Error(400, $"The next chunk needs a Content-Length of {count}.");
            if (root is null ? !HasSpace(count) : !HasMediaSpace(media.Destinations.Current().Storage, count))
                return Error(507, "The destination is low on disk space.");

            await using var output = OpenPartial(job, root, FileMode.OpenOrCreate);
            if (output.Length < job.ReceivedBytes)
                throw new IOException("The committed test data is missing.");
            output.SetLength(job.ReceivedBytes);
            output.Position = job.ReceivedBytes;
            var buffer = ArrayPool<byte>.Shared.Rent(128 * 1024);
            try
            {
                var remaining = count;
                while (remaining > 0)
                {
                    var read = await request.Body.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, remaining)), cancellationToken);
                    if (read == 0)
                        return Error(400, "The request ended before the whole chunk arrived.");
                    await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                    remaining -= read;
                }

                output.Flush(flushToDisk: true);
                job = job with { ReceivedBytes = job.ReceivedBytes + count };
                Save(job);
                return Results.Ok(Status(job));
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
            }
        }, cancellationToken, writing: true);

    public Task<IResult> Complete(Guid owner, Guid id, CancellationToken cancellationToken)
        => WithJob(owner, id, async (job, root) =>
        {
            if (job.State == "complete")
                return Results.Ok(Status(job));
            if (job.State != "uploading" || job.ReceivedBytes != job.Size)
                return Error(409, "Only uploads with all chunks committed can be completed.");

            await using (var input = OpenPartial(job, root, FileMode.OpenOrCreate))
            {
                if (input.Length != job.Size)
                    throw new IOException("The committed test data has the wrong size.");
                var digest = await SHA256.HashDataAsync(input, cancellationToken);
                if (!Convert.ToHexStringLower(digest).Equals(job.Sha256, StringComparison.Ordinal))
                    return Error(422, "File integrity verification failed. Cancel this transfer and retry from the source.");
            }

            lock (finalization)
            {
                var finalPath = job.Source is { } source
                    ? MediaBackups.PlanPath(root!, owner, id, source, job.GroupByDate ?? true)
                    : null;
                job = job with { State = "verified", FinalPath = finalPath };
                Save(job);
                return Results.Ok(Status(Finalize(job, root)));
            }
        }, cancellationToken, writing: true);

    public Task<IResult> Download(Guid owner, Guid id, CancellationToken cancellationToken)
        => WithJob(owner, id, (job, _) =>
        {
            if (job.State != "complete")
                return Task.FromResult(Error(409, "The file has not been verified and completed."));
            if (job.Source is not null)
                return Task.FromResult(media.Download(owner, id, attachment: true));

            var stream = new FileStream(state.PathFor(job.Id.ToString("N") + ".bin"), FileMode.Open, FileAccess.Read,
                FileShare.Read, 128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            return Task.FromResult(Results.File(stream, "application/octet-stream",
                fileDownloadName: job.Id.ToString("N") + ".bin", enableRangeProcessing: true,
                entityTag: new EntityTagHeaderValue($"\"{job.Sha256}\"")));
        }, cancellationToken);

    public Task<IResult> Cancel(Guid owner, Guid id, CancellationToken cancellationToken)
        => WithJob(owner, id, (job, root) =>
        {
            if (job.State == "complete")
                return Task.FromResult(Error(409, "The file is already verified and completed."));
            job = job with { State = "canceled" };
            Save(job);
            var part = PartialPath(job, root);
            if (File.Exists(part))
                File.Delete(part);
            activity.TryRemove(id, out _);
            return Task.FromResult(Results.Ok(Status(job)));
        }, cancellationToken);

    private async Task<IResult> WithJob(Guid owner, Guid id, Func<Job, string?, Task<IResult>> action,
        CancellationToken cancellationToken, bool writing = false)
    {
        var gate = Gate(id);
        await gate.WaitAsync(cancellationToken);
        var isMedia = false;
        try
        {
            var job = Read(id);
            if (job is null || job.Owner != owner)
                return Error(404, "The test transfer does not exist.");
            string? root = null;
            if (job.Source is { } source)
            {
                isMedia = true;
                var destination = media.Destinations.Current();
                if (destination.Storage.Id != source.DestinationId || destination.Root is null)
                    return Error(503, "The selected backup destination is unavailable.");
                root = destination.Root;
                if (writing && job.State is "uploading" or "verified")
                    activity[id] = long.MaxValue;
            }
            if (job.State == "verified")
                lock (finalization)
                    job = Finalize(job, root);
            return await action(job, root);
        }
        catch (IOException) when (isMedia)
        {
            return Error(503, "The backup destination could not complete the transfer.");
        }
        catch (UnauthorizedAccessException) when (isMedia)
        {
            return Error(503, "The backup destination could not complete the transfer.");
        }
        finally
        {
            if (writing)
                activity.TryUpdate(id, Environment.TickCount64, long.MaxValue);
            gate.Release();
        }
    }

    private Job Finalize(Job job, string? root)
    {
        var partialPath = PartialPath(job, root);
        var finalPath = root is null ? state.PathFor(job.Id.ToString("N") + ".bin") : StorageDestination.FilePath(root, job.FinalPath!);
        if (!job.Reused && File.Exists(partialPath))
        {
            if (root is not null)
            {
                if (Path.Exists(finalPath))
                {
                    job = job with { FinalPath = MediaBackups.PlanPath(root, job.Owner, job.Id, job.Source!, job.GroupByDate ?? true) };
                    finalPath = StorageDestination.FilePath(root, job.FinalPath);
                    Save(job);
                }
                Directory.CreateDirectory(Path.GetDirectoryName(finalPath)!);
                SetFileTimes(partialPath, job.Source!);
            }
            File.Move(partialPath, finalPath);
        }
        else if (root is not null && !job.Reused)
        {
            // Recover an interrupted metadata commit after an atomic rename.
            using var file = File.OpenRead(finalPath);
            if (Convert.ToHexStringLower(SHA256.HashData(file)) != job.Sha256)
                throw new IOException("The finalized backup file does not match the verified upload.");
        }
        if (new FileInfo(finalPath).Length != job.Size)
            throw new IOException("The verified test data has the wrong size.");
        var finished = job.Source is null ? null : media.Record(job.Owner, job.Id, job.Source, job.FinalPath!, job.Size,
            job.Sha256, root!);
        var completed = job with { State = "complete" };
        Save(completed);
        activity.TryRemove(job.Id, out _);
        if (finished is not null)
            BackupFinished?.Invoke(finished);
        return completed;
    }

    private bool HasSpace(long bytes)
    {
        var drive = new DriveInfo(Path.GetPathRoot(state.DirectoryPath)!);
        return drive.AvailableFreeSpace >= ReservedSpace + bytes;
    }

    private static bool HasMediaSpace(BackupStorage storage, long bytes) =>
        storage is { Available: true, FreeBytes: long free } && free >= ReservedSpace && bytes <= free - ReservedSpace;

    private FileStream OpenPartial(Job job, string? root, FileMode mode)
    {
        var path = PartialPath(job, root);
        if (root is not null)
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        return new FileStream(path, mode, FileAccess.ReadWrite, FileShare.None, 128 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
    }

    private string PartialPath(Job job, string? root) => root is null ? state.PathFor(job.Id.ToString("N") + ".part") :
        StorageDestination.FilePath(root, Path.Combine("PocketDrive", "Metadata", "Uploads", job.Id.ToString("N") + ".part"));

    private static void SetFileTimes(string path, MediaSource source)
    {
        const long earliestPortableTime = 315532800000;
        if (source.CapturedAt >= earliestPortableTime)
            File.SetCreationTimeUtc(path, DateTimeOffset.FromUnixTimeMilliseconds(source.CapturedAt).UtcDateTime);
        if (source.ModifiedAt >= earliestPortableTime)
            File.SetLastWriteTimeUtc(path, DateTimeOffset.FromUnixTimeMilliseconds(source.ModifiedAt).UtcDateTime);
    }

    private static string MetadataName(Guid id) => id.ToString("N") + ".transfer.json";
    private SemaphoreSlim Gate(Guid id) => gates[(uint)id.GetHashCode() % (uint)gates.Length];
    private static string MediaJobName(Guid id) => id.ToString("N") + ".media-transfer.json";
    private Job? Read(Guid id) => state.Read<Job>(MediaJobName(id)) ?? state.Read<Job>(MetadataName(id));
    private void Save(Job job) => state.Write(job.Source is null ? MetadataName(job.Id) : MediaJobName(job.Id), job);
    private static TransferStatus Status(Job job) => new(job.Id, job.Size, job.Sha256, ChunkSize, job.ReceivedBytes, job.State,
        job.Source?.DestinationId);
    private static IResult Error(int code, string title) => Results.Problem(statusCode: code, title: title);

    private sealed record Job(Guid Id, Guid Owner, long Size, string Sha256, long ReceivedBytes, string State,
        MediaSource? Source = null, string? FinalPath = null, bool Reused = false, bool? GroupByDate = null);
}

internal sealed record TransferStatus(Guid Id, long Size, string Sha256, int ChunkSize, long ReceivedBytes, string State, Guid? DestinationId);
