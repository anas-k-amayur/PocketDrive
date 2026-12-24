using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using PocketDrive.Server;

internal static class CopyJobRegression
{
    private const string Api = "/api/v1";

    public static async Task RunAll()
    {
        await TestCrossLocationCopyDedupAndSourceSafety();
        await TestOfflineSourceWaitingResumeAndRestart();
        await TestCorruptSourceAndCancelSafety();
        await TestSchemaV1ToV2Migration();
        Console.WriteLine("PASS: all Phase 4 cross-location copy, dedup, resume, restart, offline source, corrupt source, cancel safety and v1->v2 DB migration checks.");
    }

    private static async Task TestCrossLocationCopyDedupAndSourceSafety()
    {
        var root = Path.Combine(Path.GetTempPath(), "PocketDrive.Copy-" + Guid.NewGuid().ToString("N"));
        var data = Path.Combine(root, "Data");
        var diskX = Directory.CreateDirectory(Path.Combine(root, "DiskX")).FullName;
        var diskY = Directory.CreateDirectory(Path.Combine(root, "DiskY")).FullName;
        var bytes1 = new byte[12 * 1024];
        var bytes2 = new byte[8 * 1024];
        new Random(501).NextBytes(bytes1);
        new Random(502).NextBytes(bytes2);
        var sha1 = Hash(bytes1);
        var sha2 = Hash(bytes2);

        try
        {
            await using var server = await PhaseZeroServer.StartAsync(data, IPAddress.Loopback, 0);
            var locX = server.ConfigureStorage(diskX, "Disk X");
            var locY = server.ConfigureStorage(diskY, "Disk Y");
            server.SelectLocation(locX.Id);

            // Reject identical source & target.
            var sameRejected = false;
            try { server.PreviewCopyPlan(locX.Id, locX.Id); }
            catch (ArgumentException) { sameRejected = true; }
            Check(sameRejected, "Copying from a location to itself must be rejected.");

            using var anon = Client(server, null);
            var p1 = await ReadJson(anon.PostAsJsonAsync(Api + "/pairing/verify", new { code = server.CreatePairingCode(), deviceName = "Copy Phone 1" }));
            var p2 = await ReadJson(anon.PostAsJsonAsync(Api + "/pairing/verify", new { code = server.CreatePairingCode(), deviceName = "Copy Phone 2" }));
            using var c1 = Client(server, p1.GetProperty("token").GetString()!);
            using var c2 = Client(server, p2.GetProperty("token").GetString()!);

            var op1 = Guid.NewGuid();
            var op1Dup = Guid.NewGuid();
            var op2 = Guid.NewGuid();
            await Upload(c1, locX.Id, op1, "ext:1", "beach.jpg", bytes1, sha1);
            // Duplicate-content asset on Disk X (same hash as op1) in same folder.
            await Upload(c1, locX.Id, op1Dup, "ext:2", "beach-copy.jpg", bytes1, sha1);
            // Separate device/folder asset.
            await Upload(c2, locX.Id, op2, "ext:1", "private.jpg", bytes2, sha2);

            var plan = server.PreviewCopyPlan(locX.Id, locY.Id);
            Check(plan.TotalAssets == 3 && plan.AlreadyOnTarget == 0 && plan.ToCopyCount == 3 &&
                  plan.BytesToCopy == bytes1.LongLength + bytes2.LongLength && plan.HasSufficientSpace,
                "Copy plan should deduplicate identical batch content bytes.");

            var sourceFilesBefore = Directory.GetFiles(Path.Combine(diskX, "PocketDrive", "Backups"), "*", SearchOption.AllDirectories)
                .ToDictionary(p => p, p => Hash(File.ReadAllBytes(p)));

            var queued = server.QueueCopyBatch(locX.Id, locY.Id, startImmediately: false);
            Check(queued == 3, "Expected 3 queued copy jobs.");
            await server.RunCopyJobsToIdleAsync();

            var summary = server.GetCopySummary();
            Check(summary.Complete == 2 && summary.SkippedDuplicate == 1 && summary.Failed == 0,
                $"Expected 2 copied + 1 skipped duplicate, got complete={summary.Complete}, skipped={summary.SkippedDuplicate}, failed={summary.Failed}.");

            // Target must have exactly 2 physical files (op1Dup shared op1's copy!).
            var yFiles = Directory.GetFiles(Path.Combine(diskY, "PocketDrive", "Backups"), "*", SearchOption.AllDirectories);
            Check(yFiles.Length == 2, $"Expected 2 physical files on Disk Y after dedup, found {yFiles.Length}.");

            // Source Disk X must be COMPLETELY untouched!
            foreach (var (srcPath, expectedSha) in sourceFilesBefore)
                Check(File.Exists(srcPath) && Hash(File.ReadAllBytes(srcPath)) == expectedSha,
                    "Original backup file on Disk X was modified or deleted!");

            // Re-running copy plan must see all 3 already on Disk Y and queue 0 jobs.
            var planAfter = server.PreviewCopyPlan(locX.Id, locY.Id);
            Check(planAfter.AlreadyOnTarget == 3 && planAfter.ToCopyCount == 0,
                "Second copy plan should recognize all 3 assets as already on target.");
            Check(server.QueueCopyBatch(locX.Id, locY.Id, startImmediately: false) == 0,
                "Re-queuing X->Y must not create duplicate jobs.");

            // API isolation: Phone 2 must ONLY see its own folder's copy jobs & summary.
            var copyApi = await ReadJson(c2.GetAsync(Api + "/storage/copy-jobs"));
            Check(copyApi.GetProperty("jobs").GetArrayLength() == 1 &&
                  copyApi.GetProperty("summary").GetProperty("complete").GetInt32() == 1,
                "Copy jobs API must remain strictly scoped to the authenticated device folder.");

            // Disconnect Disk X while Disk Y stays mounted -> asset MUST remain available via Disk Y!
            var diskXMoved = diskX + "-offline";
            await MoveDir(diskX, diskXMoved);
            server.RefreshStorageHealth();
            var detail = server.GetAssetDetail(op1)!;
            Check(detail.ComputedStatus == "available" && detail.Replicas.Count == 2 &&
                  detail.Replicas.Any(r => r.LocationId == locX.Id && r.LocationHealth == LocationHealth.FolderMissing) &&
                  detail.Replicas.Any(r => r.LocationId == locY.Id && r.LocationHealth == LocationHealth.Available),
                "Asset must remain available via Disk Y while showing Disk X offline.");
            var dl = await c1.GetByteArrayAsync(Api + $"/media/{op1}/download");
            Check(Hash(dl) == sha1, "Download must fall back cleanly to Disk Y verified replica.");

            // Restore Disk X and delete op1's file on Disk X only -> Disk Y remains verified & downloadable!
            await MoveDir(diskXMoved, diskX);
            server.RefreshStorageHealth();
            foreach (var f in sourceFilesBefore.Keys.Where(p => p.Contains("beach.jpg")))
                File.Delete(f);
            await ReadJson(c1.GetAsync(Api + "/backup/manifest?after=0"));
            var dlAfterMissing = await c1.GetByteArrayAsync(Api + $"/media/{op1}/download");
            Check(Hash(dlAfterMissing) == sha1, "Download must still succeed from Disk Y after Disk X copy goes missing.");

            Console.WriteLine("PASS: X->Y copy with SHA-256 verify, target dedup, untouched source, folder-scoped API, offline fallback and missing-source resilience.");
        }
        finally
        {
            Cleanup(root);
        }
    }

