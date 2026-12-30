using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Logging;
using HttpProtocols = Microsoft.AspNetCore.Server.Kestrel.Core.HttpProtocols;
using MinDataRate = Microsoft.AspNetCore.Server.Kestrel.Core.MinDataRate;

namespace PocketDrive.Server;

[SupportedOSPlatform("windows")]
public sealed class PhaseZeroServer : IAsyncDisposable
{
    public const int ProtocolVersion = 1;
    private readonly WebApplication app;
    private readonly LocalState state;
    private readonly LocalDatabase database;
    private readonly StorageDestination destinations;
    private readonly UserFolders folders;
    private readonly ThumbnailCache thumbnails;
    private readonly Pairing pairing;
    private readonly X509Certificate2 certificate;
    private readonly MediaBackups media;
    private readonly Transfers transfers;
    private readonly LocationCopyEngine copyEngine;
    private readonly CancellationTokenSource warmupCts = new();
    private readonly SemaphoreSlim warmupGate = new(2);
    private readonly FixedWindowRateLimiter pairingLimit = RateLimiter(12);
    private readonly FixedWindowRateLimiter rejectedAuthLimit = RateLimiter(60);

    private PhaseZeroServer(
        WebApplication app,
        LocalState state,
        LocalDatabase database,
        StorageDestination destinations,
        UserFolders folders,
        ThumbnailCache thumbnails,
        Pairing pairing,
        X509Certificate2 certificate,
        Guid serverId,
        IPAddress listenAddress,
        MigrationReport migrationReport)
    {
        this.app = app;
        this.state = state;
        Maps = new OfflineMaps(state);
        this.database = database;
        this.destinations = destinations;
        this.folders = folders;
        this.thumbnails = thumbnails;
        this.pairing = pairing;
        this.certificate = certificate;
        MigrationReport = migrationReport;
        media = new MediaBackups(database, destinations, folders, thumbnails);
        transfers = new Transfers(state, database, media);
        transfers.MediaFinalizedForThumbnail = (id, path, sha) => _ = WarmThumbnailInBackgroundAsync(id, path, sha);
        copyEngine = new LocationCopyEngine(database, destinations, folders, media);
        Places = new PlacesService(database, media, () => transfers.ActiveCount + copyEngine.ActiveCount > 0, warmupCts.Token);
        transfers.BackupFinished += _ => Places.Wake();
        copyEngine.CopyFinished += _ => Places.Wake();
        copyEngine.MediaFinalizedForThumbnail = (id, path, sha) => _ = WarmThumbnailInBackgroundAsync(id, path, sha);
        copyEngine.CopyFinished += item => BackupFinishedRelay?.Invoke(item);
        transfers.BackupFinished += item => BackupFinishedRelay?.Invoke(item);
        ServerId = serverId.ToString("D");
        ListenAddress = listenAddress;
        CertificateFingerprint = Convert.ToHexStringLower(certificate.GetCertHash(HashAlgorithmName.SHA256));
    }

    public PlacesService Places { get; }
    public string CertificateFingerprint { get; }
    public string ServerId { get; }
    public string ServerName { get; } = Environment.MachineName;
    public int Port { get; private set; }
    public IPAddress ListenAddress { get; }
    public string DataDirectory => state.DirectoryPath;
    public OfflineMaps Maps { get; }
    public MigrationReport MigrationReport { get; }
    public Func<string, CancellationToken, Task<BackupThumbnail?>>? ThumbnailProvider { get; set; }

    // Storage locations
    public BackupStorage GetStorage() => destinations.Current().Storage;
    public StorageLocationInfo ConfigureStorage(string folder, string? displayName = null) => destinations.Configure(folder, displayName);
    public IReadOnlyList<StorageLocationInfo> ListLocations(bool refreshHealth = false) => destinations.ListLocations(refreshHealth);
    public IReadOnlyList<StorageLocationInfo> RefreshStorageHealth()
    {
        var list = destinations.RefreshAllHealth();
        copyEngine.OnStorageHealthRefreshed();
        return list;
    }
    public void SelectLocation(Guid locationId) => destinations.SelectLocation(locationId);
    public void RenameLocation(Guid locationId, string displayName) => destinations.RenameLocation(locationId, displayName);
    public StorageLocationInfo RelinkLocation(Guid locationId, string newFolder, bool trustMarkerOrVolumeChange = false) =>
        destinations.RelinkLocation(locationId, newFolder, trustMarkerOrVolumeChange);
    public bool VerifyLocationMarker(Guid locationId) => destinations.VerifyMarker(locationId);
    public bool GetBackupDateGrouping(Guid destinationId) => destinations.GroupsByDate(destinationId);
    public void SetBackupDateGrouping(Guid destinationId, bool groupByDate) =>
        destinations.ConfigureDateGrouping(destinationId, groupByDate);

