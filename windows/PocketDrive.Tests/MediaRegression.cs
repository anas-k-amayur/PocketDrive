using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using PocketDrive.Server;

internal static class MediaRegression
{
    private const string Api = "/api/v1";

    public sealed record Result(Guid DestinationId, Guid VerifiedId, string VerifiedHash, long Revision);

    public static async Task<Result> Run(PhaseZeroServer server, HttpClient client, string testRoot, byte[] bytes)
    {
        var folder = Directory.CreateDirectory(Path.Combine(testRoot, "Synthetic destination")).FullName;
        server.ConfigureStorage(folder);
        var storage = await Read(client.GetAsync(Api + "/storage"));
        var destinationId = storage.GetProperty("id").GetGuid();
        Check(storage.GetProperty("available").GetBoolean(), "The configured destination is unavailable.");
        Check(server.GetBackupDateGrouping(destinationId), "New destinations should group backups by year and month.");

        var contents = bytes[..1024];
        var hash = Hash(contents);
        var source = new
        {
            key = "external_primary:42", name = "test.jpg", relativePath = "DCIM/Camera/", album = "Camera",
            mimeType = "image/jpeg", capturedAt = 1767312000000L, modifiedAt = 1767312000000L,
            destinationId, operationId = Guid.NewGuid()
        };
        var transfer = new { size = contents.LongLength, sha256 = hash, media = source };
        var id = source.operationId;
        var transferPath = Api + "/transfers/" + id;
        var created = await Read(client.PostAsJsonAsync(Api + "/transfers", transfer), HttpStatusCode.Created);
        var repeated = await Read(client.PostAsJsonAsync(Api + "/transfers", transfer), HttpStatusCode.Created);
        Check(created.GetProperty("id").GetGuid() == id && repeated.GetProperty("id").GetGuid() == id,
            "Retrying creation did not return the same media transfer.");
        using (var chunk = new ByteArrayContent(contents))
            await Read(client.PutAsync(transferPath + "/chunks/0", chunk));
        await Read(client.PostAsync(transferPath + "/complete", null));
        await Read(client.PostAsync(transferPath + "/complete", null));

        var manifest = await Read(client.GetAsync(Api + "/backup/manifest?limit=1"));
        var first = manifest.GetProperty("entries").EnumerateArray().Single();
        Check(first.GetProperty("id").GetGuid() == id && first.GetProperty("state").GetString() == "verified" &&
            first.GetProperty("sha256").GetString() == hash, "Verified media did not reach the backup index.");
        var revision = manifest.GetProperty("nextRevision").GetInt64();
        var originals = Path.Combine(folder, "PocketDrive", "Backups");
        var file = Directory.GetFiles(originals, source.name, SearchOption.AllDirectories).Single();
        Check(File.ReadAllBytes(file).SequenceEqual(contents), "The destination did not preserve the original bytes or name.");
        Check(Path.GetFileName(Path.GetDirectoryName(file)) == "01", "Default backup hierarchy omitted the month folder.");
        Check(Hash(await client.GetByteArrayAsync(Api + $"/media/{id}/download")) == hash, "Remote media changed bytes.");
        using (var request = new HttpRequestMessage(HttpMethod.Get, Api + $"/media/{id}/stream"))
        {
            request.Headers.Range = new RangeHeaderValue(200, 299);
            using var response = await client.SendAsync(request);
            Check(response.StatusCode == HttpStatusCode.PartialContent &&
                (await response.Content.ReadAsByteArrayAsync()).SequenceEqual(contents[200..300]),
                "Remote media did not preserve byte ranges.");
        }

        var duplicate = new { size = transfer.size, sha256 = hash, media = source with { key = "external_primary:43", operationId = Guid.NewGuid() } };
        var deduplicated = await Read(client.PostAsJsonAsync(Api + "/transfers", duplicate), HttpStatusCode.Created);
        Check(deduplicated.GetProperty("state").GetString() == "complete" && Directory.GetFiles(originals, "*", SearchOption.AllDirectories).Length == 1,
            "Identical media wrote an unnecessary second copy.");
        var incremental = await Read(client.GetAsync(Api + $"/backup/manifest?after={revision}&limit=1"));
        Check(incremental.GetProperty("entries").EnumerateArray().Single().GetProperty("key").GetString() == duplicate.media.key,
            "Incremental manifest did not return exactly the changed record.");

        server.SetBackupDateGrouping(destinationId, false);
        var version = bytes[1024..2048];
        var update = new { size = version.LongLength, sha256 = Hash(version), media = source with { operationId = Guid.NewGuid() } };
        var updatedPath = Api + "/transfers/" + update.media.operationId;
        await Read(client.PostAsJsonAsync(Api + "/transfers", update), HttpStatusCode.Created);
        using (var chunk = new ByteArrayContent(version))
            await Read(client.PutAsync(updatedPath + "/chunks/0", chunk));
        await Read(client.PostAsync(updatedPath + "/complete", null));
        Check(Directory.GetFiles(originals, "*", SearchOption.AllDirectories).Length == 2 &&
            File.ReadAllBytes(file).SequenceEqual(contents), "A new version overwrote the original file.");

        var unavailable = folder + "-unavailable";
        await MoveFixture(folder, unavailable);
        try
        {
            var offline = await Read(client.GetAsync(Api + $"/backup/manifest?after={revision}"));
            Check(!offline.GetProperty("available").GetBoolean() && offline.GetProperty("nextRevision").GetInt64() == revision &&
                offline.GetProperty("entries").GetArrayLength() == 0, "An unavailable destination changed the backup index.");
        }
        finally
        {
            await MoveFixture(unavailable, folder);
        }
        var verify = await Read(client.PostAsJsonAsync(Api + "/backup/verify", new { id, destinationId }));
        Check(verify.GetProperty("sha256").GetString() == hash && verify.GetProperty("state").GetString() == "verified" &&
            verify.GetProperty("backedUpAt").GetInt64() == first.GetProperty("backedUpAt").GetInt64(),
            "Live integrity verification did not confirm the restored destination.");

        var changedFile = Directory.GetFiles(originals, "*", SearchOption.AllDirectories).Single(path => path != file);
        Check(Path.GetFileName(Path.GetDirectoryName(changedFile)) == source.album,
            "A new backup ignored its destination's album-only folder hierarchy.");
        var writeTime = File.GetLastWriteTimeUtc(changedFile);
        File.WriteAllBytes(changedFile, contents);
        File.SetLastWriteTimeUtc(changedFile, writeTime);
        using (var changed = await client.PostAsJsonAsync(Api + "/backup/verify", new { id = update.media.operationId, destinationId }))
            Check(changed.StatusCode == HttpStatusCode.Conflict, "Live verification accepted different bytes with the same size and timestamp.");
        File.WriteAllBytes(changedFile, version);

        File.Delete(file);
        var missing = await Read(client.GetAsync(Api + $"/backup/manifest?after={revision}"));
        Check(missing.GetProperty("entries").EnumerateArray().Count(row => row.GetProperty("state").GetString() == "missing") == 2,
            "Missing shared media did not update every affected record.");
        using var omitted = await client.GetAsync(Api + $"/media/{id}/download");
        Check(omitted.StatusCode == HttpStatusCode.NotFound, "Missing media was offered for download.");
        Console.WriteLine("PASS: configured media storage and folder layouts, repeatable creation, duplicate detection, versions, incremental manifest, live verification, range streaming, unavailable storage and missing files.");
        return new Result(destinationId, update.media.operationId, update.sha256, missing.GetProperty("nextRevision").GetInt64());
    }

