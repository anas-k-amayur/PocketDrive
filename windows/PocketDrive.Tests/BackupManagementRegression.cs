using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using PocketDrive.Server;

internal static class BackupManagementRegression
{
    private const string Api = "/api/v1";

    public static async Task RunAll()
    {
        await TestDeleteSingleAndMultipleWithTombstonesAndIsolation();
        await TestDeleteDisconnectedDriveAndMultiReplicaSafety();
        await TestSharedDeduplicatedFileSafety();
        await TestCopyJobConflictAndRecopyAfterDelete();
        await TestMissingFileDetectionOfflineThumbAndCrashRecovery();
        await TestResumableUploadAndSchemaV2ToV3Migration();
        Console.WriteLine("PASS: all backup deletion, multi-replica, shared-file, disconnected refusal, missing-file, crash recovery, device isolation, resumable upload and v2->v3 DB migration checks.");
    }

    private static async Task TestDeleteSingleAndMultipleWithTombstonesAndIsolation()
    {
        var root = TempDir("DeleteBasic");
        var data = Path.Combine(root, "Data");
        var disk = Directory.CreateDirectory(Path.Combine(root, "Disk")).FullName;
        var b1 = RandomBytes(1024, 101);
        var b2 = RandomBytes(1024, 102);
        var b3 = RandomBytes(1024, 103);
        var bOther = RandomBytes(1024, 104);

        try
        {
            Guid locId, op1, op2, op3, opOther;
            string tokenA, tokenB;
            long revBeforeDelete;

            await using (var server = await PhaseZeroServer.StartAsync(data, IPAddress.Loopback, 0))
            {
                var loc = server.ConfigureStorage(disk, "Primary Drive");
                locId = loc.Id;

                using var anon = Client(server, null);
                var pA = await ReadJson(anon.PostAsJsonAsync(Api + "/pairing/verify", new { code = server.CreatePairingCode(), deviceName = "Phone A" }));
                var pB = await ReadJson(anon.PostAsJsonAsync(Api + "/pairing/verify", new { code = server.CreatePairingCode(), deviceName = "Phone B" }));
                tokenA = pA.GetProperty("token").GetString()!;
                tokenB = pB.GetProperty("token").GetString()!;
                using var cA = Client(server, tokenA);
                using var cB = Client(server, tokenB);

                op1 = Guid.NewGuid();
                op2 = Guid.NewGuid();
                op3 = Guid.NewGuid();
                opOther = Guid.NewGuid();
                await Upload(cA, locId, op1, "ext:1", "one.jpg", b1, Hash(b1));
                await Upload(cA, locId, op2, "ext:2", "two.jpg", b2, Hash(b2));
                await Upload(cA, locId, op3, "ext:3", "three.jpg", b3, Hash(b3));
                await Upload(cB, locId, opOther, "ext:1", "other.jpg", bOther, Hash(bOther));

                var initialManifest = await ReadJson(cA.GetAsync(Api + "/backup/manifest?after=0"));
                revBeforeDelete = initialManifest.GetProperty("nextRevision").GetInt64();
                var firstEntry = initialManifest.GetProperty("entries").EnumerateArray().First();
                Check(firstEntry.GetProperty("assetId").GetGuid() == op1 &&
                      firstEntry.GetProperty("locationId").GetGuid() == locId &&
                      firstEntry.GetProperty("locationName").GetString() == "Primary Drive",
                    "Manifest entries must include additive assetId, locationId and locationName fields.");

                // Device isolation: Phone B must NOT delete Phone A's replica.
                var crossDelete = await ReadJson(cB.PostAsJsonAsync(Api + "/backup/delete", new
                {
                    targets = new[] { new { replicaId = op1, locationId = locId } }
                }));
                Check(crossDelete.GetProperty("deletedCount").GetInt32() == 0 &&
                      crossDelete.GetProperty("notFoundCount").GetInt32() == 1 &&
                      crossDelete.GetProperty("results")[0].GetProperty("status").GetString() == "not_found",
                    "Device B must receive not_found attempting to delete Device A's backup.");

                // Empty/invalid requests must return 400.
                using (var emptyResp = await cA.PostAsJsonAsync(Api + "/backup/delete", new { targets = Array.Empty<object>() }))
                    Check(emptyResp.StatusCode == HttpStatusCode.BadRequest, "Empty delete targets must return 400.");

                // Delete single backed-up photo (op1).
                var singleDel = await ReadJson(cA.PostAsJsonAsync(Api + "/backup/delete", new
                {
                    targets = new[] { new { replicaId = op1, locationId = locId } }
                }));
                Check(singleDel.GetProperty("deletedCount").GetInt32() == 1 &&
                      singleDel.GetProperty("results")[0].GetProperty("fileRemoved").GetBoolean(),
                    "Single backup deletion failed.");
                Check(Directory.GetFiles(Path.Combine(disk, "PocketDrive", "Backups"), "one.jpg", SearchOption.AllDirectories).Length == 0,
                    "Deleted photo file must be removed from Windows storage.");

                // Idempotent retry returns already_deleted.
                var retryDel = await ReadJson(cA.PostAsJsonAsync(Api + "/backup/delete", new
                {
                    targets = new[] { new { replicaId = op1, locationId = locId } }
                }));
                Check(retryDel.GetProperty("results")[0].GetProperty("status").GetString() == "already_deleted",
                    "Retrying delete on already-deleted replica should report already_deleted.");

                // Delete multiple backed-up photos (op2, op3) in one batch.
                var batchDel = await ReadJson(cA.PostAsJsonAsync(Api + "/backup/delete", new
                {
                    targets = new[]
                    {
                        new { replicaId = op2, locationId = locId },
                        new { replicaId = op3, locationId = locId }
                    }
                }));
                Check(batchDel.GetProperty("deletedCount").GetInt32() == 2, "Batch delete should delete both items.");

                // Manifest incremental sync must emit 'deleted' tombstones.
                var delta = await ReadJson(cA.GetAsync(Api + $"/backup/manifest?after={revBeforeDelete}"));
                var tombstones = delta.GetProperty("entries").EnumerateArray()
                    .Where(e => e.GetProperty("state").GetString() == "deleted")
                    .ToArray();
                Check(tombstones.Length == 3 && tombstones.All(t => t.GetProperty("deletedAt").ValueKind == JsonValueKind.Number),
                    $"Expected 3 deleted tombstones with deletedAt, got {tombstones.Length}.");

                // Gallery, history, albums, and folder stats must exclude deleted items while preserving Phone B's item.
                var gallery = server.QueryGallery(new GalleryQuery());
                Check(gallery.Summary.TotalAssets == 1 && gallery.Items[0].AssetId == opOther,
                    "Gallery must exclude fully deleted assets and keep Phone B's asset.");
                var historyA = await ReadJson(cA.GetAsync(Api + "/backup/history"));
                Check(historyA.GetProperty("entries").GetArrayLength() == 0, "Backup history must exclude deleted items.");
                using (var dlDeleted = await cA.GetAsync(Api + $"/media/{op1}/download"))
                    Check(dlDeleted.StatusCode == HttpStatusCode.NotFound, "Deleted media must not be downloadable.");
                using (var verDeleted = await cA.PostAsJsonAsync(Api + "/backup/verify", new { id = op1, destinationId = locId }))
                    Check(verDeleted.StatusCode == HttpStatusCode.NotFound, "Deleted media must not pass verify.");

                // Re-uploading a deleted asset creates a new verified backup cleanly.
                var reOp = Guid.NewGuid();
                await Upload(cA, locId, reOp, "ext:1", "one.jpg", b1, Hash(b1));
                Check(Hash(await cA.GetByteArrayAsync(Api + $"/media/{reOp}/download")) == Hash(b1),
                    "Re-uploading previously deleted media must succeed.");
            }

            // Restart consistency check.
            await using (var restarted = await PhaseZeroServer.StartAsync(data, IPAddress.Loopback, 0))
            {
                var gallery = restarted.QueryGallery(new GalleryQuery());
                Check(gallery.Summary.TotalAssets == 2, $"Expected 2 surviving assets after restart (opOther + reOp), got {gallery.Summary.TotalAssets}.");
            }
        }
        finally
        {
            Cleanup(root);
        }
    }

