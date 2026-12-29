using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using PocketDrive.Server;

const string Api = "/api/v1";
const int ChunkSize = 4 * 1024 * 1024;
var directory = Path.Combine(Path.GetTempPath(), "PocketDrive.Tests-" + Guid.NewGuid().ToString("N"));
var bytes = new byte[ChunkSize * 2 + 1024];
new Random(8841).NextBytes(bytes);
var digest = Digest(bytes);
string fingerprint;
string serverId;
string token;
Guid id;
MediaRegression.Result savedMedia;
try
{
    await using (var server = await PhaseZeroServer.StartAsync(directory, IPAddress.Any, 0))
    {
        fingerprint = server.CertificateFingerprint;
        serverId = server.ServerId;
        using var client = Client(server, fingerprint);
        using var wrongIdentity = Client(server, new string('0', 64));
        try
        {
            using var untrusted = await wrongIdentity.GetAsync(Api + "/server/health");
            throw new InvalidOperationException("An incorrect identity was accepted.");
        }
        catch (HttpRequestException ex) when (ex.HttpRequestError == HttpRequestError.SecureConnectionError) { }
        await Expect(client.GetAsync(Api + "/server/health"), HttpStatusCode.OK);
        var info = await Read(client.GetAsync(Api + "/server/info"), HttpStatusCode.OK);
        Check(info.GetProperty("serverId").GetString() == serverId &&
            info.GetProperty("name").GetString() == server.ServerName &&
            info.GetProperty("protocolVersion").GetInt32() == PhaseZeroServer.ProtocolVersion,
            "Pairing and server information differ.");
        await Expect(client.PostAsJsonAsync(Api + "/poc/echo", new { message = "Offline" }), HttpStatusCode.Unauthorized);
        await Expect(client.GetAsync(Api + "/maps/packages"), HttpStatusCode.Unauthorized);
        await Expect(client.GetAsync(Api + "/maps/packages/" + new string('0',64) + "/content"), HttpStatusCode.Unauthorized);
        await Expect(client.GetAsync(Api + "/places/capabilities"), HttpStatusCode.Unauthorized);

        var supersededCode = server.CreatePairingCode();
        var session = server.CreatePairingSession();
        var code = session.Token;
        var validFor = session.ExpiresAt - DateTimeOffset.UtcNow;
        Check(server.HasActivePairingSession && validFor > TimeSpan.FromMinutes(4) &&
            validFor <= TimeSpan.FromMinutes(5) && code.Length == 24, "QR pairing session lifetime or token is invalid.");
        await Expect(client.PostAsJsonAsync(Api + "/pairing/verify", new { code = supersededCode, deviceName = "Test" }),
            HttpStatusCode.Unauthorized);
        token = await Pair(client, code);
        Check(!server.HasActivePairingSession, "QR pairing session remained active after use.");
        Check(server.GetTrustedDevices() is [{ Name: "Test", LastSeen: not null }], "Paired device status is missing.");
        await Expect(client.PostAsJsonAsync(Api + "/pairing/verify", new { code, deviceName = "Test" }),
            HttpStatusCode.Unauthorized);
        Authorize(client, token);
        await MapRegression.Run(server, client);
        using (var malformed = new StringContent("{", System.Text.Encoding.UTF8, "application/json"))
            await Expect(client.PostAsync(Api + "/poc/echo", malformed), HttpStatusCode.BadRequest);
        var echo = await Read(client.PostAsJsonAsync(Api + "/poc/echo", new { message = "Offline" }), HttpStatusCode.OK);
        Check(echo.GetProperty("message").GetString() == "Offline", "Echo mismatch.");
        id = await Create(client, bytes.Length, digest);
        await Expect(Put(client, id, 1, bytes.AsMemory(ChunkSize, ChunkSize)), HttpStatusCode.Conflict);
        await Expect(Put(client, id, 0, bytes.AsMemory(0, 1024)), HttpStatusCode.BadRequest);
        var chunk = await Read(Put(client, id, 0, bytes.AsMemory(0, ChunkSize)), HttpStatusCode.OK);
        Check(chunk.GetProperty("receivedBytes").GetInt64() == ChunkSize, "First chunk was not committed.");
        await Expect(Put(client, id, 0, bytes.AsMemory(0, ChunkSize)), HttpStatusCode.Conflict);

        using var other = Client(server, fingerprint);
        Authorize(other, await Pair(other, server.CreatePairingCode()));
        await Expect(other.GetAsync(PathFor(id)), HttpStatusCode.NotFound);
        await Expect(other.GetAsync(PathFor(id) + "/download"), HttpStatusCode.NotFound);
    }

    // Model bytes flushed before the metadata commit using only this generated test file.
    await using (var trailing = new FileStream(Path.Combine(directory, id.ToString("N") + ".part"), FileMode.Append))
        await trailing.WriteAsync(new byte[8192]);

    await using (var server = await PhaseZeroServer.StartAsync(directory, IPAddress.Loopback, 0))
    {
        Check(server.CertificateFingerprint == fingerprint && server.ServerId == serverId,
            "Server identity changed on restart.");
        using var client = Client(server, fingerprint);
        Authorize(client, token);
        var resumable = await Read(client.GetAsync(PathFor(id)), HttpStatusCode.OK);
        Check(resumable.GetProperty("receivedBytes").GetInt64() == ChunkSize, "Committed position was lost.");
        await Expect(Put(client, id, 1, bytes.AsMemory(ChunkSize, ChunkSize)), HttpStatusCode.OK);
        await Expect(Put(client, id, 2, bytes.AsMemory(2 * ChunkSize)), HttpStatusCode.OK);
        var completed = await Read(client.PostAsync(PathFor(id) + "/complete", null), HttpStatusCode.OK);
        Check(completed.GetProperty("state").GetString() == "complete", "Completion not recorded.");
        await Expect(client.PostAsync(PathFor(id) + "/complete", null), HttpStatusCode.OK);
        var fetched = await client.GetByteArrayAsync(PathFor(id) + "/download");
        Check(Digest(fetched) == digest, "Verified download does not match source.");
        using var range = new HttpRequestMessage(HttpMethod.Get, PathFor(id) + "/download");
        range.Headers.Range = new RangeHeaderValue(ChunkSize, null);
        using var ranged = await client.SendAsync(range);
        Check(ranged.StatusCode == HttpStatusCode.PartialContent &&
            ranged.Content.Headers.ContentRange?.From == ChunkSize, "Range response mismatch.");
        var suffix = await ranged.Content.ReadAsByteArrayAsync();
        Check(suffix.AsSpan().SequenceEqual(bytes.AsSpan(ChunkSize)), "Range bytes do not match source.");

        var empty = await Create(client, 0, Digest([]));
        await Expect(client.PostAsync(PathFor(empty) + "/complete", null), HttpStatusCode.OK);
        Check((await client.GetByteArrayAsync(PathFor(empty) + "/download")).Length == 0, "Empty file changed.");
        var smallData = bytes[..1024];
        var small = await Create(client, smallData.Length, Digest(smallData));
        await Expect(Put(client, small, 0, smallData), HttpStatusCode.OK);
        await Expect(client.PostAsync(PathFor(small) + "/complete", null), HttpStatusCode.OK);
        Check((await client.GetByteArrayAsync(PathFor(small) + "/download")).SequenceEqual(smallData), "1 KiB file changed.");
        var damaged = await Create(client, 1024, new string('0', 64));
        await Expect(Put(client, damaged, 0, bytes.AsMemory(0, 1024)), HttpStatusCode.OK);
        await Expect(client.PostAsync(PathFor(damaged) + "/complete", null), HttpStatusCode.UnprocessableEntity);
        await Expect(client.GetAsync(PathFor(damaged) + "/download"), HttpStatusCode.Conflict);
        await Expect(client.PostAsync(PathFor(damaged) + "/cancel", null), HttpStatusCode.OK);
        Check(!File.Exists(Path.Combine(directory, damaged.ToString("N") + ".part")), "Cancellation retained the partial file.");

        var drive = new DriveInfo(Path.GetPathRoot(directory)!);
        if (drive.AvailableFreeSpace > 6L * 1024 * 1024 * 1024)
        {
            const long largeSize = 5L * 1024 * 1024 * 1024;
            var large = await Create(client, largeSize, digest);
            var status = await Read(client.GetAsync(PathFor(large)), HttpStatusCode.OK);
            Check(status.GetProperty("size").GetInt64() == largeSize, "The 5 GiB declared size was truncated.");
            await Expect(client.PostAsync(PathFor(large) + "/cancel", null), HttpStatusCode.OK);
            Console.WriteLine("PASS: 5 GiB size metadata (no 5 GiB data sent)");
        }
        else
        {
            Console.WriteLine("SKIP: 5 GiB size metadata (insufficient local space)");
        }

        if (args.Contains("--large", StringComparer.Ordinal))
        {
            const long boundary = 4L * 1024 * 1024 * 1024;
            const int tailSize = 1024 * 1024;
            const long size = boundary + tailSize;
            var chunkBytes = bytes.AsMemory(0, ChunkSize);
            var tail = chunkBytes[..tailSize];
            using var sourceHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            for (long offset = 0; offset < boundary; offset += ChunkSize)
                sourceHash.AppendData(chunkBytes.Span);
            sourceHash.AppendData(tail.Span);
            var expected = Convert.ToHexStringLower(sourceHash.GetHashAndReset());
            var largeId = await Create(client, size, expected);
            Console.WriteLine("Running 4 GiB + 1 MiB streaming upload and download on loopback.");
            for (long offset = 0; offset < boundary; offset += ChunkSize)
                await Expect(Put(client, largeId, (int)(offset / ChunkSize), chunkBytes), HttpStatusCode.OK);
            await Expect(Put(client, largeId, (int)(boundary / ChunkSize), tail), HttpStatusCode.OK);
            await Expect(client.PostAsync(PathFor(largeId) + "/complete", null), HttpStatusCode.OK);
            using var response = await client.GetAsync(PathFor(largeId) + "/download", HttpCompletionOption.ResponseHeadersRead);
            Check(response.IsSuccessStatusCode && response.Content.Headers.ContentLength == size,
                "Large download length mismatch.");
            await using var stream = await response.Content.ReadAsStreamAsync();
            Check(Convert.ToHexStringLower(await SHA256.HashDataAsync(stream)) == expected, "Large download SHA-256 mismatch.");
            using var largeRange = new HttpRequestMessage(HttpMethod.Get, PathFor(largeId) + "/download");
            largeRange.Headers.Range = new RangeHeaderValue(boundary, null);
            using var largePartial = await client.SendAsync(largeRange);
            Check(largePartial.StatusCode == HttpStatusCode.PartialContent &&
                largePartial.Content.Headers.ContentRange?.From == boundary, "Large Range offset mismatch.");
            Check((await largePartial.Content.ReadAsByteArrayAsync()).AsSpan().SequenceEqual(tail.Span),
                "Large Range bytes mismatch.");
            Console.WriteLine("PASS: 4 GiB + 1 MiB transferred both ways, with matching SHA-256 and a 64-bit Range offset.");
        }

        savedMedia = await MediaRegression.Run(server, client, directory, bytes);
    }

    await using (var server = await PhaseZeroServer.StartAsync(directory, IPAddress.Loopback, 0))
    {
        using var client = Client(server, fingerprint);
        Authorize(client, token);
        await MediaRegression.VerifyRestart(server, client, savedMedia);
        await PlacesRegression.Run(server, client, savedMedia.DestinationId);
        Check(server.RevokeAllDevices() == 2, "Expected two revoked devices.");
        await Expect(client.GetAsync(Api + "/places/changes"), HttpStatusCode.Unauthorized);
        await Expect(client.GetAsync(PathFor(id)), HttpStatusCode.Unauthorized);
    }
    await MultiLocationRegression.RunAll();
    await CopyJobRegression.RunAll();
    await BackupManagementRegression.RunAll();
    Console.WriteLine("PASS: localhost HTTPS identity, pairing, authorization, echo, restart recovery, upload, Range download, SHA-256, cancellation and revocation.");
}
finally
{
    if (Directory.Exists(directory))
        Directory.Delete(directory, recursive: true);
}

