using System.Buffers;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Http;
using Microsoft.Net.Http.Headers;

namespace PocketDrive.Server;

[SupportedOSPlatform("windows")]
internal sealed class Transfers(LocalState state)
{
    public const int ChunkSize = 4 * 1024 * 1024;
    public const long MaxSize = 16L * 1024 * 1024 * 1024;
    private const long ReservedSpace = 256L * 1024 * 1024;
    private readonly object creation = new();
    private readonly SemaphoreSlim[] gates = Enumerable.Range(0, 32).Select(_ => new SemaphoreSlim(1)).ToArray();

    public IResult Create(Guid owner, long size, string? sha256)
    {
        if (size is < 0 or > MaxSize || !Pairing.TryDecode(sha256, 32, out var digest))
            return Error(400, "Specify a size of 0–16 GiB and a 64-character SHA-256 digest.");

        lock (creation)
        {
            if (state.List("*.transfer.json").Take(128).Count() >= 128)
                return Error(409, "The Phase 0 directory has reached its 128-transfer limit.");
            if (!HasSpace(size))
                return Error(507, "The test destination cannot fit the file while keeping 256 MiB free.");

            var job = new Job(Guid.NewGuid(), owner, size, Convert.ToHexStringLower(digest), 0, "uploading");
            Save(job);
            return Results.Created($"/api/v1/transfers/{job.Id}", Status(job));
        }
    }

    public Task<IResult> Get(Guid owner, Guid id, CancellationToken cancellationToken)
        => WithJob(owner, id, job => Task.FromResult(Results.Ok(Status(job))), cancellationToken);

    public Task<IResult> Put(Guid owner, Guid id, long index, HttpRequest request, CancellationToken cancellationToken)
        => WithJob(owner, id, async job =>
        {
            if (job.State != "uploading" || job.ReceivedBytes == job.Size || index != job.ReceivedBytes / ChunkSize)
                return Error(409, "Read transfer status and send the next uncommitted chunk.");

            var count = (int)Math.Min(ChunkSize, job.Size - job.ReceivedBytes);
            if (request.ContentLength != count)
                return Error(400, $"The next chunk needs a Content-Length of {count}.");
            if (!HasSpace(count))
                return Error(507, "The test destination is low on disk space.");

            await using var output = OpenPartial(job, FileMode.OpenOrCreate);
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
        }, cancellationToken);

    public Task<IResult> Complete(Guid owner, Guid id, CancellationToken cancellationToken)
        => WithJob(owner, id, async job =>
        {
            if (job.State == "complete")
                return Results.Ok(Status(job));
            if (job.State != "uploading" || job.ReceivedBytes != job.Size)
                return Error(409, "Only uploads with all chunks committed can be completed.");

            await using (var input = OpenPartial(job, FileMode.OpenOrCreate))
            {
                if (input.Length != job.Size)
                    throw new IOException("The committed test data has the wrong size.");
                var digest = await SHA256.HashDataAsync(input, cancellationToken);
                if (!Convert.ToHexStringLower(digest).Equals(job.Sha256, StringComparison.Ordinal))
                    return Error(422, "File integrity verification failed. Cancel this transfer and retry from the source.");
            }

            job = job with { State = "verified" };
            Save(job);
            return Results.Ok(Status(Finalize(job)));
        }, cancellationToken);

    public Task<IResult> Download(Guid owner, Guid id, CancellationToken cancellationToken)
        => WithJob(owner, id, job =>
        {
            if (job.State != "complete")
                return Task.FromResult(Error(409, "The file has not been verified and completed."));

            var stream = new FileStream(state.PathFor(job.Id.ToString("N") + ".bin"), FileMode.Open, FileAccess.Read,
                FileShare.Read, 128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            return Task.FromResult(Results.File(stream, "application/octet-stream",
                fileDownloadName: job.Id.ToString("N") + ".bin", enableRangeProcessing: true,
                entityTag: new EntityTagHeaderValue($"\"{job.Sha256}\"")));
        }, cancellationToken);

    public Task<IResult> Cancel(Guid owner, Guid id, CancellationToken cancellationToken)
        => WithJob(owner, id, job =>
        {
            if (job.State == "complete")
                return Task.FromResult(Error(409, "The file is already verified and completed."));
            job = job with { State = "canceled" };
            Save(job);
            File.Delete(state.PathFor(job.Id.ToString("N") + ".part"));
            return Task.FromResult(Results.Ok(Status(job)));
        }, cancellationToken);

    private async Task<IResult> WithJob(Guid owner, Guid id, Func<Job, Task<IResult>> action, CancellationToken cancellationToken)
    {
        var gate = gates[(uint)id.GetHashCode() % (uint)gates.Length];
        await gate.WaitAsync(cancellationToken);
        try
        {
            var job = state.Read<Job>(MetadataName(id));
            if (job is null || job.Owner != owner)
                return Error(404, "The test transfer does not exist.");
            return await action(job.State == "verified" ? Finalize(job) : job);
        }
        finally
        {
            gate.Release();
        }
    }

    private Job Finalize(Job job)
    {
        var partialPath = state.PathFor(job.Id.ToString("N") + ".part");
        var finalPath = state.PathFor(job.Id.ToString("N") + ".bin");
        if (File.Exists(partialPath))
            File.Move(partialPath, finalPath);
        if (new FileInfo(finalPath).Length != job.Size)
            throw new IOException("The verified test data has the wrong size.");
        var completed = job with { State = "complete" };
        Save(completed);
        return completed;
    }

    private bool HasSpace(long bytes)
    {
        var drive = new DriveInfo(Path.GetPathRoot(state.DirectoryPath)!);
        return drive.AvailableFreeSpace >= ReservedSpace + bytes;
    }

    private FileStream OpenPartial(Job job, FileMode mode)
        => new(state.PathFor(job.Id.ToString("N") + ".part"), mode, FileAccess.ReadWrite, FileShare.None,
            128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);

    private static string MetadataName(Guid id) => id.ToString("N") + ".transfer.json";
    private void Save(Job job) => state.Write(MetadataName(job.Id), job);
    private static TransferStatus Status(Job job) => new(job.Id, job.Size, job.Sha256, ChunkSize, job.ReceivedBytes, job.State);
    private static IResult Error(int code, string title) => Results.Problem(statusCode: code, title: title);

    private sealed record Job(Guid Id, Guid Owner, long Size, string Sha256, long ReceivedBytes, string State);
}

internal sealed record TransferStatus(Guid Id, long Size, string Sha256, int ChunkSize, long ReceivedBytes, string State);