    private static async Task TestOfflineSourceWaitingResumeAndRestart()
    {
        var root = Path.Combine(Path.GetTempPath(), "PocketDrive.CopyResume-" + Guid.NewGuid().ToString("N"));
        var data = Path.Combine(root, "Data");
        var diskX = Directory.CreateDirectory(Path.Combine(root, "DiskX")).FullName;
        var diskY = Directory.CreateDirectory(Path.Combine(root, "DiskY")).FullName;
        var diskXMoved = diskX + "-offline";
        var payload = new byte[1024 * 64];
        new Random(707).NextBytes(payload);
        var sha = Hash(payload);
        Guid locXId, locYId, opId, jobId;

        try
        {
            await using (var server = await PhaseZeroServer.StartAsync(data, IPAddress.Loopback, 0))
            {
                var locX = server.ConfigureStorage(diskX, "Disk X");
                var locY = server.ConfigureStorage(diskY, "Disk Y");
                locXId = locX.Id;
                locYId = locY.Id;
                server.SelectLocation(locXId);

                using var anon = Client(server, null);
                var p = await ReadJson(anon.PostAsJsonAsync(Api + "/pairing/verify", new { code = server.CreatePairingCode(), deviceName = "Resume Phone" }));
                using var c = Client(server, p.GetProperty("token").GetString()!);
                opId = Guid.NewGuid();
                await Upload(c, locXId, opId, "ext:10", "video.mp4", payload, sha);

                // Disconnect Disk X before queueing copy -> job must enter waiting_for_source.
                await MoveDir(diskX, diskXMoved);
                server.RefreshStorageHealth();

                var queued = server.QueueCopyBatch(locXId, locYId, startImmediately: false);
                Check(queued == 1, "Expected 1 waiting_for_source job.");
                var waiting = server.ListCopyJobs(10).Single();
                jobId = waiting.JobId;
                Check(waiting.State == "waiting_for_source", $"Expected waiting_for_source, got {waiting.State}.");

                // Simulate partial bytes flushed before a crash/restart.
                var copiesDir = Path.Combine(diskY, "PocketDrive", "Metadata", "Copies");
                Directory.CreateDirectory(copiesDir);
                File.WriteAllBytes(Path.Combine(copiesDir, jobId.ToString("N") + ".part"), payload[..16384]);
            }

            // Reconnect Disk X and restart server -> must resume cleanly from partial file and verify SHA-256!
            await MoveDir(diskXMoved, diskX);
            await using (var restarted = await PhaseZeroServer.StartAsync(data, IPAddress.Loopback, 0))
            {
                restarted.RefreshStorageHealth();
                await restarted.RunCopyJobsToIdleAsync();
                var done = restarted.ListCopyJobs(10).Single();
                Check(done.State == "complete" && done.BytesCopied == payload.LongLength,
                    $"Expected resumed copy to complete, got {done.State} ({done.BytesCopied}).");
                var targetFile = Directory.GetFiles(Path.Combine(diskY, "PocketDrive", "Backups"), "video.mp4", SearchOption.AllDirectories).Single();
                Check(Hash(File.ReadAllBytes(targetFile)) == sha, "Resumed copy SHA-256 mismatch.");
            }

            Console.WriteLine("PASS: offline source waits cleanly, survives server restart, resumes partial file and matches SHA-256.");
        }
        finally
        {
            Cleanup(root);
        }
    }

