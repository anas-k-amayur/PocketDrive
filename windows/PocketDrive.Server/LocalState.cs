using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;

namespace PocketDrive.Server;

[SupportedOSPlatform("windows")]
internal sealed class LocalState : IDisposable
{
    private readonly FileStream processLock;
    private readonly string directory;

    public LocalState(string directory)
    {
        this.directory = Path.GetFullPath(directory);
        var drive = new DriveInfo(Path.GetPathRoot(this.directory)!);
        if (drive.DriveType != DriveType.Fixed)
            throw new IOException("Use a private directory on a fixed local Windows drive for test state.");

        for (var node = new DirectoryInfo(this.directory); node is not null; node = node.Parent)
            if (node.Exists)
                RejectReparsePoint(node.FullName);

        Directory.CreateDirectory(this.directory);
        var lockPath = PathFor("server.lock");
        processLock = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    public string DirectoryPath => directory;

    public string PathFor(string name)
    {
        if (Path.GetFileName(name) != name)
            throw new ArgumentException("Expected a local state filename.", nameof(name));
        var path = Path.Combine(directory, name);
        RejectReparsePoint(path);
        return path;
    }

    public string SubdirectoryPath(params string[] segments)
    {
        var path = directory;
        foreach (var segment in segments)
        {
            if (string.IsNullOrWhiteSpace(segment) || Path.GetFileName(segment) != segment || segment is "." or "..")
                throw new ArgumentException("Expected a relative directory segment.", nameof(segments));
            path = Path.Combine(path, segment);
            RejectReparsePoint(path);
        }
        return path;
    }

    public bool HasFile(string name) => File.Exists(PathFor(name));

    public IReadOnlyList<string> List(string pattern) => Directory.EnumerateFiles(directory, pattern).ToArray();

    public static bool CopyLegacyPhase0IfNeeded(string targetDirectory, string legacyDirectory)
    {
        var target = Path.GetFullPath(targetDirectory);
        var legacy = Path.GetFullPath(legacyDirectory);
        if (target.Equals(legacy, StringComparison.OrdinalIgnoreCase) || !Directory.Exists(legacy))
            return false;
        if (File.Exists(Path.Combine(target, "pocketdrive.db")) ||
            File.Exists(Path.Combine(target, "migrated-from-phase0.json")))
            return false;

        var markers = new[] { "server.json", "devices.json", "backup-destinations.json" };
        var hasLegacyState = markers.Any(name => File.Exists(Path.Combine(legacy, name))) ||
            Directory.EnumerateFiles(legacy, "*.media.json").Any();
        if (!hasLegacyState)
            return false;

        var drive = new DriveInfo(Path.GetPathRoot(target)!);
        if (drive.DriveType != DriveType.Fixed)
            throw new IOException("Use a private directory on a fixed local Windows drive for PocketDrive data.");

        for (var node = new DirectoryInfo(target); node is not null; node = node.Parent)
            if (node.Exists)
                RejectReparsePoint(node.FullName);

        Directory.CreateDirectory(target);
        var patterns = new[] { "server.json", "identity.dpapi", "devices.json", "backup-destinations.json",
            "*.media.json", "*.media-transfer.json", "*.transfer.json", "*.part", "*.bin" };
        var copied = new List<string>();
        foreach (var pattern in patterns)
        {
            foreach (var source in Directory.EnumerateFiles(legacy, pattern))
            {
                RejectReparsePoint(source);
                var name = Path.GetFileName(source);
                var destination = Path.Combine(target, name);
                if (File.Exists(destination))
                    continue;
                var temp = Path.Combine(target, Guid.NewGuid().ToString("N") + ".tmp");
                try
                {
                    using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read))
                    using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        input.CopyTo(output);
                        output.Flush(flushToDisk: true);
                    }
                    File.Move(temp, destination, overwrite: false);
                    copied.Add(name);
                }
                finally
                {
                    if (File.Exists(temp))
                        File.Delete(temp);
                }
            }
        }

        var receipt = new Phase0CopyReceipt(legacy, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), copied.Count);
        var receiptTemp = Path.Combine(target, Guid.NewGuid().ToString("N") + ".tmp");
        var receiptPath = Path.Combine(target, "migrated-from-phase0.json");
        try
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(receipt);
            using (var output = new FileStream(receiptTemp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                output.Write(bytes);
                output.Flush(flushToDisk: true);
            }
            File.Move(receiptTemp, receiptPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(receiptTemp))
                File.Delete(receiptTemp);
        }
        return true;
    }

    internal static void CheckReparsePoint(string path) => RejectReparsePoint(path);

    private sealed record Phase0CopyReceipt(string SourceDirectory, long MigratedAt, int CopiedFiles);

    public T? Read<T>(string name) where T : class
    {
        var path = PathFor(name);
        if (!File.Exists(path))
            return null;
        using var stream = File.OpenRead(path);
        return JsonSerializer.Deserialize<T>(stream) ?? throw new JsonException("Missing state.");
    }

    public void Write<T>(string name, T value)
        => WriteBytes(name, JsonSerializer.SerializeToUtf8Bytes(value));

    public void WriteBytes(string name, byte[] bytes)
    {
        var path = PathFor(name);
        var temporaryPath = PathFor(Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }

            File.Move(temporaryPath, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporaryPath);
        }
    }

    public X509Certificate2 LoadCertificate()
    {
        const string name = "identity.dpapi";
        var path = PathFor(name);
        if (File.Exists(path))
        {
            var bytes = ProtectedData.Unprotect(File.ReadAllBytes(path), null, DataProtectionScope.CurrentUser);
            try
            {
                return X509CertificateLoader.LoadPkcs12(bytes, null, X509KeyStorageFlags.UserKeySet);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(bytes);
            }
        }

        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=PocketDrive Phase 0", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new("1.3.6.1.5.5.7.3.1") }, false));
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(3));
        var pfx = certificate.Export(X509ContentType.Pkcs12);
        try
        {
            WriteBytes(name, ProtectedData.Protect(pfx, null, DataProtectionScope.CurrentUser));
            return X509CertificateLoader.LoadPkcs12(pfx, null, X509KeyStorageFlags.UserKeySet);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(pfx);
        }
    }

    private static void RejectReparsePoint(string path)
    {
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("A PocketDrive test state path is a reparse point.");
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
    }

    public void Dispose() => processLock.Dispose();
}
