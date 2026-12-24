using System.Runtime.Versioning;
using System.Security.Cryptography;

namespace PocketDrive.Server;

internal sealed record AuthenticatedDevice(Guid DeviceId, Guid ActiveFolderId);

[SupportedOSPlatform("windows")]
internal sealed class Pairing
{
    private const int MaxActiveDevices = 16;
    private static readonly TimeSpan CodeLifetime = TimeSpan.FromMinutes(5);
    private readonly LocalDatabase db;
    private readonly UserFolders folders;
    private readonly object sync = new();
    private List<DeviceRow> devices;
    private readonly Dictionary<Guid, DateTimeOffset> lastSeen = [];
    private readonly Dictionary<Guid, long> lastSeenPersistedTick = [];
    private byte[]? code;
    private long codeTimestamp;
    private Guid? pendingFolderId;
    private Guid? pendingProfileId;

    public Pairing(LocalDatabase db, UserFolders folders)
    {
        this.db = db;
        this.folders = folders;
        devices = LoadDevices();
        foreach (var device in devices)
            if (device.LastSeenAt is long ms)
                lastSeen[device.Id] = DateTimeOffset.FromUnixTimeMilliseconds(ms);
    }

    public int DeviceCount
    {
        get { lock (sync) return devices.Count(d => d.RevokedAt is null); }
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

    public IReadOnlyList<TrustedDevice> GetTrustedDevices(bool includeRevoked = false)
    {
        return db.Read(conn =>
        {
            var list = new List<TrustedDevice>();
            using var cmd = conn.CreateCommand();
            var filter = includeRevoked ? "" : "WHERE d.revoked_at IS NULL";
            cmd.CommandText = $"""
                SELECT d.device_id, d.name, d.active_folder_id, f.display_name, f.profile_id, p.display_name,
                       d.last_seen_at, d.revoked_at
                FROM paired_devices d
                JOIN user_folders f ON f.folder_id = d.active_folder_id
                JOIN user_profiles p ON p.profile_id = f.profile_id
                {filter}
                ORDER BY d.revoked_at IS NOT NULL ASC, d.name COLLATE NOCASE ASC;
                """;
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var id = LocalDatabase.ReadGuid(reader, 0);
                DateTimeOffset? seen;
                lock (sync)
                {
                    seen = lastSeen.TryGetValue(id, out var s)
                        ? s
                        : LocalDatabase.ReadNullableInt64(reader, 6) is long ms
                            ? DateTimeOffset.FromUnixTimeMilliseconds(ms)
                            : null;
                }
                var revokedAt = LocalDatabase.ReadNullableInt64(reader, 7) is long r
                    ? DateTimeOffset.FromUnixTimeMilliseconds(r)
                    : (DateTimeOffset?)null;
                list.Add(new TrustedDevice(
                    reader.GetString(1),
                    seen,
                    id,
                    LocalDatabase.ReadGuid(reader, 2),
                    reader.GetString(3),
                    LocalDatabase.ReadGuid(reader, 4),
                    reader.GetString(5),
                    revokedAt));
            }
            return list;
        });
    }