    private static async Task TestDeleteDisconnectedDriveAndMultiReplicaSafety()
    {
        var root = TempDir("DeleteMultiReplica");
        var data = Path.Combine(root, "Data");
        var diskX = Directory.CreateDirectory(Path.Combine(root, "DiskX")).FullName;
        var diskY = Directory.CreateDirectory(Path.Combine(root, "DiskY")).FullName;
        var diskXMoved = diskX + "-offline";
        var payload = RandomBytes(4096, 202);
        var sha = Hash(payload);

        try
        {
            await using var server = await PhaseZeroServer.StartAsync(data, IPAddress.Loopback, 0);
            var locX = server.ConfigureStorage(diskX, "Disk X");
            var locY = server.ConfigureStorage(diskY, "Disk Y");
            server.SelectLocation(locX.Id);

            using var anon = Client(server, null);
            var paired = await ReadJson(anon.PostAsJsonAsync(Api + "/pairing/verify", new { code = server.CreatePairingCode(), deviceName = "Multi Phone" }));
            using var client = Client(server, paired.GetProperty("token").GetString()!);

            var opId = Guid.NewGuid();
            await Upload(client, locX.Id, opId, "ext:10", "dual.jpg", payload, sha);

            // Copy to Disk Y so the asset has 2 independent replicas.
            server.QueueCopyBatch(locX.Id, locY.Id, startImmediately: false);
            await server.RunCopyJobsToIdleAsync();

            var locsJson = await ReadJson(client.GetAsync(Api + $"/media/{opId}/locations"));
            var replicas = locsJson.GetProperty("locations").EnumerateArray().ToArray();
            Check(replicas.Length == 2, "Expected 2 replicas (Disk X and Disk Y).");
            var repX = replicas.Single(r => r.GetProperty("locationId").GetGuid() == locX.Id).GetProperty("replicaId").GetGuid();
            var repY = replicas.Single(r => r.GetProperty("locationId").GetGuid() == locY.Id).GetProperty("replicaId").GetGuid();

            // Disconnect Disk X -> delete request for Disk X must return unavailable and NOT delete DB record or file.
            await MoveDir(diskX, diskXMoved);
            server.RefreshStorageHealth();
            var offlineDel = await ReadJson(client.PostAsJsonAsync(Api + "/backup/delete", new
            {
                targets = new[] { new { replicaId = repX, locationId = locX.Id } }
            }));
            Check(offlineDel.GetProperty("unavailableCount").GetInt32() == 1 &&
                  offlineDel.GetProperty("deletedCount").GetInt32() == 0 &&
                  offlineDel.GetProperty("results")[0].GetProperty("status").GetString() == "unavailable",
                "Deleting on a disconnected drive must return unavailable without pretending success.");
            Check(server.GetAssetDetail(opId)!.Replicas.Count == 2, "Both replica DB rows must remain untouched after disconnected delete attempt.");
            Check(Directory.GetFiles(Path.Combine(diskXMoved, "PocketDrive", "Backups"), "dual.jpg", SearchOption.AllDirectories).Length == 1,
                "Disconnected drive file must remain untouched.");

            // Reconnect Disk X -> delete ONLY Disk X replica; Disk Y replica & bytes must stay intact!
            await MoveDir(diskXMoved, diskX);
            server.RefreshStorageHealth();
            var deleteXOnly = await ReadJson(client.PostAsJsonAsync(Api + "/backup/delete", new
            {
                targets = new[] { new { replicaId = repX, locationId = locX.Id } }
            }));
            Check(deleteXOnly.GetProperty("deletedCount").GetInt32() == 1 &&
                  deleteXOnly.GetProperty("results")[0].GetProperty("remainingReplicaCount").GetInt32() == 1,
                "Deleting Disk X replica should report 1 remaining replica.");
            Check(Directory.GetFiles(Path.Combine(diskX, "PocketDrive", "Backups"), "dual.jpg", SearchOption.AllDirectories).Length == 0,
                "Disk X file must be deleted.");
            Check(Directory.GetFiles(Path.Combine(diskY, "PocketDrive", "Backups"), "dual.jpg", SearchOption.AllDirectories).Length == 1,
                "Disk Y file must remain completely untouched.");
            Check(Hash(await client.GetByteArrayAsync(Api + $"/media/{opId}/download")) == sha,
                "Asset must remain downloadable from Disk Y after deleting Disk X replica.");
            Check(server.GetAssetDetail(opId)!.Replicas.Single().ReplicaId == repY,
                "Only Disk Y replica should remain visible in asset detail.");
        }
        finally
        {
            Cleanup(root);
        }
    }

