using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Logging;
using HttpProtocols = Microsoft.AspNetCore.Server.Kestrel.Core.HttpProtocols;

namespace PocketDrive.Server;

[SupportedOSPlatform("windows")]
public sealed class PhaseZeroServer : IAsyncDisposable
{
    private readonly WebApplication app;
    private readonly LocalState state;
    private readonly Pairing pairing;
    private readonly X509Certificate2 certificate;
    private readonly FixedWindowRateLimiter pairingLimit = RateLimiter(12);
    private readonly FixedWindowRateLimiter rejectedAuthLimit = RateLimiter(60);

    private PhaseZeroServer(WebApplication app, LocalState state, Pairing pairing, X509Certificate2 certificate,
        Guid serverId, IPAddress listenAddress)
    {
        this.app = app;
        this.state = state;
        this.pairing = pairing;
        this.certificate = certificate;
        ServerId = serverId.ToString("D");
        ListenAddress = listenAddress;
        CertificateFingerprint = Convert.ToHexStringLower(certificate.GetCertHash(HashAlgorithmName.SHA256));
    }

    public string CertificateFingerprint { get; }
    public string ServerId { get; }
    public int Port { get; private set; }
    public IPAddress ListenAddress { get; }
    public string DataDirectory => state.DirectoryPath;
    public int DeviceCount => pairing.DeviceCount;
    public string CreatePairingCode() => pairing.CreateCode();
    public int RevokeAllDevices() => pairing.RevokeAll();

    public static async Task<PhaseZeroServer> StartAsync(string stateDirectory, IPAddress listenAddress, int port,
        CancellationToken cancellationToken = default)
    {
        if (!IsLocalV4(listenAddress) || port is < 0 or > 65535)
            throw new ArgumentException("Use a specific private, link-local or loopback IPv4 address and a valid TCP port.");

        var localState = new LocalState(stateDirectory);
        X509Certificate2? identity = null;
        PhaseZeroServer? server = null;
        try
        {
            identity = localState.LoadCertificate();
            var now = DateTime.UtcNow;
            if (now < identity.NotBefore.ToUniversalTime() || now > identity.NotAfter.ToUniversalTime())
                throw new InvalidOperationException("The test certificate is outside its validity period. Check the Windows clock.");

            const string serverFilename = "server.json";
            var serverIdentity = localState.Read<ServerIdentity>(serverFilename);
            if (serverIdentity is null)
            {
                serverIdentity = new ServerIdentity(Guid.NewGuid());
                localState.Write(serverFilename, serverIdentity);
            }

            var paired = new Pairing(localState);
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
                options.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(15);
                options.Listen(listenAddress, port, endpoint =>
                {
                    endpoint.Protocols = HttpProtocols.Http1;
                    endpoint.UseHttps(identity);
                });
            });

            var app = builder.Build();
            server = new PhaseZeroServer(app, localState, paired, identity, serverIdentity.Id, listenAddress);
            server.MapEndpoints(new Transfers(localState));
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
                identity?.Dispose();
                localState.Dispose();
            }
            throw;
        }
    }

    private void MapEndpoints(Transfers transfers)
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
        api.MapGet("/server/info", () => Results.Ok(new { serverId = ServerId, name = "PocketDrive", phase = 0 }));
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
            var owner = pairing.Authenticate(context.Request.Headers.Authorization);
            if (owner is null)
            {
                using var lease = rejectedAuthLimit.AttemptAcquire();
                return Results.Problem(statusCode: lease.IsAcquired ? 401 : 429,
                    title: lease.IsAcquired ? "Pair this device on Windows." : "Wait before retrying authentication.");
            }

            context.Items[typeof(Pairing)] = owner.Value;
            return await next(invocation);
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
            LimitJsonBody(context);
            var request = await context.Request.ReadFromJsonAsync<TransferRequest>(context.RequestAborted);
            return request?.Size is long size
                ? transfers.Create(Owner(context), size, request.Sha256)
                : Results.Problem(statusCode: 400, title: "Specify the file size and SHA-256 digest.");
        });
        trusted.MapGet("/transfers/{id:guid}", (Guid id, HttpContext context) =>
            transfers.Get(Owner(context), id, context.RequestAborted));
        trusted.MapPut("/transfers/{id:guid}/chunks/{index:long}", (Guid id, long index, HttpContext context) =>
            transfers.Put(Owner(context), id, index, context.Request, context.RequestAborted));
        trusted.MapPost("/transfers/{id:guid}/complete", (Guid id, HttpContext context) =>
            transfers.Complete(Owner(context), id, context.RequestAborted));
        trusted.MapGet("/transfers/{id:guid}/download", (Guid id, HttpContext context) =>
            transfers.Download(Owner(context), id, context.RequestAborted));
        trusted.MapPost("/transfers/{id:guid}/cancel", (Guid id, HttpContext context) =>
            transfers.Cancel(Owner(context), id, context.RequestAborted));
        app.MapFallback(() => Results.Problem(statusCode: 404, title: "Endpoint unavailable."));
    }

    private static void LimitJsonBody(HttpContext context)
    {
        var feature = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (feature is { IsReadOnly: false })
            feature.MaxRequestBodySize = 4096;
        if (!context.Request.HasJsonContentType())
            throw new BadHttpRequestException("Expected application/json.", 415);
    }

    private static Guid Owner(HttpContext context) => (Guid)context.Items[typeof(Pairing)]!;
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
                rejectedAuthLimit.Dispose();
                pairingLimit.Dispose();
                certificate.Dispose();
                state.Dispose();
            }
        }
    }

    private sealed record ServerIdentity(Guid Id);
    private sealed record PairingRequest(string? Code, string? DeviceName);
    private sealed record Echo(string? Message);
    private sealed record TransferRequest(long? Size, string? Sha256);
}
