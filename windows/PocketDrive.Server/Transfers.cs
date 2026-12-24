using System.Buffers;
using System.Collections.Concurrent;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Net.Http.Headers;

namespace PocketDrive.Server;

[SupportedOSPlatform("windows")]
internal sealed class Transfers(LocalState state, LocalDatabase db, MediaBackups media)
{
    public const int ChunkSize = 4 * 1024 * 1024;
    public const long MaxSize = 16L * 1024 * 1024 * 1024;
    private const long ReservedSpace = 256L * 1024 * 1024;
    private readonly object creation = new();
    private readonly object finalization = new();
    private readonly SemaphoreSlim[] gates = Enumerable.Range(0, 32).Select(_ => new SemaphoreSlim(1)).ToArray();
    private readonly ConcurrentDictionary<Guid, long> activity = new();

    public event Action<BackupHistoryItem>? BackupFinished;
    public Action<Guid, string, string>? MediaFinalizedForThumbnail;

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

    public async Task<IResult> Create(AuthenticatedDevice auth, long size, string? sha256, MediaSource? source,
        CancellationToken cancellationToken)
    {
        if (size < 0 || source is null && size > MaxSize || !Pairing.TryDecode(sha256, 32, out var digest))
            return Error(400, "Specify a valid size and a 64-character SHA-256 digest.");
        var hash = Convert.ToHexStringLower(digest);
        if (source is not null)
            return source.IsValid() ? await CreateMedia(auth, size, hash, source, cancellationToken) :
                Error(400, "The media metadata is invalid.");

        lock (creation)
        {
            var diagCount = db.Read(conn =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT COUNT(*) FROM transfer_jobs WHERE source_json IS NULL;";
                return Convert.ToInt32(cmd.ExecuteScalar());
            });
            if (diagCount >= 128)
                return Error(409, "The Phase 0 directory has reached its 128-transfer limit.");
            if (!HasSpace(size))
                return Error(507, "The test destination cannot fit the file while keeping 256 MiB free.");

            var job = new Job(Guid.NewGuid(), auth.DeviceId, null, null, size, hash, 0, "uploading");
            Save(job);
            return Results.Created($"/api/v1/transfers/{job.Id}", Status(job));
        }
    }

    private async Task<IResult> CreateMedia(AuthenticatedDevice auth, long size, string sha256, MediaSource source,
        CancellationToken cancellationToken)
    {
        var id = source.OperationId;
        var gate = Gate(id);
        await gate.WaitAsync(cancellationToken);
        try
        {
            var (storage, root) = media.Destinations.Current();
            if (root is null)
                return Error(503, "The selected backup destination is unavailable.");
            if (storage.Id != source.DestinationId)
                return Error(409, "The active backup destination changed.");

            if (Read(id) is { } existing)
            {
                if (existing.Owner != auth.DeviceId || existing.Size != size || existing.Sha256 != sha256 || existing.Source != source)
                    return Error(409, "This operation identifier is already in use.");
                if (existing.State == "verified")
                    lock (finalization)
                        existing = Finalize(existing, root);
                return Results.Created($"/api/v1/transfers/{id}", Status(existing));
            }

            var folderId = auth.ActiveFolderId;
            var groupByDate = media.Folders.ResolveEffectiveDateGrouping(folderId, storage.Id);
            var job = new Job(id, auth.DeviceId, folderId, storage.Id, size, sha256, 0, "uploading", source,
                GroupByDate: groupByDate);
            activity[id] = long.MaxValue;
            var duplicate = await media.FindDuplicate(folderId, storage.Id, root, size, sha256, cancellationToken);
            if (duplicate is not null)
            {
                job = job with
                {
                    ReceivedBytes = size,
                    State = "verified",
                    FinalPath = duplicate.Value.FilePath,
                    Reused = true,
                    SharedFromReplicaId = duplicate.Value.PrimaryReplicaId
                };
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

    public Task<IResult> Get(AuthenticatedDevice auth, Guid id, CancellationToken cancellationToken)
        => WithJob(auth, id, (job, _) => Task.FromResult(Results.Ok(Status(job))), cancellationToken);

    public Task<IResult> Put(AuthenticatedDevice auth, Guid id, long index, HttpRequest request, CancellationToken cancellationToken)
        => WithJob(auth, id, async (job, root) =>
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

    public Task<IResult> Complete(AuthenticatedDevice auth, Guid id, CancellationToken cancellationToken)
        => WithJob(auth, id, async (job, root) =>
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
                string? finalPath = null;
                if (job.Source is { } source)
                {
                    var folderId = job.FolderId ?? auth.ActiveFolderId;
                    var folder = media.Folders.GetFolder(folderId)
                        ?? throw new IOException("Target folder was not found.");
                    finalPath = MediaBackups.PlanPath(root!, folder.DiskFolderName, id, source, job.GroupByDate ?? true);
                }
                job = job with { State = "verified", FinalPath = finalPath };
                Save(job);
                return Results.Ok(Status(Finalize(job, root)));
            }
        }, cancellationToken, writing: true);

    public Task<IResult> Download(AuthenticatedDevice auth, Guid id, CancellationToken cancellationToken)
        => WithJob(auth, id, (job, _) =>
        {
            if (job.State != "complete")
                return Task.FromResult(Error(409, "The file has not been verified and completed."));
            if (job.Source is not null)
                return Task.FromResult(media.Download(job.FolderId ?? auth.ActiveFolderId, id, attachment: true));

            var stream = new FileStream(state.PathFor(job.Id.ToString("N") + ".bin"), FileMode.Open, FileAccess.Read,
                FileShare.Read, 128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            return Task.FromResult(Results.File(stream, "application/octet-stream",
                fileDownloadName: job.Id.ToString("N") + ".bin", enableRangeProcessing: true,
                entityTag: new EntityTagHeaderValue($"\"{job.Sha256}\"")));
        }, cancellationToken);

    public Task<IResult> Cancel(AuthenticatedDevice auth, Guid id, CancellationToken cancellationToken)
        => WithJob(auth, id, (job, root) =>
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

    private async Task<IResult> WithJob(AuthenticatedDevice auth, Guid id, Func<Job, string?, Task<IResult>> action,
        CancellationToken cancellationToken, bool writing = false)
    {
        var gate = Gate(id);
        await gate.WaitAsync(cancellationToken);
        var isMedia = false;
        try
        {
            var job = Read(id);
            if (job is null || job.Owner != auth.DeviceId)
                return Error(404, "The test transfer does not exist.");
            string? root = null;
            if (job.Source is { } source)
            {
                isMedia = true;
                var destination = media.Destinations.Current();
                if (destination.Root is null)
                    return Error(503, "The selected backup destination is unavailable.");
                if (destination.Storage.Id != source.DestinationId)
                    return Error(409, "The active backup destination changed.");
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
        var switchGate = media.Destinations.SwitchGate;
        switchGate.EnterReadLock();
        try
        {
            if (job.Source is { } src)
            {
                var (storage, activeRoot) = media.Destinations.Current();
                if (activeRoot is null || storage.Id != src.DestinationId ||
                    root is null || !activeRoot.Equals(root, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("The selected backup destination changed or disconnected.");
            }

            var partialPath = PartialPath(job, root);
            var finalPath = root is null ? state.PathFor(job.Id.ToString("N") + ".bin") : StorageDestination.FilePath(root, job.FinalPath!);
            if (!job.Reused && File.Exists(partialPath))
            {
                if (root is not null)
                {
                    if (Path.Exists(finalPath))
                    {
                        var folderId = job.FolderId ?? job.Owner;
                        var folder = media.Folders.GetFolder(folderId)
                            ?? throw new IOException("Target folder was not found.");
                        job = job with { FinalPath = MediaBackups.PlanPath(root, folder.DiskFolderName, job.Id, job.Source!, job.GroupByDate ?? true) };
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

            BackupHistoryItem? finished = null;
            if (job.Source is not null)
            {
                var folderId = job.FolderId ?? job.Owner;
                finished = media.Record(job.Owner, folderId, job.Id, job.Source, job.FinalPath!, job.Size,
                    job.Sha256, root!, job.SharedFromReplicaId);
            }
            var completed = job with { State = "complete" };
            Save(completed);
            activity.TryRemove(job.Id, out _);
            if (finished is not null)
            {
                BackupFinished?.Invoke(finished);
                if (root is not null && job.FinalPath is not null)
                    MediaFinalizedForThumbnail?.Invoke(job.Id, finalPath, job.Sha256);
            }
            return completed;
        }
        finally
        {
            switchGate.ExitReadLock();
        }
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

    private SemaphoreSlim Gate(Guid id) => gates[(uint)id.GetHashCode() % (uint)gates.Length];

    private Job? Read(Guid id) => db.Read(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT job_id, owner_device_id, folder_id, location_id, size, sha256, received_bytes,
                   state, source_json, final_path, reused, group_by_date, shared_from_replica_id
            FROM transfer_jobs
            WHERE job_id = $id;
            """;
        cmd.Parameters.AddWithValue("$id", id.ToString("D"));
        using var reader = cmd.ExecuteReader();
        if (!reader.Read())
            return null;
        var sourceJson = LocalDatabase.ReadNullableString(reader, 8);
        var source = sourceJson is null ? null : JsonSerializer.Deserialize<MediaSource>(sourceJson);
        return new Job(
            LocalDatabase.ReadGuid(reader, 0),
            LocalDatabase.ReadGuid(reader, 1),
            LocalDatabase.ReadNullableGuid(reader, 2),
            LocalDatabase.ReadNullableGuid(reader, 3),
            reader.GetInt64(4),
            reader.GetString(5),
            reader.GetInt64(6),
            reader.GetString(7),
            source,
            LocalDatabase.ReadNullableString(reader, 9),
            reader.GetInt64(10) != 0,
            LocalDatabase.ReadNullableBool(reader, 11),
            LocalDatabase.ReadNullableGuid(reader, 12));
    });

    private void Save(Job job)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var sourceJson = job.Source is null ? null : JsonSerializer.Serialize(job.Source);
        db.Write((conn, tx) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO transfer_jobs(job_id, owner_device_id, folder_id, location_id, size, sha256,
                    received_bytes, state, source_json, final_path, reused, group_by_date, shared_from_replica_id, updated_at)
                VALUES ($id, $owner, $folder, $loc, $size, $sha, $recv, $state, $src, $final, $reused, $group, $shared, $now)
                ON CONFLICT(job_id) DO UPDATE SET
                    folder_id = excluded.folder_id,
                    location_id = excluded.location_id,
                    received_bytes = excluded.received_bytes,
                    state = excluded.state,
                    final_path = excluded.final_path,
                    reused = excluded.reused,
                    group_by_date = excluded.group_by_date,
                    shared_from_replica_id = excluded.shared_from_replica_id,
                    updated_at = excluded.updated_at;
                """;
            cmd.Parameters.AddWithValue("$id", job.Id.ToString("D"));
            cmd.Parameters.AddWithValue("$owner", job.Owner.ToString("D"));
            cmd.Parameters.AddWithValue("$folder", LocalDatabase.DbValue(job.FolderId?.ToString("D")));
            cmd.Parameters.AddWithValue("$loc", LocalDatabase.DbValue(job.LocationId?.ToString("D")));
            cmd.Parameters.AddWithValue("$size", job.Size);
            cmd.Parameters.AddWithValue("$sha", job.Sha256);
            cmd.Parameters.AddWithValue("$recv", job.ReceivedBytes);
            cmd.Parameters.AddWithValue("$state", job.State);
            cmd.Parameters.AddWithValue("$src", LocalDatabase.DbValue(sourceJson));
            cmd.Parameters.AddWithValue("$final", LocalDatabase.DbValue(job.FinalPath));
            cmd.Parameters.AddWithValue("$reused", job.Reused ? 1 : 0);
            cmd.Parameters.AddWithValue("$group", LocalDatabase.DbValue(job.GroupByDate is bool g ? (g ? 1 : 0) : null));
            cmd.Parameters.AddWithValue("$shared", LocalDatabase.DbValue(job.SharedFromReplicaId?.ToString("D")));
            cmd.Parameters.AddWithValue("$now", now);
            cmd.ExecuteNonQuery();
        });
    }

    private static TransferStatus Status(Job job) => new(job.Id, job.Size, job.Sha256, ChunkSize, job.ReceivedBytes, job.State,
        job.Source?.DestinationId);
    private static IResult Error(int code, string title) => Results.Problem(statusCode: code, title: title);

    private sealed record Job(
        Guid Id,
        Guid Owner,
        Guid? FolderId,
        Guid? LocationId,
        long Size,
        string Sha256,
        long ReceivedBytes,
        string State,
        MediaSource? Source = null,
        string? FinalPath = null,
        bool Reused = false,
        bool? GroupByDate = null,
        Guid? SharedFromReplicaId = null);
}

internal sealed record TransferStatus(Guid Id, long Size, string Sha256, int ChunkSize, long ReceivedBytes, string State, Guid? DestinationId);
