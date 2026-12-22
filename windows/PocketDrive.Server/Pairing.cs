using System.Runtime.Versioning;
using System.Security.Cryptography;

namespace PocketDrive.Server;

[SupportedOSPlatform("windows")]
internal sealed class Pairing(LocalState state)
{
    private const string DevicesFilename = "devices.json";
    private readonly object sync = new();
    private List<Device> devices = state.Read<List<Device>>(DevicesFilename) ?? [];
    private byte[]? code;
    private long codeTimestamp;

    public int DeviceCount
    {
        get { lock (sync) return devices.Count; }
    }

    public string CreateCode()
    {
        lock (sync)
        {
            ClearCode();
            code = RandomNumberGenerator.GetBytes(12);
            codeTimestamp = TimeProvider.System.GetTimestamp();
            return Convert.ToHexStringLower(code);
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
                if (TimeProvider.System.GetElapsedTime(codeTimestamp) > TimeSpan.FromMinutes(5))
                    ClearCode();
                if (code is null || devices.Count >= 16 || !CryptographicOperations.FixedTimeEquals(code, submitted))
                    return null;

                var token = RandomNumberGenerator.GetBytes(32);
                try
                {
                    var device = new Device(Guid.NewGuid(), deviceName, SHA256.HashData(token));
                    List<Device> updated = [.. devices, device];
                    state.Write(DevicesFilename, updated);
                    devices = updated;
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
        lock (sync)
        {
            return devices.FirstOrDefault(device =>
                CryptographicOperations.FixedTimeEquals(device.TokenHash, digest))?.Id;
        }
    }

    public int RevokeAll()
    {
        lock (sync)
        {
            var count = devices.Count;
            state.Write(DevicesFilename, Array.Empty<Device>());
            devices = [];
            ClearCode();
            return count;
        }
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