    public PairingSession CreateSession(Guid? targetFolderId = null, Guid? targetProfileId = null)
    {
        if (targetFolderId is { } fid)
        {
            var folder = folders.GetFolder(fid) ?? throw new ArgumentException("Selected folder was not found.");
            if (folder.Archived)
                throw new ArgumentException("Cannot pair directly to an archived folder.");
        }
        else if (targetProfileId is { } pid)
        {
            if (folders.ListProfiles(includeArchived: true).All(p => p.ProfileId != pid))
                throw new ArgumentException("Selected profile was not found.");
        }

        lock (sync)
        {
            ClearCode();
            code = RandomNumberGenerator.GetBytes(12);
            codeTimestamp = TimeProvider.System.GetTimestamp();
            pendingFolderId = targetFolderId;
            pendingProfileId = targetProfileId;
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
                if (code is null || devices.Count(d => d.RevokedAt is null) >= MaxActiveDevices ||
                    !CryptographicOperations.FixedTimeEquals(code, submitted))
                    return null;

                var token = RandomNumberGenerator.GetBytes(32);
                try
                {
                    var deviceId = Guid.NewGuid();
                    var hash = SHA256.HashData(token);
                    var nowOffset = TimeProvider.System.GetUtcNow();
                    var nowMs = nowOffset.ToUnixTimeMilliseconds();
                    var chosenFolderId = pendingFolderId;
                    var chosenProfileId = pendingProfileId ?? folders.DefaultProfileId;
                    Guid activeFolderId = Guid.Empty;

                    db.Write((conn, tx) =>
                    {
                        if (chosenFolderId is { } existingFolder)
                        {
                            activeFolderId = existingFolder;
                        }
                        else
                        {
                            var created = UserFolders.CreateFolderInTransaction(conn, tx, chosenProfileId, deviceName, deviceId, nowMs);
                            activeFolderId = created.FolderId;
                        }

                        using var cmd = conn.CreateCommand();
                        cmd.Transaction = tx;
                        cmd.CommandText = """
                            INSERT INTO paired_devices(device_id, name, token_hash, active_folder_id, last_seen_at, revoked_at, created_at)
                            VALUES ($id, $name, $hash, $folder, $now, NULL, $now);
                            """;
                        cmd.Parameters.AddWithValue("$id", deviceId.ToString("D"));
                        cmd.Parameters.AddWithValue("$name", deviceName);
                        cmd.Parameters.AddWithValue("$hash", hash);
                        cmd.Parameters.AddWithValue("$folder", activeFolderId.ToString("D"));
                        cmd.Parameters.AddWithValue("$now", nowMs);
                        cmd.ExecuteNonQuery();
                    });

                    devices.Add(new DeviceRow(deviceId, deviceName, hash, activeFolderId, nowMs, null));
                    lastSeen[deviceId] = nowOffset;
                    lastSeenPersistedTick[deviceId] = Environment.TickCount64;
                    ClearCode();
                    return new PairingResponse(Convert.ToHexStringLower(token), deviceId);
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

    public AuthenticatedDevice? Authenticate(string? authorization)
    {
        if (authorization is null || !authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ||
            !TryDecode(authorization[7..], 32, out var token))
            return null;

        var digest = SHA256.HashData(token);
        CryptographicOperations.ZeroMemory(token);
        Guid matchedId = Guid.Empty;
        Guid activeFolderId = Guid.Empty;
        var persistLastSeen = false;
        var nowOffset = TimeProvider.System.GetUtcNow();
        try
        {
            lock (sync)
            {
                var device = devices.FirstOrDefault(d => d.RevokedAt is null &&
                    CryptographicOperations.FixedTimeEquals(d.TokenHash, digest));
                if (device is null)
                    return null;
                matchedId = device.Id;
                activeFolderId = device.ActiveFolderId;
                lastSeen[matchedId] = nowOffset;
                var tick = Environment.TickCount64;
                if (!lastSeenPersistedTick.TryGetValue(matchedId, out var lastTick) || tick - lastTick >= 60_000)
                {
                    lastSeenPersistedTick[matchedId] = tick;
                    persistLastSeen = true;
                }
            }
        }
        finally { CryptographicOperations.ZeroMemory(digest); }

        if (persistLastSeen)
        {
            try
            {
                db.Write((conn, tx) =>
                {
                    using var cmd = conn.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText = "UPDATE paired_devices SET last_seen_at = $now WHERE device_id = $id;";
                    cmd.Parameters.AddWithValue("$now", nowOffset.ToUnixTimeMilliseconds());
                    cmd.Parameters.AddWithValue("$id", matchedId.ToString("D"));
                    cmd.ExecuteNonQuery();
                });
            }
            catch { }
        }
        return new AuthenticatedDevice(matchedId, activeFolderId);
    }

    public bool RevokeDevice(Guid deviceId)
    {
        var now = TimeProvider.System.GetUtcNow().ToUnixTimeMilliseconds();
        var updated = db.Write((conn, tx) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "UPDATE paired_devices SET revoked_at = $now WHERE device_id = $id AND revoked_at IS NULL;";
            cmd.Parameters.AddWithValue("$now", now);
            cmd.Parameters.AddWithValue("$id", deviceId.ToString("D"));
            return cmd.ExecuteNonQuery();
        });
        if (updated == 0)
            return false;
        lock (sync)
        {
            for (var i = 0; i < devices.Count; i++)
            {
                if (devices[i].Id == deviceId)
                    devices[i] = devices[i] with { RevokedAt = now };
            }
        }
        return true;
    }

    public int RevokeAll()
    {
        var now = TimeProvider.System.GetUtcNow().ToUnixTimeMilliseconds();
        var count = db.Write((conn, tx) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "UPDATE paired_devices SET revoked_at = $now WHERE revoked_at IS NULL;";
            cmd.Parameters.AddWithValue("$now", now);
            return cmd.ExecuteNonQuery();
        });
        lock (sync)
        {
            for (var i = 0; i < devices.Count; i++)
            {
                if (devices[i].RevokedAt is null)
                    devices[i] = devices[i] with { RevokedAt = now };
            }
            ClearCode();
        }
        return count;
    }

    public void RenameDevice(Guid deviceId, string newName)
    {
        var trimmed = newName?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(trimmed) || trimmed.Length > 80 || trimmed.Any(char.IsControl))
            throw new ArgumentException("Provide a device name of up to 80 characters.");
        db.Write((conn, tx) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "UPDATE paired_devices SET name = $name WHERE device_id = $id;";
            cmd.Parameters.AddWithValue("$name", trimmed);
            cmd.Parameters.AddWithValue("$id", deviceId.ToString("D"));
            if (cmd.ExecuteNonQuery() == 0)
                throw new ArgumentException("Device was not found.");
        });
        lock (sync)
        {
            for (var i = 0; i < devices.Count; i++)
                if (devices[i].Id == deviceId)
                    devices[i] = devices[i] with { Name = trimmed };
        }
    }

    public void AssignDeviceFolder(Guid deviceId, Guid folderId)
    {
        var folder = folders.GetFolder(folderId) ?? throw new ArgumentException("Folder was not found.");
        if (folder.Archived)
            throw new ArgumentException("Cannot assign a device to an archived folder.");
        db.Write((conn, tx) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "UPDATE paired_devices SET active_folder_id = $folder WHERE device_id = $id;";
            cmd.Parameters.AddWithValue("$folder", folderId.ToString("D"));
            cmd.Parameters.AddWithValue("$id", deviceId.ToString("D"));
            if (cmd.ExecuteNonQuery() == 0)
                throw new ArgumentException("Device was not found.");
        });
        lock (sync)
        {
            for (var i = 0; i < devices.Count; i++)
                if (devices[i].Id == deviceId)
                    devices[i] = devices[i] with { ActiveFolderId = folderId };
        }
    }

    private List<DeviceRow> LoadDevices() => db.Read(conn =>
    {
        var list = new List<DeviceRow>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT device_id, name, token_hash, active_folder_id, last_seen_at, revoked_at FROM paired_devices;";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new DeviceRow(
                LocalDatabase.ReadGuid(reader, 0),
                reader.GetString(1),
                (byte[])reader[2],
                LocalDatabase.ReadGuid(reader, 3),
                LocalDatabase.ReadNullableInt64(reader, 4),
                LocalDatabase.ReadNullableInt64(reader, 5)));
        }
        return list;
    });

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
        pendingFolderId = null;
        pendingProfileId = null;
    }

    internal static bool TryDecode(string? value, int bytes, out byte[] decoded)
    {
        decoded = new byte[bytes];
        return value?.Length == bytes * 2 &&
            Convert.FromHexString(value.AsSpan(), decoded, out _, out var written) == System.Buffers.OperationStatus.Done &&
            written == bytes;
    }

    private sealed record DeviceRow(Guid Id, string Name, byte[] TokenHash, Guid ActiveFolderId, long? LastSeenAt, long? RevokedAt);
}

internal sealed record PairingResponse(string Token, Guid DeviceId);

public sealed class PairingSession(string token, DateTimeOffset expiresAt)
{
    public string Token { get; } = token;
    public DateTimeOffset ExpiresAt { get; } = expiresAt;
}
