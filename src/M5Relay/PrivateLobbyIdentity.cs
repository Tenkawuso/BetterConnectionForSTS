using System.Net;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using System.Text;
using System.Text.Json;

namespace BetterConnection.M5Relay;

internal sealed class PrivateLobbyIdentity : IDisposable
{
    private const string KeyName = "lobby-access.key";
    private const string CertificateName = "lobby-tls.pfx";
    private readonly string _keyPath;
    private byte[] _access;

    public sealed class UnsupportedStorageException() : IOException(
        "Private lobby state on Windows requires paths without EFS encryption or filesystem links. Existing credentials were kept.");

    public X509Certificate2 Certificate { get; }

    public static FileStream LockState(string state, bool privateMode)
    {
        if (privateMode) CheckStorage(state);
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(state);
        else Directory.CreateDirectory(state, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return new FileStream(Path.Combine(state, "lobby.lock"), PrivateOptions(FileMode.OpenOrCreate));
    }

    public static bool IsPrivate(string state) =>
        File.Exists(Path.Combine(state, KeyName)) || File.Exists(Path.Combine(state, CertificateName));

    public PrivateLobbyIdentity(string state, IPAddress bind, IPAddress advertised)
    {
        _keyPath = Path.Combine(state, KeyName);
        string certPath = Path.Combine(state, CertificateName);
        EnsureCertificate(certPath, new[] { IPAddress.Loopback, bind, advertised }.Distinct().ToArray());

        if (!File.Exists(_keyPath))
            WritePrivate(_keyPath, RandomNumberGenerator.GetBytes(32), overwrite: false);
        _access = ReadKey(_keyPath);
        // Windows Schannel needs an imported key container for the lifetime of the certificate.
        Certificate = LoadCertificate(certPath,
            OperatingSystem.IsWindows() ? X509KeyStorageFlags.UserKeySet : X509KeyStorageFlags.EphemeralKeySet);
    }

    private static void EnsureCertificate(string path, IPAddress[] addresses)
    {
        var now = DateTimeOffset.UtcNow;
        bool exists = File.Exists(path);
        var storage = OperatingSystem.IsWindows() ? X509KeyStorageFlags.UserKeySet : X509KeyStorageFlags.EphemeralKeySet;
        using var current = exists ? LoadCertificate(path, storage | X509KeyStorageFlags.Exportable) : null;
        if (current != null && current.NotBefore.ToUniversalTime() <= now.UtcDateTime &&
            current.NotAfter.ToUniversalTime() > now.UtcDateTime.AddDays(30) &&
            addresses.All(ip => Matches(current, ip.ToString()))) return;

        using var key = current == null ? ECDsa.Create(ECCurve.NamedCurves.nistP256)
            : current.GetECDsaPrivateKey() ?? throw new InvalidDataException("Private lobby signing key missing.");
        var request = new CertificateRequest("CN=M5 Private Lobby", key, HashAlgorithmName.SHA256);
        var san = new SubjectAlternativeNameBuilder();
        foreach (var address in addresses) san.AddIpAddress(address);
        request.CertificateExtensions.Add(san.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new("1.3.6.1.5.5.7.3.1") }, true));
        using var certificate = request.CreateSelfSigned(now.AddMinutes(-10), now.AddYears(3));
        WritePrivate(path, certificate.Export(X509ContentType.Pfx), overwrite: exists);
    }

    public bool Authorize(string? text) =>
        LobbyInvitation.TryParseKey(text, out var key) && CryptographicOperations.FixedTimeEquals(key, Volatile.Read(ref _access));

    public void Rotate()
    {
        CheckStorage(Path.GetDirectoryName(_keyPath)!);
        var replacement = RandomNumberGenerator.GetBytes(32);
        WritePrivate(_keyPath, replacement, overwrite: true);
        Volatile.Write(ref _access, replacement);
    }

    public static void Export(string state, string output, string name, string endpoint)
    {
        if (!output.EndsWith(LobbyInvitation.Extension, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Use the .m5invite extension for an invitation.");
        var invite = CreateInvitation(Path.GetFullPath(state), name, endpoint);
        WritePrivate(Path.GetFullPath(output), JsonSerializer.SerializeToUtf8Bytes(invite, LobbyInvitation.Json), overwrite: false);
    }

    public static void ExportHost(string state, string output, string name, string endpoint)
    {
        state = Path.GetFullPath(state);
        output = Path.TrimEndingDirectorySeparator(Path.GetFullPath(output));
        if (Directory.Exists(output) || File.Exists(output))
            throw new InvalidDataException("Use a new output directory for the host bundle.");

        var invite = CreateInvitation(state, name, endpoint);
        var publishPath = Path.Combine(state, LobbyInvitation.PublishTicketName);
        if (OperatingSystem.IsWindows()) CheckWindowsPath(publishPath);
        if (!LobbyInvitation.TryParseKey(File.ReadAllText(publishPath).Trim(), out var publishKey))
            throw new InvalidDataException("Invalid publish ticket.");

        // Publish the pair as a directory after both private files have been written.
        string staging = output + "." + Guid.NewGuid().ToString("N") + ".tmp";
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(staging);
        else Directory.CreateDirectory(staging, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        string invitationPath = Path.Combine(staging, invite.Fingerprint + LobbyInvitation.Extension);
        string ticketPath = Path.Combine(staging, LobbyInvitation.PublishTicketFile(invite.Fingerprint));
        try
        {
            WritePrivate(invitationPath, JsonSerializer.SerializeToUtf8Bytes(invite, LobbyInvitation.Json), overwrite: false);
            WritePrivate(ticketPath, Encoding.ASCII.GetBytes(Convert.ToHexString(publishKey) + "\n"), overwrite: false);
            Directory.Move(staging, output);
        }
        finally
        {
            if (Directory.Exists(staging))
            {
                File.Delete(ticketPath);
                File.Delete(invitationPath);
                Directory.Delete(staging);
            }
        }
    }

    private static LobbyInvitation CreateInvitation(string state, string name, string endpoint)
    {
        var uri = LobbyInvitation.ParseEndpoint(endpoint);
        CheckStorage(state);
        using var certificate = LoadCertificate(Path.Combine(state, CertificateName));
        if (!Matches(certificate, uri.Host))
            throw new InvalidDataException("The directory IPv4 address is not on the server certificate.");
        var invite = new LobbyInvitation(1, name, endpoint, Convert.ToHexString(LobbyInvitation.PublicKeyHash(certificate)),
            Convert.ToHexString(ReadKey(Path.Combine(state, KeyName))));
        _ = invite.Validate();
        return invite;
    }

    private static byte[] ReadKey(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (stream.Length != 32) throw new InvalidDataException("Invalid lobby access key.");
        byte[] key = new byte[32];
        stream.ReadExactly(key);
        return key;
    }

    private static bool Matches(X509Certificate2 certificate, string host) =>
        certificate.MatchesHostname(host, allowWildcards: false, allowCommonName: false);

    private static X509Certificate2 LoadCertificate(string path, X509KeyStorageFlags flags = X509KeyStorageFlags.EphemeralKeySet)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        using var bytes = new MemoryStream();
        stream.CopyTo(bytes);
        return new X509Certificate2(bytes.ToArray(), (string?)null, flags);
    }

    private static FileStreamOptions PrivateOptions(FileMode mode)
    {
        var options = new FileStreamOptions { Mode = mode, Access = FileAccess.ReadWrite, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        return options;
    }

    internal static void WritePrivate(string path, byte[] data, bool overwrite)
    {
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = OperatingSystem.IsWindows() ? CreateWindowsPrivateFile(temporary, overwrite ? path : null)
                : new FileStream(temporary, PrivateOptions(FileMode.CreateNew)))
            {
                stream.Write(data);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite);
        }
        finally { File.Delete(temporary); }
    }

    private static void CheckStorage(string state)
    {
        if (!OperatingSystem.IsWindows()) return;
        for (DirectoryInfo? part = new DirectoryInfo(state); part != null; part = part.Parent)
            CheckWindowsPath(part.FullName);

        CheckWindowsPath(Path.Combine(state, KeyName));
        CheckWindowsPath(Path.Combine(state, CertificateName));
        CheckWindowsPath(Path.Combine(state, "lobby.lock"));
    }

    private static void CheckWindowsPath(string path)
    {
        const FileAttributes unsupported = FileAttributes.Encrypted | FileAttributes.ReparsePoint;
        try
        {
            if ((File.GetAttributes(path) & unsupported) != 0)
                throw new UnsupportedStorageException();
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
    }

    [SupportedOSPlatform("windows")]
    internal static void ProtectLegacyTicket(string path)
    {
        CheckWindowsPath(path);
        var file = new FileInfo(path);
        var security = file.GetAccessControl(AccessControlSections.Access);
        if (security.AreAccessRulesProtected) return;
        // Older installs inherited the parent directory ACL. Keep explicit grants.
        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User ?? throw new InvalidOperationException("The Windows account SID is unavailable.");
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.FullControl, AccessControlType.Allow));
        file.SetAccessControl(security);
    }

    [SupportedOSPlatform("windows")]
    private static FileStream CreateWindowsPrivateFile(string path, string? previousPath)
    {
        var security = previousPath == null ? new FileSecurity()
            : new FileInfo(previousPath).GetAccessControl(AccessControlSections.Access);
        if (previousPath == null)
        {
            using var identity = WindowsIdentity.GetCurrent();
            var user = identity.User ?? throw new InvalidOperationException("The Windows account SID is unavailable.");
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            security.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.FullControl, AccessControlType.Allow));
        }
        return new FileInfo(path).Create(FileMode.CreateNew, FileSystemRights.Write, FileShare.None,
            bufferSize: 4096, FileOptions.None, security);
    }

    public void Dispose() => Certificate.Dispose();
}