    private static async Task TestCorruptSourceAndCancelSafety()
    {
        var root = Path.Combine(Path.GetTempPath(), "PocketDrive.CopySafe-" + Guid.NewGuid().ToString("N"));
        var data = Path.Combine(root, "Data");
        var diskX = Directory.CreateDirectory(Path.Combine(root, "DiskX")).FullName;
        var diskY = Directory.CreateDirectory(Path.Combine(root, "DiskY")).FullName;
        var payload = new byte[4096];
        new Random(909).NextBytes(payload);
        var sha = Hash(payload);

        try
        {
            await using var server = await PhaseZeroServer.StartAsync(data, IPAddress.Loopback, 0);
            var locX = server.ConfigureStorage(diskX, "Disk X");
            var locY = server.ConfigureStorage(diskY, "Disk Y");
            server.SelectLocation(locX.Id);

            using var anon = Client(server, null);
            var p = await ReadJson(anon.PostAsJsonAsync(Api + "/pairing/verify", new { code = server.CreatePairingCode(), deviceName = "Safe Phone" }));
            using var c = Client(server, p.GetProperty("token").GetString()!);
            var opId = Guid.NewGuid();
            await Upload(c, locX.Id, opId, "ext:55", "check.jpg", payload, sha);

            // Corrupt source file on Disk X (keep same length).
            var srcFile = Directory.GetFiles(Path.Combine(diskX, "PocketDrive", "Backups"), "check.jpg", SearchOption.AllDirectories).Single();
            var badBytes = (byte[])payload.Clone();
            badBytes[10] ^= 0xFF;
            File.WriteAllBytes(srcFile, badBytes);

            server.QueueCopyBatch(locX.Id, locY.Id, startImmediately: false);
            await server.RunCopyJobsToIdleAsync();

            var failed = server.ListCopyJobs(10).Single();
            Check(failed.State == "failed" && failed.Error!.Contains("SHA-256"),
                $"Corrupt source must fail SHA-256 check, got {failed.State}: {failed.Error}.");
            Check(File.Exists(srcFile), "Source file must not be deleted even on verification failure.");
            Check(!Directory.Exists(Path.Combine(diskY, "PocketDrive", "Backups")),
                "Corrupt bytes must never be finalized onto target Disk Y.");

            // Pause + cancel cleans only target staging file.
            var partDir = Path.Combine(diskY, "PocketDrive", "Metadata", "Copies");
            Directory.CreateDirectory(partDir);
            var partPath = Path.Combine(partDir, failed.JobId.ToString("N") + ".part");
            File.WriteAllBytes(partPath, badBytes[..512]);
            server.CancelCopyJob(failed.JobId);
            Check(!File.Exists(partPath) && File.Exists(srcFile),
                "Cancel must delete only target staging file and keep source untouched.");

            Console.WriteLine("PASS: corrupt source rejected before finalization and cancel removes only target staging bytes.");
        }
        finally
        {
            Cleanup(root);
        }
    }