    // Profiles and device folders
    public IReadOnlyList<UserProfileInfo> ListProfiles(bool includeArchived = false) => folders.ListProfiles(includeArchived);
    public UserProfileInfo CreateProfile(string displayName, Guid? preferredLocationId = null, bool groupByDate = true) =>
        folders.CreateProfile(displayName, preferredLocationId, groupByDate);
    public void RenameProfile(Guid profileId, string displayName) => folders.RenameProfile(profileId, displayName);
    public void SetProfilePreferences(Guid profileId, Guid? preferredLocationId, bool groupByDate) =>
        folders.SetProfilePreferences(profileId, preferredLocationId, groupByDate);
    public IReadOnlyList<UserFolderInfo> ListFolders(Guid? profileId = null, bool includeArchived = false) =>
        folders.ListFolders(profileId, includeArchived);
    public UserFolderInfo CreateFolder(Guid profileId, string displayName, Guid? preferredLocationId = null, bool? groupByDate = null) =>
        folders.CreateFolder(profileId, displayName, null, preferredLocationId, groupByDate);
    public void RenameFolder(Guid folderId, string displayName) => folders.RenameFolder(folderId, displayName);
    public void MoveFolderToProfile(Guid folderId, Guid targetProfileId) => folders.MoveFolderToProfile(folderId, targetProfileId);
    public void SetFolderPreferences(Guid folderId, Guid? preferredLocationId, bool? groupByDate) =>
        folders.SetFolderPreferences(folderId, preferredLocationId, groupByDate);
    public void ArchiveFolder(Guid folderId, bool archived) => folders.ArchiveFolder(folderId, archived);

    // Gallery and offline-capable metadata
    public GalleryPage QueryGallery(GalleryQuery query) => media.QueryGallery(query);
    public IReadOnlyList<string> ListAlbums(Guid? profileId = null, Guid? folderId = null) => media.ListAlbums(profileId, folderId);
    public GalleryItemView? GetAssetDetail(Guid assetId) => media.GetAssetDetail(assetId);
    public Task<BackupThumbnail?> GetAssetThumbnailAsync(Guid assetId, CancellationToken cancellationToken = default) =>
        media.GetAssetThumbnailAsync(assetId, ThumbnailProvider, cancellationToken);
    public string? GetLiveFilePath(Guid replicaId) => media.GetLiveFilePath(replicaId);
    public Task<(bool Ok, string Message, ReplicaInfo? Updated)> VerifyReplicaNowAsync(Guid replicaId, CancellationToken cancellationToken = default) =>
        media.VerifyReplicaNowAsync(replicaId, cancellationToken);
    public Task<BackupDeleteResponse> DeleteReplicasForFolderAsync(Guid folderId, IReadOnlyList<BackupDeleteTarget> targets,
        CancellationToken cancellationToken = default) =>
        media.DeleteReplicasAsync(folderId, targets, cancellationToken);
    public event Action? LibraryChanged;
    public ThumbnailCacheStats GetThumbnailCacheStats() => thumbnails.GetStats();
    public void ClearThumbnailCache() => thumbnails.Clear();

