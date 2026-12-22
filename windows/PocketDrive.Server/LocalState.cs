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

    public IEnumerable<string> List(string pattern) => Directory.EnumerateFiles(directory, pattern);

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
