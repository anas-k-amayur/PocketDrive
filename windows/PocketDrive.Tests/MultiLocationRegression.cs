using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using PocketDrive.Server;

internal static partial class MultiLocationRegression
{
    private const string Api = "/api/v1";

    public static async Task RunAll()
    {
        await TestLegacyPhase0Migration();
        await TestProfilesFoldersRePairingAndMultiLocation();
        await TestMarkerMismatchAndRelink();
        await TestPerDeviceRevokeAndConcurrency();
        await TestPhoneRecovery();
        Console.WriteLine("PASS: all Phases 1-3 migration, multi-profile/folder, multi-location, marker, offline cache, concurrency and per-device revoke checks.");
    }

    private static async Task TestLegacyPhase0Migration()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "PocketDrive.Migration-" + Guid.NewGuid().ToString("N"));
        var phase0 = Path.Combine(tempRoot, "Phase0");
        var data = Path.Combine(tempRoot, "Data");
        var diskRoot = Path.Combine(tempRoot, "SyntheticDisk");
        Directory.CreateDirectory(phase0);
        Directory.CreateDirectory(diskRoot);

        try
        {
            var serverId = Guid.NewGuid();
            var devId = Guid.NewGuid();
            var orphanOwner = Guid.NewGuid();
            var destId = Guid.NewGuid();
            var media1Id = Guid.NewGuid();
            var media2Id = Guid.NewGuid();
            var orphanMediaId = Guid.NewGuid();
            var transferId = Guid.NewGuid();

            var bytes = new byte[2048];
            new Random(42).NextBytes(bytes);
            var sha = Hash(bytes);
            var relFile = Path.Combine("PocketDrive", "Backups", "Device_" + devId.ToString("N")[..12], "Camera", "2026", "01", "photo.jpg");
            var absFile = Path.Combine(diskRoot, relFile);
            Directory.CreateDirectory(Path.GetDirectoryName(absFile)!);
            File.WriteAllBytes(absFile, bytes);
            var stamp = new FileInfo(absFile).LastWriteTimeUtc.Ticks;

            var orphanRel = Path.Combine("PocketDrive", "Backups", "Device_" + orphanOwner.ToString("N")[..12], "Camera", "orphan.jpg");
            var orphanAbs = Path.Combine(diskRoot, orphanRel);
            Directory.CreateDirectory(Path.GetDirectoryName(orphanAbs)!);
            File.WriteAllBytes(orphanAbs, bytes);
            var orphanStamp = new FileInfo(orphanAbs).LastWriteTimeUtc.Ticks;

            var tokenBytes = RandomNumberGenerator.GetBytes(32);
            var tokenHex = Convert.ToHexStringLower(tokenBytes);
            var tokenHash = SHA256.HashData(tokenBytes);

            // Resolve real volume GUID for the synthetic test disk folder.
            var mount = Path.GetPathRoot(diskRoot)!;
            var volBuf = new System.Text.StringBuilder(64);
            GetVolumeNameForVolumeMountPoint(mount, volBuf, volBuf.Capacity);
            var volumeGuid = volBuf.ToString();
            var relRoot = Path.GetRelativePath(mount, diskRoot);

            File.WriteAllText(Path.Combine(phase0, "server.json"), JsonSerializer.Serialize(new { Id = serverId }));
            File.WriteAllText(Path.Combine(phase0, "devices.json"), JsonSerializer.Serialize(new[]
            {
                new { Id = devId, Name = "Legacy Phone", TokenHash = tokenHash }
            }));
            File.WriteAllText(Path.Combine(phase0, "backup-destinations.json"), JsonSerializer.Serialize(new
            {
                Selected = destId,
                Destinations = new[]
                {
                    new { Id = destId, Volume = volumeGuid, RelativePath = relRoot, Name = "Legacy Disk", GroupByDate = (bool?)true }
                }
            }));

            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            WriteLegacyMedia(phase0, devId, destId, media1Id, "primary:1", "photo.jpg", relFile, sha, bytes.LongLength, stamp, 1, now);
            // Shared dedup record pointing at the exact same physical file.
            WriteLegacyMedia(phase0, devId, destId, media2Id, "primary:2", "photo-dup.jpg", relFile, sha, bytes.LongLength, stamp, 2, now + 10);
            // Orphaned owner with no entry in devices.json (must NOT be lost!).
            WriteLegacyMedia(phase0, orphanOwner, destId, orphanMediaId, "primary:9", "orphan.jpg", orphanRel, sha, bytes.LongLength, orphanStamp, 3, now + 20);

            File.WriteAllText(Path.Combine(phase0, transferId.ToString("N") + ".transfer.json"), JsonSerializer.Serialize(new
            {
                Id = transferId,
                Owner = devId,
                Size = 4096L,
                Sha256 = sha,
                ReceivedBytes = 0L,
                State = "uploading"
            }));

            string fingerprint;
            await using (var server = await PhaseZeroServer.StartAsync(data, IPAddress.Loopback, 0, phase0))
            {
                fingerprint = server.CertificateFingerprint;
                Check(server.ServerId == serverId.ToString("D"), "Migrated serverId did not match legacy server.json.");
                Check(server.MigrationReport.Performed && server.MigrationReport.CopiedFromPhase0,
                    "Expected non-destructive copy and SQLite migration from Phase0.");
                Check(server.MigrationReport.LocationsImported == 1 && server.MigrationReport.DevicesImported == 1 &&
                      server.MigrationReport.FoldersImported == 2 && server.MigrationReport.AssetsImported == 3 &&
                      server.MigrationReport.ReplicasImported == 3 && server.MigrationReport.TransfersImported == 1,
                    "Migration counts did not match synthetic Phase0 fixtures.");
                Check(File.Exists(Path.Combine(phase0, "devices.json")) && File.Exists(Path.Combine(phase0, media1Id.ToString("N") + ".media.json")),
                    "Original Phase0 files must remain untouched after non-destructive migration.");
                Check(server.MigrationReport.SnapshotDirectory is not null &&
                      Directory.Exists(Path.Combine(data, server.MigrationReport.SnapshotDirectory)),
                    "Migration snapshot backup directory was not created.");
                Check(File.Exists(Path.Combine(diskRoot, @"PocketDrive\Metadata\destination.json")),
                    "Lazy destination marker should be written once legacy location mounts.");

                var gallery = server.QueryGallery(new GalleryQuery(Limit: 50));
                Check(gallery.Summary.TotalAssets == 3 && gallery.Summary.AvailableAssets == 3,
                    "All migrated assets including orphaned owner must appear as available.");

                using var client = CreateClient(server, fingerprint, tokenHex);
                var storage = await ReadJson(client.GetAsync(Api + "/storage"));
                Check(storage.GetProperty("id").GetGuid() == destId && storage.GetProperty("available").GetBoolean(),
                    "Migrated storage location ID changed or became unavailable.");
                var manifest = await ReadJson(client.GetAsync(Api + "/backup/manifest?after=0"));
                Check(manifest.GetProperty("entries").GetArrayLength() == 2 &&
                      manifest.GetProperty("nextRevision").GetInt64() == 2,
                    "Legacy device manifest should retain exact entries and revisions.");
                var dl = await client.GetByteArrayAsync(Api + $"/media/{media1Id}/download");
                Check(Hash(dl) == sha, "Migrated media download hash mismatch.");
            }

            // Re-open to verify migration is idempotent.
            await using (var restarted = await PhaseZeroServer.StartAsync(data, IPAddress.Loopback, 0, phase0))
            {
                Check(!restarted.MigrationReport.Performed, "Migration should run only once.");
                Check(restarted.QueryGallery(new GalleryQuery()).Summary.TotalAssets == 3,
                    "Migrated records disappeared after restart.");
            }

            Console.WriteLine("PASS: non-destructive Phase0 -> SQLite migration preserves all IDs, tokens, dedup links, orphaned records, revisions, and originals.");
        }
        finally
        {
            CleanupDir(tempRoot);
        }
    }

    private static async Task TestProfilesFoldersRePairingAndMultiLocation()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "PocketDrive.Multi-" + Guid.NewGuid().ToString("N"));
        var data = Path.Combine(tempRoot, "Data");
        var locA = Directory.CreateDirectory(Path.Combine(tempRoot, "DiskA")).FullName;
        var locB = Directory.CreateDirectory(Path.Combine(tempRoot, "DiskB")).FullName;
        var payload = new byte[1024];
        new Random(123).NextBytes(payload);
        var sha = Hash(payload);
        var thumbBytes = new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46 };

        try
        {
            await using var server = await PhaseZeroServer.StartAsync(data, IPAddress.Loopback, 0);
            server.ThumbnailProvider = (_, _) => Task.FromResult<BackupThumbnail?>(new BackupThumbnail(thumbBytes, "image/jpeg"));

            // Unconfigured desktop state must NOT auto-create internal full media storage.
            var initialStorage = server.GetStorage();
            Check(initialStorage.Id == Guid.Empty && !initialStorage.Available && initialStorage.Health == "unconfigured",
                "Fresh server should start unconfigured rather than storing media internally.");

            var profileA = server.CreateProfile("Anas");
            var profileB = server.CreateProfile("Family");
            server.RenameProfile(profileB.ProfileId, "Family Archive");

            var locAInfo = server.ConfigureStorage(locA, "External X");
            Check(locAInfo.Health == LocationHealth.Available, "DiskA should be available.");

            // Pair Phone 1 into Profile A.
            var pairSession1 = server.CreatePairingSession(targetProfileId: profileA.ProfileId);
            using var anon = CreateClient(server, server.CertificateFingerprint, null);
            var paired1 = await ReadJson(anon.PostAsJsonAsync(Api + "/pairing/verify", new { code = pairSession1.Token, deviceName = "Pixel 9" }));
            var token1 = paired1.GetProperty("token").GetString()!;
            var dev1Id = paired1.GetProperty("deviceId").GetGuid();

            using var client1 = CreateClient(server, server.CertificateFingerprint, token1);
            var folderResp1 = await ReadJson(client1.GetAsync(Api + "/folders"));
            var folder1Id = folderResp1.GetProperty("folders").EnumerateArray().Single().GetProperty("folderId").GetGuid();
            server.RenameFolder(folder1Id, "Anas Phone");

            // Upload item 1 to DiskA.
            var op1 = Guid.NewGuid();
            await UploadMedia(client1, locAInfo.Id, op1, "ext:100", "sunset.jpg", "Camera", payload, sha);

            // Wait briefly for async thumbnail warm-up (or trigger once explicitly).
            var cachedThumb = await server.GetAssetThumbnailAsync(op1);
            Check(cachedThumb is not null && cachedThumb.Bytes.SequenceEqual(thumbBytes), "Thumbnail should be cached locally.");

            // Simulate DiskA disconnecting via folder rename (fixed-drive test simulation).
            var locAMoved = locA + "-offline";
            await MoveFixture(locA, locAMoved);
            server.RefreshStorageHealth();

            // Gallery metadata & cached thumbnail MUST remain available even with ALL external drives offline!
            var offlineGallery = server.QueryGallery(new GalleryQuery(Availability: "offline"));
            Check(offlineGallery.TotalMatched == 1 && offlineGallery.Summary.OfflineAssets == 1 &&
                  offlineGallery.Summary.MissingAssets == 0 && offlineGallery.Items[0].HasCachedThumbnail,
                "Disconnected disk must mark items offline (not missing) and preserve cached metadata & thumbnail flag.");
            var offlineThumb = await client1.GetByteArrayAsync(Api + $"/media/{op1}/thumbnail");
            Check(offlineThumb.SequenceEqual(thumbBytes), "Cached thumbnail must be served even when all drives are disconnected.");
            var offlineLocations = await ReadJson(client1.GetAsync(Api + "/storage/locations"));
            Check(offlineLocations.GetProperty("locations").EnumerateArray().Single().GetProperty("health").GetString() == "folder_missing",
                "Expected folder_missing health when volume is mounted but folder was moved.");

            // Switch active location to DiskB while DiskA is offline.
            var locBInfo = server.ConfigureStorage(locB, "Backup Drive Y");
            Check(locBInfo.Id != locAInfo.Id, "DiskB must have its own independent location ID.");
            // Uploading using DiskA's ID while DiskB is active must return 409 Conflict (destination changed).
            var staleReq = new
            {
                size = payload.LongLength,
                sha256 = sha,
                media = new
                {
                    key = "ext:101", name = "stale.jpg", relativePath = "DCIM/", album = "Camera",
                    mimeType = "image/jpeg", capturedAt = 1767312000000L, modifiedAt = 1767312000000L,
                    destinationId = locAInfo.Id, operationId = Guid.NewGuid()
                }
            };
            using (var staleResp = await client1.PostAsJsonAsync(Api + "/transfers", staleReq))
                Check(staleResp.StatusCode == HttpStatusCode.Conflict, "Upload targeting non-active destination should return 409.");

            // Upload new item to DiskB; verify DiskA record is untouched.
            var opB = Guid.NewGuid();
            await UploadMedia(client1, locBInfo.Id, opB, "ext:200", "morning.jpg", "Camera", payload, sha);

            var locsAfterB = server.ListLocations(refreshHealth: false);
            Check(locsAfterB.Count == 2 && locsAfterB.Single(l => l.Id == locAInfo.Id).ReplicaCount == 1 &&
                  locsAfterB.Single(l => l.Id == locBInfo.Id).ReplicaCount == 1,
                "DiskA and DiskB must maintain independent backup records.");

            // Move folder across profiles (no disk files moved!).
            server.MoveFolderToProfile(folder1Id, profileB.ProfileId);
            Check(server.QueryGallery(new GalleryQuery(ProfileId: profileB.ProfileId)).TotalMatched == 2,
                "Moving folder to another profile must update metadata without losing records.");

            // Reconnect DiskA and switch back to it.
            await MoveFixture(locAMoved, locA);
            server.SelectLocation(locAInfo.Id);
            server.RefreshStorageHealth();
            var reconnected = server.ListLocations(false).Single(l => l.Id == locAInfo.Id);
            Check(reconnected.Health == LocationHealth.Available, "Reconnected DiskA should verify marker and become available.");

            // Revoke Phone 1 and re-pair Phone 1B linked to the EXISTING folder1Id -> must deduplicate!
            Check(server.RevokeDevice(dev1Id), "Expected single-device revoke to succeed.");
            var repairSession = server.CreatePairingSession(targetFolderId: folder1Id);
            var paired2 = await ReadJson(anon.PostAsJsonAsync(Api + "/pairing/verify", new { code = repairSession.Token, deviceName = "Pixel 9 Reset" }));
            using var client2 = CreateClient(server, server.CertificateFingerprint, paired2.GetProperty("token").GetString()!);

            var dupOp = Guid.NewGuid();
            var dupResp = await ReadJson(client2.PostAsJsonAsync(Api + "/transfers", new
            {
                size = payload.LongLength,
                sha256 = sha,
                media = new
                {
                    key = "ext:100", name = "sunset.jpg", relativePath = "DCIM/", album = "Camera",
                    mimeType = "image/jpeg", capturedAt = 1767312000000L, modifiedAt = 1767312000000L,
                    destinationId = locAInfo.Id, operationId = dupOp
                }
            }), HttpStatusCode.Created);
            Check(dupResp.GetProperty("state").GetString() == "complete",
                "Re-paired phone linked to existing folder must recognize and deduplicate existing backup on reconnected DiskA.");
            Check(Directory.GetFiles(Path.Combine(locA, "PocketDrive", "Backups"), "*", SearchOption.AllDirectories).Length == 1,
                "Reconnected DiskA must NOT contain a duplicate file copy.");

            var assetLocs = await ReadJson(client2.GetAsync(Api + $"/media/{op1}/locations"));
            Check(assetLocs.GetProperty("locations").GetArrayLength() == 1, "Expected 1 location replica on op1.");

            Console.WriteLine("PASS: unconfigured desktop safety, multi-profile/folder management, offline gallery & thumbnail cache, multi-location independence, reconnect dedup, and re-pair folder linking.");
        }
        finally
        {
            CleanupDir(tempRoot);
        }
    }

    private static async Task TestMarkerMismatchAndRelink()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "PocketDrive.Marker-" + Guid.NewGuid().ToString("N"));
        var data = Path.Combine(tempRoot, "Data");
        var disk = Directory.CreateDirectory(Path.Combine(tempRoot, "Disk")).FullName;
        var moved = Path.Combine(tempRoot, "DiskMoved");

        try
        {
            await using var server = await PhaseZeroServer.StartAsync(data, IPAddress.Loopback, 0);
            var loc = server.ConfigureStorage(disk, "Removable Test");
            var markerPath = Path.Combine(disk, @"PocketDrive\Metadata\destination.json");
            Check(File.Exists(markerPath), "destination.json marker must be created on configure.");

            // Tamper with marker -> must detect MarkerMismatch and block writes.
            File.WriteAllText(markerPath, "{\"schemaVersion\":1,\"destinationId\":\"00000000-0000-0000-0000-000000000001\",\"markerId\":\"00000000-0000-0000-0000-000000000002\"}");
            Check(!server.VerifyLocationMarker(loc.Id), "Tampered marker must fail verification.");
            Check(server.GetStorage().Health == "marker_mismatch" && !server.GetStorage().Available,
                "Marker mismatch must mark storage unavailable to prevent writes.");

            // Relink without explicit confirmation must throw.
            var rejected = false;
            try { server.RelinkLocation(loc.Id, disk, trustMarkerOrVolumeChange: false); }
            catch (IOException) { rejected = true; }
            Check(rejected, "Relinking with mismatched marker must require explicit confirmation.");

            // Relink with explicit confirmation repairs marker and restores availability.
            var repaired = server.RelinkLocation(loc.Id, disk, trustMarkerOrVolumeChange: true);
            Check(repaired.Health == LocationHealth.Available, "Confirmed relink should restore location health.");

            // Move folder with valid marker -> Configure auto-relinks and reuses the same location ID!
            await MoveFixture(disk, moved);
            var relinked = server.ConfigureStorage(moved);
            Check(relinked.Id == loc.Id && relinked.Health == LocationHealth.Available,
                "Moving a folder with a valid destination.json marker should reuse the existing location ID.");

            Console.WriteLine("PASS: destination.json marker mismatch protection, explicit relink confirmation, and moved-folder auto-relink.");
        }
        finally
        {
            CleanupDir(tempRoot);
        }
    }

    private static async Task TestPerDeviceRevokeAndConcurrency()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "PocketDrive.Conc-" + Guid.NewGuid().ToString("N"));
        var data = Path.Combine(tempRoot, "Data");
        var disk = Directory.CreateDirectory(Path.Combine(tempRoot, "Disk")).FullName;

        try
        {
            await using var server = await PhaseZeroServer.StartAsync(data, IPAddress.Loopback, 0);
            server.ConfigureStorage(disk, "Concurrent Disk");

            using var anon = CreateClient(server, server.CertificateFingerprint, null);
            var p1 = await ReadJson(anon.PostAsJsonAsync(Api + "/pairing/verify", new { code = server.CreatePairingCode(), deviceName = "Phone A" }));
            var p2 = await ReadJson(anon.PostAsJsonAsync(Api + "/pairing/verify", new { code = server.CreatePairingCode(), deviceName = "Phone B" }));
            using var c1 = CreateClient(server, server.CertificateFingerprint, p1.GetProperty("token").GetString()!);
            using var c2 = CreateClient(server, server.CertificateFingerprint, p2.GetProperty("token").GetString()!);

            // Concurrent read/write stress against SQLite WAL.
            var tasks = Enumerable.Range(0, 12).Select(i => Task.Run(async () =>
            {
                var client = i % 2 == 0 ? c1 : c2;
                await ReadJson(client.GetAsync(Api + "/backup/status"));
                await ReadJson(client.GetAsync(Api + "/storage/locations"));
                _ = server.QueryGallery(new GalleryQuery(Limit: 20));
            }));
            await Task.WhenAll(tasks);

            // Revoking Phone A must NOT affect Phone B.
            Check(server.RevokeDevice(p1.GetProperty("deviceId").GetGuid()), "Revoking Phone A should succeed.");
            using (var r1 = await c1.GetAsync(Api + "/storage"))
                Check(r1.StatusCode == HttpStatusCode.Unauthorized, "Revoked Phone A must be rejected.");
            using (var r2 = await c2.GetAsync(Api + "/storage"))
                Check(r2.StatusCode == HttpStatusCode.OK, "Phone B must stay authorized after revoking Phone A.");

            // Phone A's device folder remains visible in desktop folder manager.
            Check(server.ListFolders().Count == 2, "Revoking a device must preserve its folder metadata.");

            Console.WriteLine("PASS: SQLite concurrency and per-device revocation isolation.");
        }
        finally
        {
            CleanupDir(tempRoot);
        }
    }

    private static async Task UploadMedia(HttpClient client, Guid destId, Guid opId, string key, string name, string album, byte[] bytes, string sha)
    {
        var req = new
        {
            size = bytes.LongLength,
            sha256 = sha,
            media = new
            {
                key,
                name,
                relativePath = "DCIM/" + album + "/",
                album,
                mimeType = "image/jpeg",
                capturedAt = 1767312000000L,
                modifiedAt = 1767312000000L,
                destinationId = destId,
                operationId = opId
            }
        };
        await ReadJson(client.PostAsJsonAsync(Api + "/transfers", req), HttpStatusCode.Created);
        using var chunk = new ByteArrayContent(bytes);
        await ReadJson(client.PutAsync(Api + $"/transfers/{opId}/chunks/0", chunk));
        await ReadJson(client.PostAsync(Api + $"/transfers/{opId}/complete", null));
    }

    private static void WriteLegacyMedia(string dir, Guid owner, Guid destId, Guid id, string key, string name,
        string filePath, string sha, long size, long stamp, long revision, long ts)
    {
        File.WriteAllText(Path.Combine(dir, id.ToString("N") + ".media.json"), JsonSerializer.Serialize(new
        {
            Owner = owner,
            DestinationId = destId,
            Entry = new
            {
                Id = id, Key = key, Name = name, RelativePath = "DCIM/", Album = "Camera", MimeType = "image/jpeg",
                CapturedAt = 1767312000000L, ModifiedAt = 1767312000000L, Size = size, Sha256 = sha,
                VerifiedAt = ts, State = "verified", BackedUpAt = ts
            },
            FilePath = filePath,
            WriteStamp = stamp,
            Revision = revision
        }));
    }

    private static HttpClient CreateClient(PhaseZeroServer server, string fingerprint, string? token)
    {
        var client = new HttpClient(new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            ServerCertificateCustomValidationCallback = (_, cert, _, _) => cert is not null &&
                CryptographicOperations.FixedTimeEquals(
                    cert.GetCertHash(HashAlgorithmName.SHA256), Convert.FromHexString(fingerprint))
        })
        {
            BaseAddress = new Uri($"https://127.0.0.1:{server.Port}")
        };
        if (token is not null)
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static async Task<JsonElement> ReadJson(Task<HttpResponseMessage> task, HttpStatusCode expected = HttpStatusCode.OK)
    {
        using var resp = await task;
        Check(resp.StatusCode == expected, $"{resp.RequestMessage?.RequestUri?.AbsolutePath}: expected {expected}, received {resp.StatusCode}.");
        return await resp.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static async Task MoveFixture(string from, string to)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                Directory.Move(from, to);
                return;
            }
            catch (Exception error) when (attempt < 8 && error is (IOException or UnauthorizedAccessException) &&
                (error.HResult & 0xffff) is 5 or 32 or 33)
            {
                await Task.Delay(125);
            }
        }
    }

    private static void CleanupDir(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch { }
    }

    private static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true, EntryPoint = "GetVolumeNameForVolumeMountPointW")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool GetVolumeNameForVolumeMountPoint(string root, System.Text.StringBuilder volume, int capacity);
}