static string PathFor(Guid id) => $"/api/v1/transfers/{id}";
static string Digest(byte[] input) => Convert.ToHexStringLower(SHA256.HashData(input));
static HttpClient Client(PhaseZeroServer server, string fingerprint)
    => new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseProxy = false,
        ServerCertificateCustomValidationCallback = (_, certificate, _, _) => certificate is not null &&
            DateTime.UtcNow >= certificate.NotBefore.ToUniversalTime() && DateTime.UtcNow <= certificate.NotAfter.ToUniversalTime() &&
            CryptographicOperations.FixedTimeEquals(
                certificate.GetCertHash(HashAlgorithmName.SHA256), Convert.FromHexString(fingerprint))
    }) { BaseAddress = new Uri($"https://{(server.ListenAddress.Equals(IPAddress.Any) ? IPAddress.Loopback : server.ListenAddress)}:{server.Port}") };

static void Authorize(HttpClient client, string token)
    => client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

static async Task<string> Pair(HttpClient client, string code)
{
    var response = await Read(client.PostAsJsonAsync(Api + "/pairing/verify", new { code, deviceName = "Test" }), HttpStatusCode.OK);
    return response.GetProperty("token").GetString()!;
}

static async Task<Guid> Create(HttpClient client, long size, string sha256)
{
    var response = await Read(client.PostAsJsonAsync(Api + "/transfers", new { size, sha256 }), HttpStatusCode.Created);
    return response.GetProperty("id").GetGuid();
}

static async Task<HttpResponseMessage> Put(HttpClient client, Guid id, int index, ReadOnlyMemory<byte> bytes)
{
    using var payload = new ReadOnlyMemoryContent(bytes);
    return await client.PutAsync(PathFor(id) + $"/chunks/{index}", payload);
}

static async Task Expect(Task<HttpResponseMessage> response, HttpStatusCode status)
{
    using var result = await response;
    Check(result.StatusCode == status, $"{result.RequestMessage?.RequestUri}: expected {status}, received {result.StatusCode}.");
}

static async Task<JsonElement> Read(Task<HttpResponseMessage> response, HttpStatusCode status)
{
    using var result = await response;
    Check(result.StatusCode == status, $"{result.RequestMessage?.RequestUri}: expected {status}, received {result.StatusCode}.");
    return await result.Content.ReadFromJsonAsync<JsonElement>();
}

static void Check(bool condition, string message)
{
    if (!condition)
        throw new InvalidOperationException(message);
}