    // Cross-location copy engine (Phase 4 — never modifies or deletes source backups)
    public CopyPlanSummary PreviewCopyPlan(Guid sourceLocationId, Guid targetLocationId, Guid? folderId = null) =>
        copyEngine.PreviewPlan(sourceLocationId, targetLocationId, folderId);
    public int QueueCopyBatch(Guid sourceLocationId, Guid targetLocationId, Guid? folderId = null, bool startImmediately = true) =>
        copyEngine.QueueCopyBatch(sourceLocationId, targetLocationId, folderId, startImmediately);
    public Task RunCopyJobsToIdleAsync(CancellationToken cancellationToken = default) =>
        copyEngine.RunPendingToIdleAsync(cancellationToken);
    public void PauseCopyJobs() => copyEngine.PauseAll();
    public void ResumeCopyJobs() => copyEngine.ResumeAll();
    public void CancelCopyJob(Guid jobId) => copyEngine.CancelJob(jobId);
    public void CancelAllPendingCopyJobs() => copyEngine.CancelAllPending();
    public CopyBatchSummary GetCopySummary() => copyEngine.GetSummary();
    public IReadOnlyList<CopyJobView> ListCopyJobs(int limit = 100, string? stateFilter = null) =>
        copyEngine.ListJobs(limit, stateFilter);
    public event Action? CopyProgressChanged
    {
        add => copyEngine.ProgressChanged += value;
        remove => copyEngine.ProgressChanged -= value;
    }

    // Activity and pairing
    private event Action<BackupHistoryItem>? BackupFinishedRelay;
    public BackupActivity GetBackupActivity() => new(transfers.ActiveCount + copyEngine.ActiveCount, media.Recent());
    public event Action<BackupHistoryItem> BackupFinished
    {
        add => BackupFinishedRelay += value;
        remove => BackupFinishedRelay -= value;
    }
    public int DeviceCount => pairing.DeviceCount;
    public string CreatePairingCode() => CreatePairingSession().Token;
    public PairingSession CreatePairingSession(Guid? targetFolderId = null, Guid? targetProfileId = null) =>
        pairing.CreateSession(targetFolderId, targetProfileId);
    public PairingSession CreateRecoverySession(Guid deviceId, Guid expectedFolderId, Guid expectedProfileId) =>
        pairing.CreateSession(expectedFolderId, expectedProfileId, deviceId);
    public void CancelPairingSession() => pairing.CancelSession();
    public bool HasActivePairingSession => pairing.HasActiveSession;
    public IReadOnlyList<TrustedDevice> GetTrustedDevices(bool includeRevoked = false) => pairing.GetTrustedDevices(includeRevoked);
    public bool RevokeDevice(Guid deviceId) => pairing.RevokeDevice(deviceId);
    public int RevokeAllDevices() => pairing.RevokeAll();
    public void RenameDevice(Guid deviceId, string newName) => pairing.RenameDevice(deviceId, newName);
    public void AssignDeviceFolder(Guid deviceId, Guid folderId) => pairing.AssignDeviceFolder(deviceId, folderId);

    public static Task<PhaseZeroServer> StartAsync(string stateDirectory, IPAddress listenAddress, int port,
        CancellationToken cancellationToken = default) =>
        StartAsync(stateDirectory, listenAddress, port, legacyPhase0Directory: null, cancellationToken);