    private static async Task TestSchemaV1ToV2Migration()
    {
        var root = Path.Combine(Path.GetTempPath(), "PocketDrive.V1ToV2-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var dbPath = Path.Combine(root, "pocketdrive.db");
        try
        {
            var profileId = Guid.NewGuid().ToString("D");
            var folderId = Guid.NewGuid().ToString("D");
            var locId = Guid.NewGuid().ToString("D");
            var assetId = Guid.NewGuid().ToString("D");
            var repId = Guid.NewGuid().ToString("D");
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

            // Create a synthetic schema v1 DB with real rows.
            using (var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={dbPath}"))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = $"""
                    CREATE TABLE schema_meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
                    CREATE TABLE user_profiles (profile_id TEXT PRIMARY KEY, display_name TEXT NOT NULL, slug TEXT NOT NULL, preferred_location_id TEXT NULL, group_by_date INTEGER NOT NULL DEFAULT 1, created_at INTEGER NOT NULL, archived INTEGER NOT NULL DEFAULT 0);
                    CREATE TABLE storage_locations (location_id TEXT PRIMARY KEY, display_name TEXT NOT NULL, kind TEXT NOT NULL, volume_guid TEXT NOT NULL, volume_serial TEXT NULL, volume_label TEXT NULL, filesystem TEXT NULL, last_mount_path TEXT NULL, relative_path TEXT NOT NULL, marker_id TEXT NOT NULL, marker_pending INTEGER NOT NULL DEFAULT 0, group_by_date INTEGER NOT NULL DEFAULT 1, is_selected INTEGER NOT NULL DEFAULT 0, last_health TEXT NOT NULL DEFAULT 'unknown', last_seen_at INTEGER NULL, last_capacity_bytes INTEGER NULL, last_free_bytes INTEGER NULL, created_at INTEGER NOT NULL);
                    CREATE TABLE user_folders (folder_id TEXT PRIMARY KEY, profile_id TEXT NOT NULL, display_name TEXT NOT NULL, disk_folder_name TEXT NOT NULL, kind TEXT NOT NULL, origin_device_id TEXT NULL, preferred_location_id TEXT NULL, group_by_date INTEGER NULL, created_at INTEGER NOT NULL, archived INTEGER NOT NULL DEFAULT 0);
                    CREATE TABLE paired_devices (device_id TEXT PRIMARY KEY, name TEXT NOT NULL, token_hash BLOB NOT NULL, active_folder_id TEXT NOT NULL, last_seen_at INTEGER NULL, revoked_at INTEGER NULL, created_at INTEGER NOT NULL);
                    CREATE TABLE media_assets (asset_id TEXT PRIMARY KEY, profile_id TEXT NOT NULL, folder_id TEXT NOT NULL, origin_device_id TEXT NULL, source_key TEXT NOT NULL, name TEXT NOT NULL, relative_path TEXT NOT NULL, album TEXT NOT NULL, mime_type TEXT NOT NULL, size INTEGER NOT NULL, sha256 TEXT NOT NULL, captured_at INTEGER NOT NULL, modified_at INTEGER NOT NULL, width INTEGER NULL, height INTEGER NULL, duration_ms INTEGER NULL, thumb_rel_path TEXT NULL, created_at INTEGER NOT NULL);
                    CREATE TABLE media_replicas (replica_id TEXT PRIMARY KEY, asset_id TEXT NOT NULL, location_id TEXT NOT NULL, file_path TEXT NOT NULL, write_stamp INTEGER NOT NULL, state TEXT NOT NULL, backed_up_at INTEGER NOT NULL, verified_at INTEGER NOT NULL, revision INTEGER NOT NULL, shared_from_replica_id TEXT NULL, UNIQUE(asset_id, location_id));
                    CREATE TABLE transfer_jobs (job_id TEXT PRIMARY KEY, owner_device_id TEXT NOT NULL, folder_id TEXT NULL, location_id TEXT NULL, size INTEGER NOT NULL, sha256 TEXT NOT NULL, received_bytes INTEGER NOT NULL, state TEXT NOT NULL, source_json TEXT NULL, final_path TEXT NULL, reused INTEGER NOT NULL DEFAULT 0, group_by_date INTEGER NULL, updated_at INTEGER NOT NULL);
                    CREATE TABLE copy_jobs (job_id TEXT PRIMARY KEY, asset_id TEXT NOT NULL, source_location_id TEXT NOT NULL, target_location_id TEXT NOT NULL, state TEXT NOT NULL, bytes_copied INTEGER NOT NULL DEFAULT 0, error TEXT NULL, created_at INTEGER NOT NULL, updated_at INTEGER NOT NULL, UNIQUE(asset_id, target_location_id));
                    INSERT INTO user_profiles VALUES ('{profileId}', 'Default Profile', 'default', NULL, 1, {now}, 0);
                    INSERT INTO storage_locations VALUES ('{locId}', 'Old Disk', 'fixed_disk', 'unknown:1', NULL, NULL, NULL, NULL, '.', '{Guid.NewGuid():D}', 1, 1, 1, 'disconnected', NULL, NULL, NULL, {now});
                    INSERT INTO user_folders VALUES ('{folderId}', '{profileId}', 'Phone', 'Device_abc', 'device_linked', NULL, NULL, NULL, {now}, 0);
                    INSERT INTO media_assets VALUES ('{assetId}', '{profileId}', '{folderId}', NULL, 'k:1', 'v1.jpg', 'DCIM/', 'Camera', 'image/jpeg', 123, '{new string('a', 64)}', {now}, {now}, NULL, NULL, NULL, NULL, {now});
                    INSERT INTO media_replicas VALUES ('{repId}', '{assetId}', '{locId}', 'a.jpg', 1, 'verified', {now}, {now}, 1, NULL);
                    PRAGMA user_version = 1;
                    """;
                cmd.ExecuteNonQuery();
            }

            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();

            await using var server = await PhaseZeroServer.StartAsync(root, IPAddress.Loopback, 0);
            Check(server.QueryGallery(new GalleryQuery()).Summary.TotalAssets == 1,
                "Schema v1->v2 upgrade must preserve existing media records.");
            Check(server.GetCopySummary().Queued == 0, "Upgraded copy_jobs table must be queryable.");

            Console.WriteLine("PASS: non-destructive SQLite schema v1 -> v2 upgrade preserves existing rows.");
        }
        finally
        {
            Cleanup(root);
        }
    }

    private static async Task Upload(HttpClient client, Guid destId, Guid opId, string key, string name, byte[] bytes, string sha)
    {
        var req = new
        {
            size = bytes.LongLength,
            sha256 = sha,
            media = new
            {
                key, name, relativePath = "DCIM/", album = "Camera", mimeType = "image/jpeg",
                capturedAt = 1767312000000L, modifiedAt = 1767312000000L,
                destinationId = destId, operationId = opId
            }
        };
        var created = await ReadJson(client.PostAsJsonAsync(Api + "/transfers", req), HttpStatusCode.Created);
        if (created.GetProperty("state").GetString() == "complete")
            return;
        using var chunk = new ByteArrayContent(bytes);
        await ReadJson(client.PutAsync(Api + $"/transfers/{opId}/chunks/0", chunk));
        await ReadJson(client.PostAsync(Api + $"/transfers/{opId}/complete", null));
    }

    private static HttpClient Client(PhaseZeroServer server, string? token)
    {
        var c = new HttpClient(new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            ServerCertificateCustomValidationCallback = (_, cert, _, _) => cert is not null &&
                CryptographicOperations.FixedTimeEquals(cert.GetCertHash(HashAlgorithmName.SHA256), Convert.FromHexString(server.CertificateFingerprint))
        }) { BaseAddress = new Uri($"https://127.0.0.1:{server.Port}") };
        if (token is not null)
            c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return c;
    }

    private static async Task<JsonElement> ReadJson(Task<HttpResponseMessage> task, HttpStatusCode expected = HttpStatusCode.OK)
    {
        using var resp = await task;
        Check(resp.StatusCode == expected, $"{resp.RequestMessage?.RequestUri?.AbsolutePath}: expected {expected}, received {resp.StatusCode}.");
        return await resp.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static async Task MoveDir(string from, string to)
    {
        for (var i = 0; ; i++)
        {
            try { Directory.Move(from, to); return; }
            catch (Exception e) when (i < 8 && e is (IOException or UnauthorizedAccessException)) { await Task.Delay(125); }
        }
    }

    private static void Cleanup(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); } catch { }
    }

    private static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
