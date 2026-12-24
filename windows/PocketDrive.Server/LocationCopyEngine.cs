using System.Runtime.Versioning;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;

namespace PocketDrive.Server;

[SupportedOSPlatform("windows")]
internal sealed class LocationCopyEngine : IDisposable
{
    private const long ReservedSpace = 256L * 1024 * 1024;
    private const int CopyBufferSize = 1024 * 1024; // 1 MiB stream buffer
    private const long CheckpointIntervalBytes = 4L * 1024 * 1024; // Flush & commit every 4 MiB

    private readonly LocalDatabase db;
    private readonly StorageDestination destinations;
    private readonly UserFolders folders;
    private readonly MediaBackups media;
    private readonly SemaphoreSlim runnerGate = new(1);
    private readonly CancellationTokenSource shutdownCts = new();
    private volatile bool pauseRequested;
    private Task activeRun = Task.CompletedTask;

    public event Action<BackupHistoryItem>? CopyFinished;
    public event Action? ProgressChanged;
    public Action<Guid, string, string>? MediaFinalizedForThumbnail;

    public LocationCopyEngine(LocalDatabase db, StorageDestination destinations, UserFolders folders, MediaBackups media)
    {
        this.db = db;
        this.destinations = destinations;
        this.folders = folders;
        this.media = media;
        RecoverInterruptedJobs();
    }