    private static async Task TestSharedDeduplicatedFileSafety()
    {
        var root = TempDir("DeleteShared");
        var data = Path.Combine(root, "Data");
        var disk = Directory.CreateDirectory(Path.Combine(root, "Disk")).FullName;
        var payload = RandomBytes(2048, 303);
        var sha = Hash(payload);

        try
        {
            await using var server = await PhaseZeroServer.StartAsync(data, IPAddress.Loopback, 0);
            var loc = server.ConfigureStorage(disk, "Dedup Disk");
            using var anon = Client(server, null);
            var paired = await ReadJson(anon.PostAsJsonAsync(Api + "/pairing/verify", new { code = server.CreatePairingCode(), deviceName = "Dedup Phone" }));
            using var client = Client(server, paired.GetProperty("token").GetString()!);

            var op1 = Guid.NewGuid();
            var op2 = Guid.NewGuid();
            await Upload(client, loc.Id, op1, "ext:1", "first.jpg", payload, sha);
            // Upload duplicate bytes under different media key (shares physical file).
            var dupReq = new
            {
                size = payload.LongLength,
                sha256 = sha,
                media = new
                {
                    key = "ext:2", name = "second.jpg", relativePath = "DCIM/", album = "Camera",
                    mimeType = "image/jpeg", capturedAt = 1767312000000L, modifiedAt = 1767312000000L,
                    destinationId = loc.Id, operationId = op2
                }
            };
            await ReadJson(client.PostAsJsonAsync(Api + "/transfers", dupReq), HttpStatusCode.Created);
            var backupsDir = Path.Combine(disk, "PocketDrive", "Backups");
            Check(Directory.GetFiles(backupsDir, "*", SearchOption.AllDirectories).Length == 1,
                "Duplicate upload should share one physical file.");

            // Delete op1 (primary) -> physical file MUST be preserved because op2 still references it!
            var del1 = await ReadJson(client.PostAsJsonAsync(Api + "/backup/delete", new
            {
                targets = new[] { new { replicaId = op1, locationId = loc.Id } }
            }));
            Check(del1.GetProperty("deletedCount").GetInt32() == 1 &&
                  del1.GetProperty("results")[0].GetProperty("sharedFilePreserved").GetBoolean() &&
                  !del1.GetProperty("results")[0].GetProperty("fileRemoved").GetBoolean(),
                "Deleting primary shared replica must preserve the physical file.");
            Check(Directory.GetFiles(backupsDir, "*", SearchOption.AllDirectories).Length == 1,
                "Physical file must remain on disk while op2 exists.");
            Check(Hash(await client.GetByteArrayAsync(Api + $"/media/{op2}/download")) == sha,
                "Sibling replica op2 must still download cleanly.");

            // Delete op2 (last reference) -> physical file MUST now be deleted!
            var del2 = await ReadJson(client.PostAsJsonAsync(Api + "/backup/delete", new
            {
                targets = new[] { new { replicaId = op2, locationId = loc.Id } }
            }));
            Check(del2.GetProperty("deletedCount").GetInt32() == 1 &&
                  !del2.GetProperty("results")[0].GetProperty("sharedFilePreserved").GetBoolean() &&
                  del2.GetProperty("results")[0].GetProperty("fileRemoved").GetBoolean(),
                "Deleting the last referencing replica must remove the physical file.");
            Check(!Directory.Exists(backupsDir) || Directory.GetFiles(backupsDir, "*", SearchOption.AllDirectories).Length == 0,
                "No physical file should remain after deleting all shared replicas.");
        }
        finally
        {
            Cleanup(root);
        }
    }