    public static async Task<PhaseZeroServer> StartAsync(string stateDirectory, IPAddress listenAddress, int port,
        string? legacyPhase0Directory, CancellationToken cancellationToken = default)
    {
        if ((!IPAddress.Any.Equals(listenAddress) && !IsLocalV4(listenAddress)) || port is < 0 or > 65535)
            throw new ArgumentException("Use a private, link-local or loopback IPv4 address, or bind local IPv4 automatically.");

        var copiedFromPhase0 = false;
        if (!string.IsNullOrWhiteSpace(legacyPhase0Directory))
            copiedFromPhase0 = LocalState.CopyLegacyPhase0IfNeeded(stateDirectory, legacyPhase0Directory);

        var localState = new LocalState(stateDirectory);
        LocalDatabase? database = null;
        StorageDestination? destinations = null;
        X509Certificate2? identity = null;
        PhaseZeroServer? server = null;
        try
        {
            identity = localState.LoadCertificate();
            var now = DateTime.UtcNow;
            if (now < identity.NotBefore.ToUniversalTime() || now > identity.NotAfter.ToUniversalTime())
                throw new InvalidOperationException("The server certificate is outside its validity period. Check the Windows clock.");

            const string serverFilename = "server.json";
            var serverIdentity = localState.Read<ServerIdentity>(serverFilename);
            if (serverIdentity is null)
            {
                serverIdentity = new ServerIdentity(Guid.NewGuid());
                localState.Write(serverFilename, serverIdentity);
            }

            database = new LocalDatabase(localState.PathFor("pocketdrive.db"));
            var migrationReport = LegacyMigration.RunIfNeeded(localState, database, copiedFromPhase0);
            destinations = new StorageDestination(localState, database, serverIdentity.Id);
            var folders = new UserFolders(database, destinations);
            var thumbnails = new ThumbnailCache(localState);
            var paired = new Pairing(database, folders);

            // Refresh location health once at startup (without crashing if external disks are absent).
            destinations.RefreshAllHealth();

            var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
            {
                Args = [],
                EnvironmentName = "Production",
                ContentRootPath = localState.DirectoryPath
            });
            // This embedded service takes its binding exclusively from the desktop.
            builder.Configuration.Sources.Clear();
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(options =>
            {
                options.AddServerHeader = false;
                options.Limits.MaxConcurrentConnections = 32;
                options.Limits.MaxRequestBodySize = Transfers.ChunkSize;
                options.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(30);
                // Allow brief pauses when mobile Wi-Fi radios wake from power-save during a 4 MiB chunk upload.
                options.Limits.MinRequestBodyDataRate = new MinDataRate(bytesPerSecond: 100, gracePeriod: TimeSpan.FromSeconds(20));
                options.Listen(listenAddress, port, endpoint =>
                {
                    endpoint.Protocols = HttpProtocols.Http1;
                    // The wildcard binding follows Windows interface changes. Gate both socket addresses before TLS.
                    endpoint.Use(next => connection =>
                    {
                        if (connection.LocalEndPoint is IPEndPoint local && IsLocalV4(local.Address) &&
                            connection.RemoteEndPoint is IPEndPoint remote && IsLocalV4(remote.Address))
                            return next(connection);
                        connection.Abort();
                        return Task.CompletedTask;
                    });
                    endpoint.UseHttps(identity);
                });
            });

            var app = builder.Build();
            server = new PhaseZeroServer(app, localState, database, destinations, folders, thumbnails,
                paired, identity, serverIdentity.Id, listenAddress, migrationReport);
            server.media.RecoverInterruptedDeletes();
            server.MapEndpoints();
            await app.StartAsync(cancellationToken);
            server.Port = new Uri(app.Urls.Single()).Port;
            return server;
        }
        catch
        {
            if (server is not null)
                await server.DisposeAsync();
            else
            {
                destinations?.Dispose();
                database?.Dispose();
                identity?.Dispose();
                localState.Dispose();
            }
            throw;
        }
    }

    private async Task WarmThumbnailInBackgroundAsync(Guid assetId, string filePath, string sha256)
    {
        if (ThumbnailProvider is null || warmupCts.IsCancellationRequested)
            return;
        try
        {
            await warmupGate.WaitAsync(warmupCts.Token);
            try
            {
                await media.WarmThumbnailAsync(assetId, filePath, sha256, ThumbnailProvider, warmupCts.Token);
            }
            finally
            {
                warmupGate.Release();
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
    }

    private void MapEndpoints()
    {
        app.UseExceptionHandler(handler => handler.Run(context =>
        {
            var error = context.Features.Get<IExceptionHandlerFeature>()?.Error;
            var (status, title) = error switch
            {
                BadHttpRequestException { StatusCode: 413 } => (413, "The request body is too large."),
                BadHttpRequestException { StatusCode: 415 } => (415, "Use an application/json request body."),
                BadHttpRequestException or JsonException => (400, "The request body is invalid."),
                _ => (500, "PocketDrive could not finish the request.")
            };
            return Results.Problem(statusCode: status, title: title).ExecuteAsync(context);
        }));

        var api = app.MapGroup("/api/v1");
        api.MapGet("/server/health", () => Results.Ok(new { status = "ok" }));
        api.MapGet("/server/info", () => Results.Ok(new
        {
            serverId = ServerId,
            name = ServerName,
            protocolVersion = ProtocolVersion,
            phase = 0
        }));
        api.MapPost("/pairing/verify", async (HttpContext context) =>
        {
            using var lease = pairingLimit.AttemptAcquire();
            if (!lease.IsAcquired)
                return Results.Problem(statusCode: 429, title: "Wait before retrying pairing.");
            LimitJsonBody(context);
            var request = await context.Request.ReadFromJsonAsync<PairingRequest>(context.RequestAborted);
            if (string.IsNullOrWhiteSpace(request?.DeviceName) || request.DeviceName.Length > 80 ||
                request.DeviceName.Any(char.IsControl))
                return Results.Problem(statusCode: 400, title: "Provide a device name of up to 80 characters.");
            var device = pairing.Verify(request.Code, request.DeviceName.Trim());
            return device is null
                ? Results.Problem(statusCode: 401, title: "The code could not be accepted. Generate a new code on Windows.")
                : Results.Ok(device);
        });

        var trusted = api.MapGroup("");
        trusted.AddEndpointFilter(async (invocation, next) =>
        {
            var context = invocation.HttpContext;
            var auth = pairing.Authenticate(context.Request.Headers.Authorization);
            if (auth is null)
            {
                using var lease = rejectedAuthLimit.AttemptAcquire();
                return Results.Problem(statusCode: lease.IsAcquired ? 401 : 429,
                    title: lease.IsAcquired ? "Pair this device on Windows." : "Wait before retrying authentication.");
            }

            context.Items[typeof(AuthenticatedDevice)] = auth;
            return await next(invocation);
        });
        trusted.MapGet("/places/capabilities", (HttpContext context) => Places.Capabilities(Auth(context)));
        trusted.MapGet("/places/changes", (HttpContext context, long? after, int? limit) =>
            Places.Changes(Auth(context), after ?? 0, limit ?? 100, context.RequestAborted));
        trusted.MapPost("/places/media/{assetId:guid}/location", async (Guid assetId, HttpContext context) =>
        {
            LimitJsonBody(context);
            var update = await context.Request.ReadFromJsonAsync<LocationUpdate>(context.RequestAborted);
            return Places.Update(Auth(context), assetId, update);
        });
        trusted.MapPost("/poc/echo", async (HttpContext context) =>
        {
            LimitJsonBody(context);
            var message = await context.Request.ReadFromJsonAsync<Echo>(context.RequestAborted);
            return message?.Message is { Length: <= 512 }
                ? Results.Ok(message)
                : Results.Problem(statusCode: 400, title: "Provide a message of up to 512 characters.");
        });
        trusted.MapPost("/transfers", async (HttpContext context) =>
        {
            LimitJsonBody(context, 16 * 1024);
            var request = await context.Request.ReadFromJsonAsync<TransferRequest>(context.RequestAborted);
            return request?.Size is long size
                ? await transfers.Create(Auth(context), size, request.Sha256, request.Media, context.RequestAborted)
                : Results.Problem(statusCode: 400, title: "Specify the file size and SHA-256 digest.");
        });
        trusted.MapGet("/transfers/{id:guid}", (Guid id, HttpContext context) =>
            transfers.Get(Auth(context), id, context.RequestAborted));
        trusted.MapPut("/transfers/{id:guid}/chunks/{index:long}", (Guid id, long index, HttpContext context) =>
            transfers.Put(Auth(context), id, index, context.Request, context.RequestAborted));
        trusted.MapPost("/transfers/{id:guid}/complete", (Guid id, HttpContext context) =>
            transfers.Complete(Auth(context), id, context.RequestAborted));
        trusted.MapGet("/transfers/{id:guid}/download", (Guid id, HttpContext context) =>
            transfers.Download(Auth(context), id, context.RequestAborted));
        trusted.MapPost("/transfers/{id:guid}/cancel", (Guid id, HttpContext context) =>
            transfers.Cancel(Auth(context), id, context.RequestAborted));

        trusted.MapGet("/storage", () => Results.Ok(GetStorage()));
        trusted.MapGet("/maps/packages", (string? after) => Maps.Catalog(after));
        trusted.MapGet("/maps/packages/{id}/content", (string id) => Maps.Download(id));
        trusted.MapGet("/storage/locations", (int? offset, int? limit) =>
        {
            var skip = Math.Max(0, offset ?? 0);
            var take = Math.Clamp(limit ?? 50, 1, 100);
            var all = destinations.ListLocations(refreshHealth: false);
            var page = all.Skip(skip).Take(take).Select(l => new
            {
                id = l.Id,
                name = l.DisplayName,
                kind = l.Kind,
                volumeLabel = l.VolumeLabel,
                lastMountPath = l.LastMountPath,
                filesystem = l.Filesystem,
                available = l.Health == LocationHealth.Available,
                health = l.Health.ToWire(),
                isSelected = l.IsSelected,
                capacityBytes = l.CapacityBytes,
                freeBytes = l.FreeBytes,
                lastSeenAt = l.LastSeenAt,
                replicaCount = l.ReplicaCount,
                totalBytes = l.TotalBytes
            }).ToArray();
            return Results.Ok(new { offset = skip, limit = take, total = all.Count, hasMore = skip + page.Length < all.Count, locations = page });
        });

        trusted.MapGet("/storage/copy-jobs", (HttpContext context, int? limit, string? state) =>
        {
            var auth = Auth(context);
            var take = Math.Clamp(limit ?? 50, 1, 100);
            var jobs = copyEngine.ListJobs(take, state, auth.ActiveFolderId)
                .Select(j => new
                {
                    jobId = j.JobId,
                    assetId = j.AssetId,
                    assetName = j.AssetName,
                    sourceLocationId = j.SourceLocationId,
                    sourceLocationName = j.SourceLocationName,
                    targetLocationId = j.TargetLocationId,
                    targetLocationName = j.TargetLocationName,
                    state = j.State,
                    bytesCopied = j.BytesCopied,
                    size = j.Size,
                    skippedDuplicate = j.SkippedDuplicate,
                    error = j.Error,
                    updatedAt = j.UpdatedAt
                }).ToArray();
            return Results.Ok(new { summary = copyEngine.GetSummary(auth.ActiveFolderId), jobs });
        });

        trusted.MapGet("/folders", (HttpContext context, int? offset, int? limit) =>
        {
            var auth = Auth(context);
            var skip = Math.Max(0, offset ?? 0);
            var take = Math.Clamp(limit ?? 50, 1, 100);
            // Keep strict device-folder isolation: return the device's authorized folder.
            var authorized = folders.ListFolders(includeArchived: true)
                .Where(f => f.FolderId == auth.ActiveFolderId)
                .ToArray();
            var page = authorized.Skip(skip).Take(take).Select(f => new
            {
                folderId = f.FolderId,
                profileId = f.ProfileId,
                profileName = f.ProfileName,
                displayName = f.DisplayName,
                preferredLocationId = f.PreferredLocationId,
                groupByDate = f.GroupByDate,
                assetCount = f.AssetCount,
                verifiedCount = f.VerifiedCount,
                offlineCount = f.OfflineCount,
                missingCount = f.MissingCount,
                totalBytes = f.TotalBytes
            }).ToArray();
            return Results.Ok(new { offset = skip, limit = take, total = authorized.Length, hasMore = skip + page.Length < authorized.Length, folders = page });
        });

        trusted.MapGet("/backup/status", (HttpContext context) => media.Status(Auth(context).ActiveFolderId));
        trusted.MapGet("/backup/history", (HttpContext context) => media.History(Auth(context).ActiveFolderId));
        trusted.MapGet("/backup/manifest", (HttpContext context, long? after, int? limit, bool? reconcile, Guid? locationId, bool? allowCached) =>
            media.Manifest(Auth(context).ActiveFolderId, after ?? 0, limit ?? 250, includeMissing: true,
                reconcile ?? true, context.RequestAborted, locationIdFilter: locationId,
                allowCached: allowCached == true && locationId.HasValue));
        trusted.MapPost("/backup/verify", async (HttpContext context) =>
        {
            LimitJsonBody(context);
            var request = await context.Request.ReadFromJsonAsync<VerifyRequest>(context.RequestAborted);
            return request is null || request.Id == Guid.Empty || request.DestinationId == Guid.Empty
                ? Results.Problem(statusCode: 400, title: "Specify the file and destination identifiers.")
                : await media.Verify(Auth(context).ActiveFolderId, request.Id, request.DestinationId, context.RequestAborted);
        });
        trusted.MapPost("/backup/delete", async (HttpContext context) =>
        {
            LimitJsonBody(context, 64 * 1024);
            var request = await context.Request.ReadFromJsonAsync<DeleteBackupsRequest>(context.RequestAborted);
            if (request?.Targets is not { Count: > 0 and <= 200 } targets ||
                targets.Any(t => t.ReplicaId == Guid.Empty || t.LocationId == Guid.Empty))
                return Results.Problem(statusCode: 400, title: "Specify between 1 and 200 valid backup replica and location identifiers.");
            var response = await media.DeleteReplicasAsync(Auth(context).ActiveFolderId, targets, context.RequestAborted);
            if (response.DeletedCount > 0)
                LibraryChanged?.Invoke();
            return Results.Ok(response);
        });
        trusted.MapGet("/media", async (HttpContext context, long? after, int? limit, Guid? folderId, Guid? locationId, bool? includeOffline, bool? includeMissing) =>
        {
            var auth = Auth(context);
            if (folderId is { } requestedFolder && requestedFolder != auth.ActiveFolderId)
                return Results.Problem(statusCode: 403, title: "Access to this folder is not authorized for this device.");
            var offline = includeOffline ?? false;
            var missing = includeMissing ?? false;
            return await media.Manifest(
                auth.ActiveFolderId,
                after ?? 0,
                limit ?? 250,
                includeMissing: missing,
                reconcile: !offline && (!after.HasValue || after == 0),
                context.RequestAborted,
                locationIdFilter: locationId,
                includeOffline: offline,
                includeDeleted: false);
        });
        trusted.MapGet("/media/{id:guid}/locations", (Guid id, HttpContext context) =>
            media.AssetLocations(Auth(context).ActiveFolderId, id));
        trusted.MapGet("/media/{id:guid}/download", (Guid id, HttpContext context) =>
            media.Download(Auth(context).ActiveFolderId, id, attachment: true));
        trusted.MapGet("/media/{id:guid}/stream", (Guid id, HttpContext context) =>
            media.Download(Auth(context).ActiveFolderId, id, attachment: false));
        trusted.MapGet("/media/{id:guid}/thumbnail", (Guid id, HttpContext context) =>
            media.Thumbnail(Auth(context).ActiveFolderId, id, ThumbnailProvider, context.RequestAborted));
        app.MapFallback(() => Results.Problem(statusCode: 404, title: "Endpoint unavailable."));
    }

    private static void LimitJsonBody(HttpContext context, int maxBytes = 4096)
    {
        var feature = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (feature is { IsReadOnly: false })
            feature.MaxRequestBodySize = maxBytes;
        if (!context.Request.HasJsonContentType())
            throw new BadHttpRequestException("Expected application/json.", 415);
    }

    private static AuthenticatedDevice Auth(HttpContext context) => (AuthenticatedDevice)context.Items[typeof(AuthenticatedDevice)]!;
    private static FixedWindowRateLimiter RateLimiter(int permits) => new(new FixedWindowRateLimiterOptions
    {
        PermitLimit = permits,
        Window = TimeSpan.FromMinutes(1),
        QueueLimit = 0,
        AutoReplenishment = true
    });

    private static bool IsLocalV4(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork)
            return false;
        var bytes = address.GetAddressBytes();
        return bytes[0] is 10 or 127 || (bytes[0], bytes[1]) is (169, 254) or (192, 168) or (172, >= 16 and <= 31);
    }

    public async ValueTask DisposeAsync()
    {
        warmupCts.Cancel();
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await app.StopAsync(timeout.Token);
        }
        finally
        {
            try { await app.DisposeAsync(); }
            finally
            {
                await Places.Worker;
                Places.CloseConnections();
                copyEngine.Dispose();
                warmupGate.Dispose();
                warmupCts.Dispose();
                rejectedAuthLimit.Dispose();
                pairingLimit.Dispose();
                destinations.Dispose();
                database.Dispose();
                certificate.Dispose();
                state.Dispose();
            }
        }
    }

    private sealed record ServerIdentity(Guid Id);
    private sealed record PairingRequest(string? Code, string? DeviceName);
    private sealed record Echo(string? Message);
    private sealed record TransferRequest(long? Size, string? Sha256, MediaSource? Media);
    private sealed record VerifyRequest(Guid Id, Guid DestinationId);
    private sealed record DeleteBackupsRequest(IReadOnlyList<BackupDeleteTarget>? Targets);
}