    public static async Task VerifyRestart(PhaseZeroServer server, HttpClient client, Result saved)
    {
        var storage = await Read(client.GetAsync(Api + "/storage"));
        Check(storage.GetProperty("id").GetGuid() == saved.DestinationId && storage.GetProperty("available").GetBoolean(),
            "The configured destination changed on server restart.");
        Check(!server.GetBackupDateGrouping(saved.DestinationId), "The backup folder hierarchy changed on server restart.");
        var page = await Read(client.GetAsync(Api + $"/backup/manifest?after={saved.Revision}"));
        Check(page.GetProperty("entries").GetArrayLength() == 0, "Manifest revisions changed unexpectedly after restart.");
        var restored = await client.GetByteArrayAsync(Api + $"/media/{saved.VerifiedId}/download");
        Check(Hash(restored) == saved.VerifiedHash, "A verified backup was unreadable after restart.");
        Console.WriteLine("PASS: persistent media destination, manifest revisions and verified original after server restart.");
    }

    private static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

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
                // Windows may still hold a file handle from the just-completed streaming response.
                await Task.Delay(125);
            }
        }
    }

    private static async Task<JsonElement> Read(Task<HttpResponseMessage> response, HttpStatusCode expected = HttpStatusCode.OK)
    {
        using var result = await response;
        Check(result.StatusCode == expected, $"{result.RequestMessage?.RequestUri?.AbsolutePath}: expected {expected}, received {result.StatusCode}.");
        return await result.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static void Check(bool success, string message)
    {
        if (!success)
            throw new InvalidOperationException(message);
    }
}