    private static async Task TestCopyJobConflictAndRecopyAfterDelete()
    {
        var root = TempDir("DeleteRecopy");
        var data = Path.Combine(root, "Data");
        var diskX = Directory.CreateDirectory(Path.Combine(root, "DiskX")).FullName;
        var diskY = Directory.CreateDirectory(Path.Combine(root, "DiskY")).FullName;
        var payload = RandomBytes(4096, 404);
        var sha = Hash(payload);

        try
        {
            await using var server = await PhaseZeroServer.StartAsync(data, IPAddress.Loopback, 0);
            var locX = server.ConfigureStorage(diskX, "Disk X");
            var locY = server.ConfigureStorage(diskY, "Disk Y");
            server.SelectLocation(locX.Id);

            using var anon = Client(server, null);
            var paired = await ReadJson(anon.PostAsJsonAsync(Api + "/pairing/verify", new { code = server.CreatePairingCode(), deviceName = "Recopy Phone" }));
            using var client = Client(server, paired.GetProperty("token").GetString()!);

            var op = Guid.NewGuid();
            await Upload(client, locX.Id, op, "ext:1", "recopy.jpg", payload, sha);
            server.QueueCopyBatch(locX.Id, locY.Id, startImmediately: false);
            await server.RunCopyJobsToIdleAsync();

            var repY = server.GetAssetDetail(op)!.Replicas.Single(r => r.LocationId == locY.Id).ReplicaId;
            // Delete replica on Disk Y.
            var delY = await ReadJson(client.PostAsJsonAsync(Api + "/backup/delete", new
            {
                targets = new[] { new { replicaId = repY, locationId = locY.Id } }
            }));
            Check(delY.GetProperty("deletedCount").GetInt32() == 1, "Expected Disk Y replica to be deleted.");

            // Re-copy from Disk X -> Disk Y must recreate a verified replica cleanly.
            var queued = server.QueueCopyBatch(locX.Id, locY.Id, startImmediately: false);
            Check(queued == 1, "Re-copy after deletion should queue 1 job.");
            await server.RunCopyJobsToIdleAsync();
            Check(server.GetAssetDetail(op)!.Replicas.Count == 2, "Re-copied replica must appear again on Disk Y.");

            // Simulate an active 'copying' job referencing Disk Y -> deletion must return conflict.
            var dbPath = Path.Combine(data, "pocketdrive.db");
            using (var conn = new SqliteConnection($"Data Source={dbPath}"))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "UPDATE copy_jobs SET state = 'copying' WHERE asset_id = $aid AND target_location_id = $loc;";
                cmd.Parameters.AddWithValue("$aid", op.ToString("D"));
                cmd.Parameters.AddWithValue("$loc", locY.Id.ToString("D"));
                cmd.ExecuteNonQuery();
            }
            SqliteConnection.ClearAllPools();

            var repYNew = server.GetAssetDetail(op)!.Replicas.Single(r => r.LocationId == locY.Id).ReplicaId;
            var conflictDel = await ReadJson(client.PostAsJsonAsync(Api + "/backup/delete", new
            {
                targets = new[] { new { replicaId = repYNew, locationId = locY.Id } }
            }));
            Check(conflictDel.GetProperty("conflictCount").GetInt32() == 1 &&
                  conflictDel.GetProperty("results")[0].GetProperty("status").GetString() == "conflict",
                "Deleting a replica with an active copying job must return conflict.");
        }
        finally
        {
            Cleanup(root);
        }
    }

    private static async Task TestMissingFileDetectionOfflineThumbAndCrashRecovery()
    {
        var root = TempDir("MissingAndCrash");
        var data = Path.Combine(root, "Data");
        var disk = Directory.CreateDirectory(Path.Combine(root, "Disk")).FullName;
        var moved = disk + "-offline";
        var payload = RandomBytes(2048, 505);
        var sha = Hash(payload);
        var thumbBytes = new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46 };

        try
        {
            Guid locId, opGone, opCrashDeleted, opCrashKept;
            await using (var server = await PhaseZeroServer.StartAsync(data, IPAddress.Loopback, 0))
            {
                server.ThumbnailProvider = (_, _) => Task.FromResult<BackupThumbnail?>(new BackupThumbnail(thumbBytes, "image/jpeg"));
                var loc = server.ConfigureStorage(disk, "Health Disk");
                locId = loc.Id;

                using var anon = Client(server, null);
                var paired = await ReadJson(anon.PostAsJsonAsync(Api + "/pairing/verify", new { code = server.CreatePairingCode(), deviceName = "Health Phone" }));
                using var client = Client(server, paired.GetProperty("token").GetString()!);

                opGone = Guid.NewGuid();
                opCrashDeleted = Guid.NewGuid();
                opCrashKept = Guid.NewGuid();
                await Upload(client, locId, opGone, "ext:1", "gone.jpg", payload, sha);
                await Upload(client, locId, opCrashDeleted, "ext:2", "crash-del.jpg", RandomBytes(1024, 506), Hash(RandomBytes(1024, 506)));
                await Upload(client, locId, opCrashKept, "ext:3", "crash-keep.jpg", RandomBytes(1024, 507), Hash(RandomBytes(1024, 507)));
                _ = await server.GetAssetThumbnailAsync(opGone);

                // Disconnect drive -> download returns 503, cached thumbnail still served!
                await MoveDir(disk, moved);
                server.RefreshStorageHealth();
                using (var offlineDl = await client.GetAsync(Api + $"/media/{opGone}/download"))
                    Check(offlineDl.StatusCode == HttpStatusCode.ServiceUnavailable, "Disconnected drive download must return 503.");
                var thumb = await client.GetByteArrayAsync(Api + $"/media/{opGone}/thumbnail");
                Check(thumb.SequenceEqual(thumbBytes), "Cached thumbnail must be served while drive is disconnected.");

                // Reconnect drive and delete physical file directly -> download marks 'missing' and returns 404 (distinct from 503).
                await MoveDir(moved, disk);
                server.RefreshStorageHealth();
                var gonePath = Directory.GetFiles(Path.Combine(disk, "PocketDrive", "Backups"), "gone.jpg", SearchOption.AllDirectories).Single();
                File.Delete(gonePath);
                using (var missingDl = await client.GetAsync(Api + $"/media/{opGone}/download"))
                    Check(missingDl.StatusCode == HttpStatusCode.NotFound, "Missing file on connected drive must return 404 (not 503).");

                var mediaMissing = await ReadJson(client.GetAsync(Api + "/media?includeOffline=true&includeMissing=true"));
                Check(mediaMissing.GetProperty("entries").EnumerateArray().Any(e =>
                    e.GetProperty("id").GetGuid() == opGone && e.GetProperty("state").GetString() == "missing"),
                    "GET /media with includeMissing=true must include the missing replica.");

                // Simulate crash mid-delete: delete crash-del.jpg on disk, leave crash-keep.jpg on disk, set both to state='deleting'.
                var crashDelFile = Directory.GetFiles(Path.Combine(disk, "PocketDrive", "Backups"), "crash-del.jpg", SearchOption.AllDirectories).Single();
                File.Delete(crashDelFile);
            }

            using (var conn = new SqliteConnection($"Data Source={Path.Combine(data, "pocketdrive.db")}"))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "UPDATE media_replicas SET state = 'deleting', previous_state = 'verified' WHERE replica_id IN ($r1, $r2);";
                cmd.Parameters.AddWithValue("$r1", opCrashDeleted.ToString("D"));
                cmd.Parameters.AddWithValue("$r2", opCrashKept.ToString("D"));
                cmd.ExecuteNonQuery();
            }
            SqliteConnection.ClearAllPools();

            await using (var recovered = await PhaseZeroServer.StartAsync(data, IPAddress.Loopback, 0))
            {
                Check(recovered.GetAssetDetail(opCrashDeleted) is null,
                    "Crash-interrupted delete with absent file must finalize to 'deleted'.");
                var kept = recovered.GetAssetDetail(opCrashKept);
                Check(kept is not null && kept.Replicas.Single().State == "verified",
                    "Crash-interrupted delete with file still present must revert to previous_state ('verified').");
            }
        }
        finally
        {
            Cleanup(root);
        }
    }

    private static async Task TestResumableUploadAndSchemaV2ToV3Migration()
    {
        var root = TempDir("V2ToV3");
        var data = Path.Combine(root, "Data");
        var disk = Directory.CreateDirectory(Path.Combine(root, "Disk")).FullName;
        const int chunkSize = 4 * 1024 * 1024;
        var big = RandomBytes(chunkSize + 2048, 606);
        var sha = Hash(big);

        try
        {
            Guid locId;
            var opId = Guid.NewGuid();
            string token;
            await using (var server = await PhaseZeroServer.StartAsync(data, IPAddress.Loopback, 0))
            {
                locId = server.ConfigureStorage(disk, "Resume Disk").Id;
                using var anon = Client(server, null);
                var paired = await ReadJson(anon.PostAsJsonAsync(Api + "/pairing/verify", new { code = server.CreatePairingCode(), deviceName = "Folder Phone" }));
                token = paired.GetProperty("token").GetString()!;
                using var client = Client(server, token);

                var req = new
                {
                    size = big.LongLength,
                    sha256 = sha,
                    media = new
                    {
                        key = "ext:big", name = "clip.mp4", relativePath = "DCIM/Trips/", album = "Trips",
                        mimeType = "video/mp4", capturedAt = 1767312000000L, modifiedAt = 1767312000000L,
                        destinationId = locId, operationId = opId
                    }
                };
                await ReadJson(client.PostAsJsonAsync(Api + "/transfers", req), HttpStatusCode.Created);
                using var firstChunk = new ByteArrayContent(big[..chunkSize]);
                var status = await ReadJson(client.PutAsync(Api + $"/transfers/{opId}/chunks/0", firstChunk));
                Check(status.GetProperty("receivedBytes").GetInt64() == chunkSize, "Chunk 0 must commit 4 MiB.");
            }

            // Restart server and resume from chunk 1.
            await using (var restarted = await PhaseZeroServer.StartAsync(data, IPAddress.Loopback, 0))
            {
                using var client = Client(restarted, token);
                var resumed = await ReadJson(client.GetAsync(Api + $"/transfers/{opId}"));
                Check(resumed.GetProperty("receivedBytes").GetInt64() == chunkSize, "Committed offset lost across restart.");
                using var tailChunk = new ByteArrayContent(big[chunkSize..]);
                await ReadJson(client.PutAsync(Api + $"/transfers/{opId}/chunks/1", tailChunk));
                var done = await ReadJson(client.PostAsync(Api + $"/transfers/{opId}/complete", null));
                Check(done.GetProperty("state").GetString() == "complete", "Resumed folder upload failed to complete.");
            }

            // Explicit v2 -> v3 non-destructive schema migration check.
            var v2Dir = Path.Combine(root, "V2Db");
            Directory.CreateDirectory(v2Dir);
            var v2Path = Path.Combine(v2Dir, "pocketdrive.db");
            var profileId = Guid.NewGuid().ToString("D");
            var folderId = Guid.NewGuid().ToString("D");
            var lId = Guid.NewGuid().ToString("D");
            var assetId = Guid.NewGuid().ToString("D");
            var repId = Guid.NewGuid().ToString("D");
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            using (var conn = new SqliteConnection($"Data Source={v2Path}"))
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
                    CREATE TABLE transfer_jobs (job_id TEXT PRIMARY KEY, owner_device_id TEXT NOT NULL, folder_id TEXT NULL, location_id TEXT NULL, size INTEGER NOT NULL, sha256 TEXT NOT NULL, received_bytes INTEGER NOT NULL, state TEXT NOT NULL, source_json TEXT NULL, final_path TEXT NULL, reused INTEGER NOT NULL DEFAULT 0, group_by_date INTEGER NULL, shared_from_replica_id TEXT NULL, updated_at INTEGER NOT NULL);
                    CREATE TABLE copy_jobs (job_id TEXT PRIMARY KEY, asset_id TEXT NOT NULL, source_location_id TEXT NOT NULL, target_location_id TEXT NOT NULL, state TEXT NOT NULL, bytes_copied INTEGER NOT NULL DEFAULT 0, error TEXT NULL, created_at INTEGER NOT NULL, updated_at INTEGER NOT NULL, source_replica_id TEXT NULL, target_final_path TEXT NULL, target_replica_id TEXT NULL, group_by_date INTEGER NULL, batch_id TEXT NULL, skipped_duplicate INTEGER NOT NULL DEFAULT 0, UNIQUE(asset_id, target_location_id));
                    INSERT INTO user_profiles VALUES ('{profileId}', 'Default Profile', 'default', NULL, 1, {now}, 0);
                    INSERT INTO storage_locations VALUES ('{lId}', 'V2 Disk', 'fixed_disk', 'unknown:2', NULL, NULL, NULL, NULL, '.', '{Guid.NewGuid():D}', 1, 1, 1, 'disconnected', NULL, NULL, NULL, {now});
                    INSERT INTO user_folders VALUES ('{folderId}', '{profileId}', 'Phone', 'Device_v2', 'device_linked', NULL, NULL, NULL, {now}, 0);
                    INSERT INTO media_assets VALUES ('{assetId}', '{profileId}', '{folderId}', NULL, 'k:v2', 'v2.jpg', 'DCIM/', 'Camera', 'image/jpeg', 50, '{new string('b', 64)}', {now}, {now}, NULL, NULL, NULL, NULL, {now});
                    INSERT INTO media_replicas VALUES ('{repId}', '{assetId}', '{lId}', 'v2.jpg', 1, 'verified', {now}, {now}, 1, NULL);
                    PRAGMA user_version = 2;
                    """;
                cmd.ExecuteNonQuery();
            }
            SqliteConnection.ClearAllPools();

            await using var upgraded = await PhaseZeroServer.StartAsync(v2Dir, IPAddress.Loopback, 0);
            Check(upgraded.QueryGallery(new GalleryQuery()).Summary.TotalAssets == 1,
                "Schema v2->v3 upgrade must preserve all existing rows.");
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
                key, name, relativePath = "DCIM/Camera/", album = "Camera", mimeType = "image/jpeg",
                capturedAt = 1767312000000L, modifiedAt = 1767312000000L,
                destinationId = destId, operationId = opId
            }
        };
        var created = await ReadJson(client.PostAsJsonAsync(Api + "/transfers", req), HttpStatusCode.Created);
        if (created.GetProperty("state").GetString() == "complete") return;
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

    private static string TempDir(string label) => Path.Combine(Path.GetTempPath(), $"PocketDrive.{label}-" + Guid.NewGuid().ToString("N"));
    private static void Cleanup(string path) { try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); } catch { } }
    private static byte[] RandomBytes(int size, int seed) { var b = new byte[size]; new Random(seed).NextBytes(b); return b; }
    private static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    private static void Check(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
}