    public int ActiveCount => db.Read(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM copy_jobs WHERE state IN ('copying', 'verifying');";
        return Convert.ToInt32(cmd.ExecuteScalar());
    });

    public CopyPlanSummary PreviewPlan(Guid sourceLocationId, Guid targetLocationId, Guid? folderId = null)
    {
        if (sourceLocationId == targetLocationId)
            throw new ArgumentException("Choose a different target storage location from the source.");

        var sourceLoc = destinations.GetLocationInfo(sourceLocationId)
            ?? throw new ArgumentException("Source storage location was not found.");
        var targetLoc = destinations.GetLocationInfo(targetLocationId)
            ?? throw new ArgumentException("Target storage location was not found.");

        // Refresh live free bytes for target if mounted.
        var (resolvedTarget, _) = destinations.ResolveLocation(targetLocationId);
        var targetFree = resolvedTarget?.Health == LocationHealth.Available ? resolvedTarget.FreeBytes : targetLoc.FreeBytes;
        var healthMap = destinations.CurrentHealthMap();

        return db.Read(conn =>
        {
            var assets = LoadSourceAssets(conn, sourceLocationId, folderId);
            var alreadyOnTarget = 0;
            var dupMatches = 0;
            var toCopy = 0;
            var waitingSource = 0;
            long bytesToCopy = 0;
            var batchDigests = new HashSet<(Guid FolderId, long Size, string Sha)>();

            var targetExistingAssets = LoadVerifiedAssetIdsOnLocation(conn, targetLocationId);
            var targetDigests = LoadVerifiedDigestsOnLocation(conn, targetLocationId);

            foreach (var asset in assets)
            {
                if (targetExistingAssets.Contains(asset.AssetId))
                {
                    alreadyOnTarget++;
                    continue;
                }

                var digestKey = (asset.FolderId, asset.Size, asset.Sha256);
                if (targetDigests.Contains(digestKey))
                {
                    dupMatches++;
                    continue;
                }

                if (batchDigests.Add(digestKey))
                    bytesToCopy += asset.Size;
                toCopy++;

                if (!HasAvailableVerifiedReplica(conn, asset.AssetId, healthMap))
                    waitingSource++;
            }

            var hasSpace = targetFree is long free && free >= ReservedSpace && bytesToCopy <= free - ReservedSpace;
            return new CopyPlanSummary(
                sourceLocationId,
                sourceLoc.DisplayName,
                targetLocationId,
                targetLoc.DisplayName,
                assets.Count,
                alreadyOnTarget,
                dupMatches,
                toCopy,
                waitingSource,
                bytesToCopy,
                targetFree,
                hasSpace);
        });
    }

    public int QueueCopyBatch(Guid sourceLocationId, Guid targetLocationId, Guid? folderId = null, bool startImmediately = true)
    {
        if (sourceLocationId == targetLocationId)
            throw new ArgumentException("Choose a different target storage location from the source.");

        var sourceLoc = destinations.GetLocationInfo(sourceLocationId)
            ?? throw new ArgumentException("Source storage location was not found.");
        var targetLoc = destinations.GetLocationInfo(targetLocationId)
            ?? throw new ArgumentException("Target storage location was not found.");
        _ = sourceLoc;
        _ = targetLoc;

        var healthMap = destinations.CurrentHealthMap();
        var batchId = Guid.NewGuid().ToString("D");
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var queued = 0;

        db.Write((conn, tx) =>
        {
            var assets = LoadSourceAssets(conn, sourceLocationId, folderId, tx);
            var targetExisting = LoadVerifiedAssetIdsOnLocation(conn, targetLocationId, tx);

            foreach (var asset in assets)
            {
                if (targetExisting.Contains(asset.AssetId))
                    continue;

                var hasLiveSource = HasAvailableVerifiedReplica(conn, asset.AssetId, healthMap, tx);
                var initialState = hasLiveSource ? "queued" : "waiting_for_source";
                var groupByDate = folders.ResolveEffectiveDateGrouping(asset.FolderId, targetLocationId);

                using var check = conn.CreateCommand();
                check.Transaction = tx;
                check.CommandText = "SELECT job_id, state FROM copy_jobs WHERE asset_id = $aid AND target_location_id = $target;";
                check.Parameters.AddWithValue("$aid", asset.AssetId.ToString("D"));
                check.Parameters.AddWithValue("$target", targetLocationId.ToString("D"));
                using var reader = check.ExecuteReader();
                if (reader.Read())
                {
                    var existingState = reader.GetString(1);
                    if (existingState is "queued" or "copying" or "verifying" or "waiting_for_source" or "complete")
                        continue;
                    var existingId = reader.GetString(0);
                    reader.Close();

                    using var reset = conn.CreateCommand();
                    reset.Transaction = tx;
                    reset.CommandText = """
                        UPDATE copy_jobs
                        SET source_location_id = $src, source_replica_id = $srcRep, state = $state,
                            error = NULL, batch_id = $batch, group_by_date = $group, updated_at = $now,
                            skipped_duplicate = 0,
                            bytes_copied = CASE WHEN $state = 'waiting_for_source' THEN bytes_copied ELSE bytes_copied END
                        WHERE job_id = $id;
                        """;
                    reset.Parameters.AddWithValue("$src", sourceLocationId.ToString("D"));
                    reset.Parameters.AddWithValue("$srcRep", asset.SourceReplicaId.ToString("D"));
                    reset.Parameters.AddWithValue("$state", initialState);
                    reset.Parameters.AddWithValue("$batch", batchId);
                    reset.Parameters.AddWithValue("$group", groupByDate ? 1 : 0);
                    reset.Parameters.AddWithValue("$now", now);
                    reset.Parameters.AddWithValue("$id", existingId);
                    reset.ExecuteNonQuery();
                    queued++;
                }
                else
                {
                    reader.Close();
                    var jobId = Guid.NewGuid().ToString("D");
                    using var insert = conn.CreateCommand();
                    insert.Transaction = tx;
                    insert.CommandText = """
                        INSERT INTO copy_jobs(job_id, asset_id, source_location_id, target_location_id,
                            state, bytes_copied, error, created_at, updated_at, source_replica_id,
                            target_final_path, target_replica_id, group_by_date, batch_id, skipped_duplicate)
                        VALUES ($id, $aid, $src, $target, $state, 0, NULL, $now, $now, $srcRep, NULL, NULL, $group, $batch, 0);
                        """;
                    insert.Parameters.AddWithValue("$id", jobId);
                    insert.Parameters.AddWithValue("$aid", asset.AssetId.ToString("D"));
                    insert.Parameters.AddWithValue("$src", sourceLocationId.ToString("D"));
                    insert.Parameters.AddWithValue("$target", targetLocationId.ToString("D"));
                    insert.Parameters.AddWithValue("$state", initialState);
                    insert.Parameters.AddWithValue("$now", now);
                    insert.Parameters.AddWithValue("$srcRep", asset.SourceReplicaId.ToString("D"));
                    insert.Parameters.AddWithValue("$group", groupByDate ? 1 : 0);
                    insert.Parameters.AddWithValue("$batch", batchId);
                    insert.ExecuteNonQuery();
                    queued++;
                }
            }
        });

        if (queued > 0 && startImmediately)
            StartOrResume();
        ProgressChanged?.Invoke();
        return queued;
    }

    public void StartOrResume()
    {
        pauseRequested = false;
        if (shutdownCts.IsCancellationRequested)
            return;
        if (activeRun.IsCompleted)
            activeRun = Task.Run(() => RunPendingAsync(shutdownCts.Token));
    }

    public async Task RunPendingToIdleAsync(CancellationToken cancellationToken = default)
    {
        pauseRequested = false;
        await RunPendingAsync(cancellationToken);
    }

    public void OnStorageHealthRefreshed()
    {
        // Promote waiting_for_source jobs back to queued if a source location reconnected.
        var health = destinations.CurrentHealthMap();
        var promoted = db.Write((conn, tx) =>
        {
            var waiting = new List<(Guid JobId, Guid AssetId)>();
            using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "SELECT job_id, asset_id FROM copy_jobs WHERE state = 'waiting_for_source';";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                    waiting.Add((LocalDatabase.ReadGuid(reader, 0), LocalDatabase.ReadGuid(reader, 1)));
            }

            var count = 0;
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            foreach (var (jobId, assetId) in waiting)
            {
                if (!HasAvailableVerifiedReplica(conn, assetId, health, tx))
                    continue;
                using var upd = conn.CreateCommand();
                upd.Transaction = tx;
                upd.CommandText = "UPDATE copy_jobs SET state = 'queued', error = NULL, updated_at = $now WHERE job_id = $id;";
                upd.Parameters.AddWithValue("$now", now);
                upd.Parameters.AddWithValue("$id", jobId.ToString("D"));
                upd.ExecuteNonQuery();
                count++;
            }
            return count;
        });

        if (promoted > 0 && !pauseRequested)
            StartOrResume();
    }

    public void PauseAll()
    {
        pauseRequested = true;
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        db.Write((conn, tx) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                UPDATE copy_jobs
                SET state = 'paused', updated_at = $now
                WHERE state IN ('queued', 'copying', 'verifying');
                """;
            cmd.Parameters.AddWithValue("$now", now);
            cmd.ExecuteNonQuery();
        });
        ProgressChanged?.Invoke();
    }

    public void ResumeAll()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        db.Write((conn, tx) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                UPDATE copy_jobs
                SET state = 'queued', error = NULL, updated_at = $now
                WHERE state IN ('paused', 'waiting_for_source', 'failed');
                """;
            cmd.Parameters.AddWithValue("$now", now);
            cmd.ExecuteNonQuery();
        });
        StartOrResume();
        ProgressChanged?.Invoke();
    }

    public void CancelJob(Guid jobId)
    {
        var row = LoadJob(jobId);
        if (row is null || row.State == "complete")
            return;
        var (_, targetRoot) = destinations.ResolveLocation(row.TargetLocationId);
        if (targetRoot is not null)
        {
            try
            {
                var part = PartialPath(targetRoot, jobId);
                if (File.Exists(part))
                    File.Delete(part);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        UpdateJobState(jobId, "canceled", 0, null, null, null, false);
        ProgressChanged?.Invoke();
    }

    public void CancelAllPending()
    {
        pauseRequested = true;
        var pending = db.Read(conn =>
        {
            var ids = new List<Guid>();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT job_id FROM copy_jobs WHERE state IN ('queued', 'copying', 'verifying', 'paused', 'waiting_for_source', 'failed');";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                ids.Add(LocalDatabase.ReadGuid(reader, 0));
            return ids;
        });
        foreach (var id in pending)
            CancelJob(id);
    }

    public CopyBatchSummary GetSummary(Guid? folderIdFilter = null) => db.Read(conn =>
    {
        int queued = 0, copying = 0, verifying = 0, waiting = 0, paused = 0, complete = 0, skipped = 0, failed = 0, canceled = 0;
        long totalBytes = 0, copiedBytes = 0;
        using var cmd = conn.CreateCommand();
        var where = folderIdFilter is not null ? "WHERE a.folder_id = $fid" : "";
        cmd.CommandText = $"""
            SELECT j.state, j.skipped_duplicate, j.bytes_copied, a.size
            FROM copy_jobs j
            JOIN media_assets a ON a.asset_id = j.asset_id
            {where};
            """;
        if (folderIdFilter is { } fid)
            cmd.Parameters.AddWithValue("$fid", fid.ToString("D"));
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var state = reader.GetString(0);
            var isDup = reader.GetInt64(1) != 0;
            var copied = reader.GetInt64(2);
            var size = reader.GetInt64(3);
            if (state != "canceled")
            {
                totalBytes += size;
                copiedBytes += state == "complete" ? size : Math.Min(copied, size);
            }
            switch (state)
            {
                case "queued": queued++; break;
                case "copying": copying++; break;
                case "verifying": verifying++; break;
                case "waiting_for_source": waiting++; break;
                case "paused": paused++; break;
                case "complete":
                    if (isDup) skipped++;
                    else complete++;
                    break;
                case "failed": failed++; break;
                case "canceled": canceled++; break;
            }
        }
        return new CopyBatchSummary(queued, copying, verifying, waiting, paused, complete, skipped, failed, canceled, totalBytes, copiedBytes);
    });

    public IReadOnlyList<CopyJobView> ListJobs(int limit = 100, string? stateFilter = null, Guid? folderIdFilter = null) => db.Read(conn =>
    {
        var list = new List<CopyJobView>();
        using var cmd = conn.CreateCommand();
        var filters = new List<string>();
        if (!string.IsNullOrWhiteSpace(stateFilter) && stateFilter != "all")
        {
            filters.Add("j.state = $state");
            cmd.Parameters.AddWithValue("$state", stateFilter);
        }
        if (folderIdFilter is { } fid)
        {
            filters.Add("a.folder_id = $fid");
            cmd.Parameters.AddWithValue("$fid", fid.ToString("D"));
        }
        var where = filters.Count == 0 ? "" : "WHERE " + string.Join(" AND ", filters);
        cmd.CommandText = $"""
            SELECT j.job_id, j.asset_id, a.name, f.display_name, a.album, a.size,
                   j.source_location_id, ls.display_name, j.target_location_id, lt.display_name,
                   j.state, j.bytes_copied, j.skipped_duplicate, j.error, j.updated_at
            FROM copy_jobs j
            JOIN media_assets a ON a.asset_id = j.asset_id
            JOIN user_folders f ON f.folder_id = a.folder_id
            JOIN storage_locations ls ON ls.location_id = j.source_location_id
            JOIN storage_locations lt ON lt.location_id = j.target_location_id
            {where}
            ORDER BY j.updated_at DESC
            LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 500));
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new CopyJobView(
                LocalDatabase.ReadGuid(reader, 0),
                LocalDatabase.ReadGuid(reader, 1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetString(4),
                reader.GetInt64(5),
                LocalDatabase.ReadGuid(reader, 6),
                reader.GetString(7),
                LocalDatabase.ReadGuid(reader, 8),
                reader.GetString(9),
                reader.GetString(10),
                reader.GetInt64(11),
                reader.GetInt64(12) != 0,
                LocalDatabase.ReadNullableString(reader, 13),
                reader.GetInt64(14)));
        }
        return list;
    });

    private async Task RunPendingAsync(CancellationToken cancellationToken)
    {
        if (!await runnerGate.WaitAsync(0, cancellationToken))
            return;
        try
        {
            while (!cancellationToken.IsCancellationRequested && !pauseRequested)
            {
                var nextIds = db.Read(conn =>
                {
                    var ids = new List<Guid>();
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = "SELECT job_id FROM copy_jobs WHERE state IN ('queued', 'waiting_for_source') ORDER BY created_at ASC;";
                    using var reader = cmd.ExecuteReader();
                    while (reader.Read())
                        ids.Add(LocalDatabase.ReadGuid(reader, 0));
                    return ids;
                });

                var progressedAny = false;
                foreach (var jobId in nextIds)
                {
                    if (cancellationToken.IsCancellationRequested || pauseRequested)
                        return;
                    var job = LoadJob(jobId);
                    if (job is null || job.State is not ("queued" or "waiting_for_source"))
                        continue;
                    if (await ProcessSingleJobAsync(job, cancellationToken))
                        progressedAny = true;
                }

                if (!progressedAny)
                    break;
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            runnerGate.Release();
        }
    }

    private async Task<bool> ProcessSingleJobAsync(CopyJobRow job, CancellationToken cancellationToken)
    {
        // 1. If this exact asset already has a verified replica on target, skip cleanly.
        if (HasVerifiedReplicaOnLocation(job.AssetId, job.TargetLocationId))
        {
            UpdateJobState(job.JobId, "complete", job.Size, null, null, null, skippedDuplicate: true);
            ProgressChanged?.Invoke();
            return true;
        }

        // 2. Verify target is mounted and passes destination marker validation.
        var (targetInfo, targetRoot) = destinations.ResolveLocation(job.TargetLocationId);
        if (targetRoot is null || targetInfo?.Health != LocationHealth.Available)
        {
            if (job.State != "queued")
                UpdateJobState(job.JobId, "queued", job.BytesCopied, "Waiting for target storage location to reconnect.", job.TargetFinalPath, null, false);
            return false;
        }

        // 3. Deduplicate against any existing verified replica in the same folder on target (live SHA-256 rehash).
        var duplicate = await media.FindDuplicate(job.FolderId, job.TargetLocationId, targetRoot, job.Size, job.Sha256, cancellationToken);
        if (duplicate is not null)
        {
            var replicaId = Guid.NewGuid();
            var finished = FinalizeUnderReadLock(job, targetRoot, duplicate.Value.FilePath, replicaId, duplicate.Value.PrimaryReplicaId, alreadyFinalized: true);
            if (finished is not null)
                CopyFinished?.Invoke(finished);
            UpdateJobState(job.JobId, "complete", job.Size, null, duplicate.Value.FilePath, replicaId, skippedDuplicate: true);
            ProgressChanged?.Invoke();
            return true;
        }

        // 4. Locate a mounted verified source replica (prefer requested sourceLocationId, fallback to any mounted replica).
        var source = ResolveAvailableSourceReplica(job.AssetId, job.SourceLocationId);
        if (source is null)
        {
            if (job.State != "waiting_for_source")
                UpdateJobState(job.JobId, "waiting_for_source", job.BytesCopied, "Waiting for a connected source backup location.", job.TargetFinalPath, null, false);
            return false;
        }

        var partialPath = PartialPath(targetRoot, job.JobId);
        try
        {
            // Check if a previous run already moved the file atomically before recording metadata.
            if (job.TargetFinalPath is not null)
            {
                var candidateFinal = StorageDestination.FilePath(targetRoot, job.TargetFinalPath);
                if (!File.Exists(partialPath) && File.Exists(candidateFinal))
                {
                    var recoveredHash = await HashFileAsync(candidateFinal, cancellationToken);
                    if (recoveredHash == job.Sha256)
                    {
                        var recId = job.TargetReplicaId ?? Guid.NewGuid();
                        var recovered = FinalizeUnderReadLock(job, targetRoot, job.TargetFinalPath, recId, null, alreadyFinalized: true);
                        if (recovered is not null)
                            CopyFinished?.Invoke(recovered);
                        UpdateJobState(job.JobId, "complete", job.Size, null, job.TargetFinalPath, recId, skippedDuplicate: false);
                        ProgressChanged?.Invoke();
                        return true;
                    }
                }
            }

            // 5. Resumable chunked copy into target's PocketDrive\Metadata\Copies\{jobId}.part.
            Directory.CreateDirectory(Path.GetDirectoryName(partialPath)!);
            var existingPartBytes = File.Exists(partialPath) ? new FileInfo(partialPath).Length : 0L;
            var resumeOffset = Math.Min(existingPartBytes, Math.Min(job.BytesCopied, job.Size));
            if (existingPartBytes != resumeOffset)
            {
                await using var truncate = new FileStream(partialPath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
                truncate.SetLength(resumeOffset);
                truncate.Flush(flushToDisk: true);
            }

            var remaining = job.Size - resumeOffset;
            if (targetInfo.FreeBytes is long free && (free < ReservedSpace || remaining > free - ReservedSpace))
            {
                UpdateJobState(job.JobId, "failed", resumeOffset, "Target storage location does not have enough free space (256 MiB reserve).", job.TargetFinalPath, null, false);
                ProgressChanged?.Invoke();
                return false;
            }

            UpdateJobState(job.JobId, "copying", resumeOffset, null, job.TargetFinalPath, null, false);
            ProgressChanged?.Invoke();

            var copied = resumeOffset;
            if (remaining > 0)
            {
                await using var input = new FileStream(source.Value.FullPath, FileMode.Open, FileAccess.Read, FileShare.Read,
                    CopyBufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
                if (input.Length != job.Size)
                {
                    UpdateJobState(job.JobId, "failed", resumeOffset, "Source backup file size no longer matches recorded metadata.", job.TargetFinalPath, null, false);
                    ProgressChanged?.Invoke();
                    return false;
                }
                input.Position = resumeOffset;

                await using var output = new FileStream(partialPath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None,
                    CopyBufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
                output.Position = resumeOffset;

                var buffer = new byte[CopyBufferSize];
                long sinceCheckpoint = 0;
                while (copied < job.Size)
                {
                    if (pauseRequested || cancellationToken.IsCancellationRequested)
                    {
                        output.Flush(flushToDisk: true);
                        UpdateJobState(job.JobId, pauseRequested ? "paused" : "queued", copied, null, job.TargetFinalPath, null, false);
                        ProgressChanged?.Invoke();
                        return false;
                    }

                    // Re-check if job was canceled by user mid-copy.
                    if (LoadJobState(job.JobId) == "canceled")
                    {
                        output.Close();
                        TryDelete(partialPath);
                        return false;
                    }

                    var toRead = (int)Math.Min(buffer.Length, job.Size - copied);
                    var read = await input.ReadAsync(buffer.AsMemory(0, toRead), cancellationToken);
                    if (read == 0)
                        throw new IOException("Source backup file ended unexpectedly.");
                    await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                    copied += read;
                    sinceCheckpoint += read;
                    if (sinceCheckpoint >= CheckpointIntervalBytes || copied == job.Size)
                    {
                        output.Flush(flushToDisk: true);
                        sinceCheckpoint = 0;
                        UpdateJobState(job.JobId, "copying", copied, null, job.TargetFinalPath, null, false);
                        ProgressChanged?.Invoke();
                    }
                }
            }

            // 6. Full SHA-256 verification of the staged target copy before finalization.
            UpdateJobState(job.JobId, "verifying", copied, null, job.TargetFinalPath, null, false);
            ProgressChanged?.Invoke();
            var targetDigest = await HashFileAsync(partialPath, cancellationToken);
            if (!string.Equals(targetDigest, job.Sha256, StringComparison.Ordinal))
            {
                TryDelete(partialPath);
                UpdateJobState(job.JobId, "failed", 0, "SHA-256 verification failed on copied file. Original backup was kept untouched.", null, null, false);
                ProgressChanged?.Invoke();
                return false;
            }

            // 7. Atomic move & independent media_replicas registration (source NEVER deleted or modified!).
            var folder = folders.GetFolder(job.FolderId) ?? throw new IOException("Folder metadata not found.");
            var groupByDate = job.GroupByDate ?? folders.ResolveEffectiveDateGrouping(job.FolderId, job.TargetLocationId);
            var newReplicaId = job.TargetReplicaId ?? Guid.NewGuid();
            var plannedPath = MediaBackups.PlanPath(targetRoot, folder.DiskFolderName, newReplicaId,
                job.Album, job.AssetName, job.CapturedAt, job.ModifiedAt, groupByDate);
            UpdateJobState(job.JobId, "verifying", copied, null, plannedPath, newReplicaId, false);

            var historyItem = FinalizeUnderReadLock(job, targetRoot, plannedPath, newReplicaId, null, alreadyFinalized: false);
            if (historyItem is not null)
                CopyFinished?.Invoke(historyItem);

            UpdateJobState(job.JobId, "complete", job.Size, null, plannedPath, newReplicaId, skippedDuplicate: false);
            MediaFinalizedForThumbnail?.Invoke(job.AssetId, StorageDestination.FilePath(targetRoot, plannedPath), job.Sha256);
            ProgressChanged?.Invoke();
            return true;
        }
        catch (OperationCanceledException)
        {
            UpdateJobState(job.JobId, "queued", job.BytesCopied, null, job.TargetFinalPath, null, false);
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Keep partial bytes so the copy resumes cleanly when the disk reconnects.
            var (tInfo, _) = destinations.ResolveLocation(job.TargetLocationId);
            var nextState = tInfo?.Health == LocationHealth.Available && ResolveAvailableSourceReplica(job.AssetId, job.SourceLocationId) is null
                ? "waiting_for_source"
                : "queued";
            var currentBytes = File.Exists(partialPath) ? Math.Min(new FileInfo(partialPath).Length, job.Size) : 0L;
            UpdateJobState(job.JobId, nextState, currentBytes, $"Paused due to storage I/O: {ex.Message}", job.TargetFinalPath, job.TargetReplicaId, false);
            ProgressChanged?.Invoke();
            return false;
        }
    }

    private BackupHistoryItem? FinalizeUnderReadLock(CopyJobRow job, string targetRoot, string relativeFinalPath,
        Guid replicaId, Guid? sharedFromReplicaId, bool alreadyFinalized)
    {
        var switchGate = destinations.SwitchGate;
        switchGate.EnterReadLock();
        try
        {
            var (info, activeRoot) = destinations.ResolveLocation(job.TargetLocationId);
            if (info?.Health != LocationHealth.Available || activeRoot is null ||
                !activeRoot.Equals(targetRoot, StringComparison.OrdinalIgnoreCase))
                throw new IOException("Target storage location changed or disconnected during finalization.");

            var finalAbs = StorageDestination.FilePath(targetRoot, relativeFinalPath);
            if (!alreadyFinalized)
            {
                var partAbs = PartialPath(targetRoot, job.JobId);
                if (Path.Exists(finalAbs))
                {
                    var folder = folders.GetFolder(job.FolderId) ?? throw new IOException("Folder metadata missing.");
                    var groupByDate = job.GroupByDate ?? folders.ResolveEffectiveDateGrouping(job.FolderId, job.TargetLocationId);
                    relativeFinalPath = MediaBackups.PlanPath(targetRoot, folder.DiskFolderName, replicaId,
                        job.Album, job.AssetName, job.CapturedAt, job.ModifiedAt, groupByDate);
                    finalAbs = StorageDestination.FilePath(targetRoot, relativeFinalPath);
                }
                Directory.CreateDirectory(Path.GetDirectoryName(finalAbs)!);
                SetFileTimes(partAbs, job.CapturedAt, job.ModifiedAt);
                File.Move(partAbs, finalAbs);
            }

            return media.RecordReplica(job.AssetId, replicaId, job.TargetLocationId, relativeFinalPath,
                job.Size, targetRoot, sharedFromReplicaId);
        }
        finally
        {
            switchGate.ExitReadLock();
        }
    }

    private (Guid LocationId, string FullPath)? ResolveAvailableSourceReplica(Guid assetId, Guid preferredLocationId)
    {
        var candidates = db.Read(conn =>
        {
            var list = new List<(Guid LocationId, string FilePath, long Size, long WriteStamp)>();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT r.location_id, r.file_path, a.size, r.write_stamp
                FROM media_replicas r
                JOIN media_assets a ON a.asset_id = r.asset_id
                WHERE r.asset_id = $aid AND r.state = 'verified'
                ORDER BY CASE WHEN r.location_id = $pref THEN 0 ELSE 1 END;
                """;
            cmd.Parameters.AddWithValue("$aid", assetId.ToString("D"));
            cmd.Parameters.AddWithValue("$pref", preferredLocationId.ToString("D"));
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                list.Add((LocalDatabase.ReadGuid(reader, 0), reader.GetString(1), reader.GetInt64(2), reader.GetInt64(3)));
            return list;
        });

        foreach (var c in candidates)
        {
            var (info, root) = destinations.ResolveLocation(c.LocationId);
            if (root is null || info?.Health != LocationHealth.Available)
                continue;
            try
            {
                var full = StorageDestination.FilePath(root, c.FilePath);
                var fi = new FileInfo(full);
                if (fi.Exists && fi.Length == c.Size)
                    return (c.LocationId, full);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return null;
    }

    private void RecoverInterruptedJobs()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        db.Write((conn, tx) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                UPDATE copy_jobs
                SET state = 'queued', error = NULL, updated_at = $now
                WHERE state IN ('copying', 'verifying');
                """;
            cmd.Parameters.AddWithValue("$now", now);
            cmd.ExecuteNonQuery();
        });
    }

    private CopyJobRow? LoadJob(Guid jobId) => db.Read(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT j.job_id, j.asset_id, a.folder_id, a.name, a.album, a.size, a.sha256,
                   a.captured_at, a.modified_at, j.source_location_id, j.target_location_id,
                   j.state, j.bytes_copied, j.target_final_path, j.target_replica_id, j.group_by_date
            FROM copy_jobs j
            JOIN media_assets a ON a.asset_id = j.asset_id
            WHERE j.job_id = $id;
            """;
        cmd.Parameters.AddWithValue("$id", jobId.ToString("D"));
        using var reader = cmd.ExecuteReader();
        if (!reader.Read())
            return null;
        return new CopyJobRow(
            LocalDatabase.ReadGuid(reader, 0),
            LocalDatabase.ReadGuid(reader, 1),
            LocalDatabase.ReadGuid(reader, 2),
            reader.GetString(3),
            reader.GetString(4),
            reader.GetInt64(5),
            reader.GetString(6),
            reader.GetInt64(7),
            reader.GetInt64(8),
            LocalDatabase.ReadGuid(reader, 9),
            LocalDatabase.ReadGuid(reader, 10),
            reader.GetString(11),
            reader.GetInt64(12),
            LocalDatabase.ReadNullableString(reader, 13),
            LocalDatabase.ReadNullableGuid(reader, 14),
            LocalDatabase.ReadNullableBool(reader, 15));
    });

    private string? LoadJobState(Guid jobId) => db.Read(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT state FROM copy_jobs WHERE job_id = $id;";
        cmd.Parameters.AddWithValue("$id", jobId.ToString("D"));
        return cmd.ExecuteScalar() as string;
    });

    private void UpdateJobState(Guid jobId, string state, long bytesCopied, string? error,
        string? targetFinalPath, Guid? targetReplicaId, bool skippedDuplicate)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        db.Write((conn, tx) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                UPDATE copy_jobs
                SET state = $state, bytes_copied = $bytes, error = $error,
                    target_final_path = $final, target_replica_id = $rep,
                    skipped_duplicate = $dup, updated_at = $now
                WHERE job_id = $id;
                """;
            cmd.Parameters.AddWithValue("$state", state);
            cmd.Parameters.AddWithValue("$bytes", bytesCopied);
            cmd.Parameters.AddWithValue("$error", LocalDatabase.DbValue(error));
            cmd.Parameters.AddWithValue("$final", LocalDatabase.DbValue(targetFinalPath));
            cmd.Parameters.AddWithValue("$rep", LocalDatabase.DbValue(targetReplicaId?.ToString("D")));
            cmd.Parameters.AddWithValue("$dup", skippedDuplicate ? 1 : 0);
            cmd.Parameters.AddWithValue("$now", now);
            cmd.Parameters.AddWithValue("$id", jobId.ToString("D"));
            cmd.ExecuteNonQuery();
        });
    }

    private bool HasVerifiedReplicaOnLocation(Guid assetId, Guid locationId) => db.Read(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM media_replicas WHERE asset_id = $aid AND location_id = $loc AND state = 'verified';";
        cmd.Parameters.AddWithValue("$aid", assetId.ToString("D"));
        cmd.Parameters.AddWithValue("$loc", locationId.ToString("D"));
        return Convert.ToInt32(cmd.ExecuteScalar()) > 0;
    });

    private static List<SourceAssetRow> LoadSourceAssets(SqliteConnection conn, Guid sourceLocationId,
        Guid? folderId, SqliteTransaction? tx = null)
    {
        var list = new List<SourceAssetRow>();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        var folderClause = folderId is not null ? "AND a.folder_id = $fid" : "";
        cmd.CommandText = $"""
            SELECT a.asset_id, a.folder_id, a.size, a.sha256, r.replica_id
            FROM media_replicas r
            JOIN media_assets a ON a.asset_id = r.asset_id
            WHERE r.location_id = $src AND r.state = 'verified' {folderClause}
            ORDER BY a.captured_at ASC;
            """;
        cmd.Parameters.AddWithValue("$src", sourceLocationId.ToString("D"));
        if (folderId is { } fid)
            cmd.Parameters.AddWithValue("$fid", fid.ToString("D"));
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new SourceAssetRow(
                LocalDatabase.ReadGuid(reader, 0),
                LocalDatabase.ReadGuid(reader, 1),
                reader.GetInt64(2),
                reader.GetString(3),
                LocalDatabase.ReadGuid(reader, 4)));
        }
        return list;
    }

    private static HashSet<Guid> LoadVerifiedAssetIdsOnLocation(SqliteConnection conn, Guid locationId, SqliteTransaction? tx = null)
    {
        var set = new HashSet<Guid>();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT asset_id FROM media_replicas WHERE location_id = $loc AND state = 'verified';";
        cmd.Parameters.AddWithValue("$loc", locationId.ToString("D"));
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            set.Add(LocalDatabase.ReadGuid(reader, 0));
        return set;
    }

    private static HashSet<(Guid FolderId, long Size, string Sha)> LoadVerifiedDigestsOnLocation(SqliteConnection conn, Guid locationId)
    {
        var set = new HashSet<(Guid, long, string)>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT a.folder_id, a.size, a.sha256
            FROM media_replicas r
            JOIN media_assets a ON a.asset_id = r.asset_id
            WHERE r.location_id = $loc AND r.state = 'verified';
            """;
        cmd.Parameters.AddWithValue("$loc", locationId.ToString("D"));
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            set.Add((LocalDatabase.ReadGuid(reader, 0), reader.GetInt64(1), reader.GetString(2)));
        return set;
    }

    private static bool HasAvailableVerifiedReplica(SqliteConnection conn, Guid assetId,
        IReadOnlyDictionary<Guid, LocationHealth> health, SqliteTransaction? tx = null)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT location_id FROM media_replicas WHERE asset_id = $aid AND state = 'verified';";
        cmd.Parameters.AddWithValue("$aid", assetId.ToString("D"));
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var locId = LocalDatabase.ReadGuid(reader, 0);
            if (health.TryGetValue(locId, out var h) && h == LocationHealth.Available)
                return true;
        }
        return false;
    }

    private static string PartialPath(string targetRoot, Guid jobId) =>
        StorageDestination.FilePath(targetRoot, Path.Combine("PocketDrive", "Metadata", "Copies", jobId.ToString("N") + ".part"));

    private static async Task<string> HashFileAsync(string path, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, cancellationToken));
    }

    private static void SetFileTimes(string path, long capturedAt, long modifiedAt)
    {
        const long earliestPortableTime = 315532800000;
        if (capturedAt >= earliestPortableTime)
            File.SetCreationTimeUtc(path, DateTimeOffset.FromUnixTimeMilliseconds(capturedAt).UtcDateTime);
        if (modifiedAt >= earliestPortableTime)
            File.SetLastWriteTimeUtc(path, DateTimeOffset.FromUnixTimeMilliseconds(modifiedAt).UtcDateTime);
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch (IOException) { }
    }

    public void Dispose()
    {
        shutdownCts.Cancel();
        try { activeRun.Wait(TimeSpan.FromSeconds(5)); } catch { }
        runnerGate.Dispose();
        shutdownCts.Dispose();
    }

    private sealed record SourceAssetRow(Guid AssetId, Guid FolderId, long Size, string Sha256, Guid SourceReplicaId);

    private sealed record CopyJobRow(
        Guid JobId,
        Guid AssetId,
        Guid FolderId,
        string AssetName,
        string Album,
        long Size,
        string Sha256,
        long CapturedAt,
        long ModifiedAt,
        Guid SourceLocationId,
        Guid TargetLocationId,
        string State,
        long BytesCopied,
        string? TargetFinalPath,
        Guid? TargetReplicaId,
        bool? GroupByDate);
}
