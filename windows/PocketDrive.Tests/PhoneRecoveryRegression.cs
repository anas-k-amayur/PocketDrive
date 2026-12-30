using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using PocketDrive.Server;

internal static partial class MultiLocationRegression
{
    private static async Task TestPhoneRecovery()
    {
        var root = Directory.CreateTempSubdirectory("PocketDrive.Recovery-").FullName;
        var state = Path.Combine(root, "Data");
        var disk = Directory.CreateDirectory(Path.Combine(root, "SyntheticDisk")).FullName;
        var data = new byte[1024];
        new Random(52).NextBytes(data);
        var digest = Hash(data);
        var asset = Guid.NewGuid();
        string oldToken, newToken;
        Guid device, folder, profile;
        static Task<HttpResponseMessage> Scan(HttpClient client, PairingSession session) =>
            client.PostAsJsonAsync(Api + "/pairing/verify", new { code = session.Token, deviceName = "Same model" });
        static async Task ExpectRejected(HttpClient client, PairingSession session)
        {
            using var result = await Scan(client,session);
            Check(result.StatusCode == HttpStatusCode.Unauthorized, "Stale or consumed recovery QR accepted.");
        }
        static async Task ExpectAccess(HttpClient client, HttpStatusCode status)
        {
            using var result = await client.GetAsync(Api + "/folders");
            Check(result.StatusCode == status, "Incorrect authorization after recovery.");
        }
        static void ExpectInvalid(Action issue)
        {
            try { issue(); }
            catch (ArgumentException) { return; }
            throw new Exception("Invalid recovery target accepted.");
        }

        try
        {
            await using (var server = await PhaseZeroServer.StartAsync(state,IPAddress.Loopback,0))
            {
                var destination = server.ConfigureStorage(disk,"Synthetic");
                profile = server.CreateProfile("Original").ProfileId;
                var otherProfile = server.CreateProfile("Other").ProfileId;
                using var anon = CreateClient(server,server.CertificateFingerprint,null);
                var first = await ReadJson(Scan(anon,server.CreatePairingSession(targetProfileId:profile)));
                oldToken = first.GetProperty("token").GetString()!;
                device = first.GetProperty("deviceId").GetGuid();
                folder = server.GetTrustedDevices().Single().ActiveFolderId;
                server.RenameDevice(device,"Original name");
                var second = await ReadJson(Scan(anon,server.CreatePairingSession(targetProfileId:otherProfile)));
                var other = second.GetProperty("deviceId").GetGuid();
                var otherFolder = server.GetTrustedDevices().Single(d => d.DeviceId == other).ActiveFolderId;
                Check(folder != otherFolder && device != other,"Same-name phones were implicitly linked.");
                using var previous = CreateClient(server,server.CertificateFingerprint,oldToken);
                using var unrelated = CreateClient(server,server.CertificateFingerprint,second.GetProperty("token").GetString()!);
                await UploadMedia(previous,destination.Id,asset,"ext:1","test.jpg","Synthetic",data,digest);
                await UploadMedia(unrelated,destination.Id,Guid.NewGuid(),"ext:1","test.jpg","Synthetic",data,digest);

                PairingSession Recover() => server.CreateRecoverySession(device,folder,profile);
                ExpectInvalid(() => server.CreateRecoverySession(device,otherFolder,otherProfile));
                ExpectInvalid(() => server.CreateRecoverySession(device,folder,otherProfile));
                var canceled = Recover();
                server.CancelPairingSession();
                await ExpectRejected(anon,canceled);
                var archived = Recover();
                server.ArchiveFolder(folder,true);
                await ExpectRejected(anon,archived);
                ExpectInvalid(() => Recover());
                server.ArchiveFolder(folder,false);
                var moved = Recover();
                server.MoveFolderToProfile(folder,otherProfile);
                await ExpectRejected(anon,moved);
                server.MoveFolderToProfile(folder,profile);
                var reassigned = Recover();
                server.AssignDeviceFolder(device,otherFolder);
                server.AssignDeviceFolder(device,folder);
                await ExpectRejected(anon,reassigned);

                var recovery = Recover();
                await ExpectAccess(previous,HttpStatusCode.OK);
                // Only one of two simultaneous scans may rotate this credential.
                var scans = await Task.WhenAll(Scan(anon,recovery), Scan(anon,recovery));
                using var rejected = scans.Single(r => r.StatusCode == HttpStatusCode.Unauthorized);
                using var accepted = scans.Single(r => r.StatusCode == HttpStatusCode.OK);
                var replacement = await accepted.Content.ReadFromJsonAsync<JsonElement>();
                newToken = replacement.GetProperty("token").GetString()!;
                Check(replacement.GetProperty("deviceId").GetGuid() == device && newToken != oldToken,
                    "Recovery must rotate only the credential.");
                await ExpectRejected(anon,recovery);
                await ExpectAccess(previous,HttpStatusCode.Unauthorized);
                await ExpectAccess(unrelated,HttpStatusCode.OK);
                using var current = CreateClient(server,server.CertificateFingerprint,newToken);
                var assigned = (await ReadJson(current.GetAsync(Api + "/folders"))).GetProperty("folders").EnumerateArray().Single();
                Check(assigned.GetProperty("profileId").GetGuid() == profile && assigned.GetProperty("folderId").GetGuid() == folder,
                    "Recovery changed the authorized scope.");
                var manifest = await ReadJson(current.GetAsync(Api + "/backup/manifest?after=0&reconcile=true"));
                var entry = manifest.GetProperty("entries").EnumerateArray().Single();
                Check(entry.GetProperty("id").GetGuid() == asset && entry.GetProperty("folderId").GetGuid() == folder &&
                    entry.GetProperty("sha256").GetString() == digest && entry.GetProperty("state").GetString() == "verified",
                    "Reinstalled client could not rebuild its verified manifest.");
                var disconnected = Path.Combine(root, "Disconnected");
                await MoveFixture(disk, disconnected);
                server.RefreshStorageHealth();
                var route = Api + $"/backup/manifest?locationId={destination.Id}&after=0&reconcile=false";
                var ordinary = await ReadJson(current.GetAsync(route));
                Check(!ordinary.GetProperty("available").GetBoolean() && ordinary.GetProperty("entries").GetArrayLength()==0,
                    "Legacy disconnected manifest changed.");
                var cached = await ReadJson(current.GetAsync(route + "&allowCached=true"));
                Check(!cached.GetProperty("available").GetBoolean() && cached.GetProperty("metadataOnly").GetBoolean() &&
                    cached.GetProperty("entries").EnumerateArray().Single().GetProperty("id").GetGuid()==asset &&
                    cached.GetProperty("nextRevision").GetInt64()>0,"Cached drive did not recover strictly scoped history.");
                await MoveFixture(disconnected, disk);
                server.RefreshStorageHealth();
                Check(server.DeviceCount == 2 && server.ListFolders().Count == 2 &&
                    server.QueryGallery(new GalleryQuery(FolderId:folder)).TotalMatched == 1 &&
                    server.GetTrustedDevices().Single(d => d.DeviceId == device).Name == "Original name",
                    "Recovery created a device, folder, or asset, or lost the PC name.");
            }

            await using (var restarted = await PhaseZeroServer.StartAsync(state,IPAddress.Loopback,0))
            {
                using var invalid = CreateClient(restarted,restarted.CertificateFingerprint,oldToken);
                using var current = CreateClient(restarted,restarted.CertificateFingerprint,newToken);
                using var anon = CreateClient(restarted,restarted.CertificateFingerprint,null);
                await ExpectAccess(invalid,HttpStatusCode.Unauthorized);
                await ExpectAccess(current,HttpStatusCode.OK);
                var outstanding = restarted.CreateRecoverySession(device,folder,profile);
                Check(restarted.RevokeDevice(device), "Revoke after restart failed.");
                await ExpectRejected(anon,outstanding);
                ExpectInvalid(() => restarted.CreateRecoverySession(device,folder,profile));
                await ExpectAccess(current,HttpStatusCode.Unauthorized);
                Check(restarted.QueryGallery(new GalleryQuery(FolderId:folder)).TotalMatched == 1,
                    "Revocation damaged the original backup.");
            }
            Console.WriteLine("PASS: reinstalled phone recovery, old access invalidation, scope guards, single-use race, verified history and restart.");
        }
        finally { CleanupDir(root); }
    }
}
