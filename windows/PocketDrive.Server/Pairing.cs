using System.Runtime.Versioning;
using System.Security.Cryptography;

namespace PocketDrive.Server;

[SupportedOSPlatform("windows")]
internal sealed class Pairing(LocalState state)
{
    private const string DevicesFilename = "devices.json";
    private static readonly TimeSpan CodeLifetime = TimeSpan.FromMinutes(5);
    private readonly object sync = new();
    private List<Device> devices = state.Read<List<Device>>(DevicesFilename) ?? [];
    private readonly Dictionary<Guid, DateTimeOffset> lastSeen = [];
    private byte[]? code;
    private long codeTimestamp;

    public int DeviceCount
    {
        get { lock (sync) return devices.Count; }
    }

    public bool HasActiveSession
    {
        get
        {
            lock (sync)
            {
                ExpireCode();
                return code is not null;
            }
        }
    }

    public IReadOnlyList<TrustedDevice> GetTrustedDevices()
    {
        lock (sync)
        {
            return devices.Select(device => new TrustedDevice(device.Name,
                lastSeen.TryGetValue(device.Id, out var seen) ? seen : null)).ToArray();
        }
    }

    public PairingSession CreateSession()
    {
        lock (sync)
        {
            ClearCode();
            code = RandomNumberGenerator.GetBytes(12);
            codeTimestamp = TimeProvider.System.GetTimestamp();
            return new PairingSession(Convert.ToHexStringLower(code),
                TimeProvider.System.GetUtcNow().Add(CodeLifetime));
        }
    }

    public PairingResponse? Verify(string? submittedCode, string deviceName)
    {
        if (!TryDecode(submittedCode, 12, out var submitted))
            return null;

        lock (sync)
        {
            try
            {
                ExpireCode();
                if (code is null || devices.Count >= 16 || !CryptographicOperations.FixedTimeEquals(code, submitted))
                    return null;

                var token = RandomNumberGenerator.GetBytes(32);
                try
                {
                    var device = new Device(Guid.NewGuid(), deviceName, SHA256.HashData(token));
                    List<Device> updated = [.. devices, device];
                    state.Write(DevicesFilename, updated);
                    devices = updated;
                    lastSeen[device.Id] = TimeProvider.System.GetUtcNow();
                    ClearCode();
                    return new PairingResponse(Convert.ToHexStringLower(token), device.Id);
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(token);
                }
            }
            finally
            {
                CryptographicOperations.ZeroMemory(submitted);
            }
        }
    }

    public Guid? Authenticate(string? authorization)
    {
        if (authorization is null || !authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ||
            !TryDecode(authorization[7..], 32, out var token))
            return null;

        var digest = SHA256.HashData(token);
        CryptographicOperations.ZeroMemory(token);
        try
        {
            lock (sync)
            {
                var device = devices.FirstOrDefault(device =>
                    CryptographicOperations.FixedTimeEquals(device.TokenHash, digest));
                if (device is null)
                    return null;
                lastSeen[device.Id] = TimeProvider.System.GetUtcNow();
                return device.Id;
            }
        }
        finally { CryptographicOperations.ZeroMemory(digest); }
    }

    public int RevokeAll()
    {
        lock (sync)
        {
            var count = devices.Count;
            state.Write(DevicesFilename, Array.Empty<Device>());
            devices = [];
            lastSeen.Clear();
            ClearCode();
            return count;
        }
    }

    private void ExpireCode()
    {
        if (code is not null && TimeProvider.System.GetElapsedTime(codeTimestamp) >= CodeLifetime)
            ClearCode();
    }

    private void ClearCode()
    {
        if (code is not null)
            CryptographicOperations.ZeroMemory(code);
        code = null;
    }

    internal static bool TryDecode(string? value, int bytes, out byte[] decoded)
    {
        decoded = new byte[bytes];
        return value?.Length == bytes * 2 &&
            Convert.FromHexString(value.AsSpan(), decoded, out _, out var written) == System.Buffers.OperationStatus.Done &&
            written == bytes;
    }

    private sealed record Device(Guid Id, string Name, byte[] TokenHash);
}

internal sealed record PairingResponse(string Token, Guid DeviceId);

public sealed class PairingSession(string token, DateTimeOffset expiresAt)
{
    public string Token { get; } = token;
    public DateTimeOffset ExpiresAt { get; } = expiresAt;
}

public sealed record TrustedDevice(string Name, DateTimeOffset? LastSeen);
