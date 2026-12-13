using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;

namespace BetterConnection.M5Relay;

internal sealed record LobbyInvitation(int Version, string Name, string Endpoint, string Fingerprint, string AccessKey)
{
    public const string Header = "X-M5-Access";
    public const string Extension = ".m5invite";
    public const string PublishTicketName = "publish.ticket";
    public static string PublishTicketFile(string fingerprint) => fingerprint + "." + PublishTicketName;
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public Uri Validate()
    {
        if (Version != 1 || Name is not { Length: >= 1 and <= 48 } || Array.Exists(Name.ToCharArray(), char.IsControl) ||
            !TryParseKey(Fingerprint, out _) || !TryParseKey(AccessKey, out _))
            throw new InvalidDataException("Invalid private lobby invitation.");
        return ParseEndpoint(Endpoint);
    }

    public static Uri ParseEndpoint(string? endpoint)
    {
        if (endpoint == null || !IPEndPoint.TryParse(endpoint, out var address) ||
            address.AddressFamily != AddressFamily.InterNetwork || address.Port == 0 ||
            address.Address.Equals(IPAddress.Any) || address.Address.Equals(IPAddress.Broadcast) ||
            address.Address.ToString() + ":" + address.Port != endpoint)
            throw new InvalidDataException("Enter the directory's numeric IPv4 address and TCP port.");
        return new UriBuilder("https", address.Address.ToString(), address.Port).Uri;
    }

    public static LobbyInvitation Read(string path)
    {
        using var stream = File.OpenRead(path);
        if (stream.Length > 4096) throw new InvalidDataException("Invalid private lobby invitation.");
        var invitation = JsonSerializer.Deserialize<LobbyInvitation>(stream, Json)
            ?? throw new InvalidDataException("Invalid private lobby invitation.");
        _ = invitation.Validate();
        return invitation;
    }

    public static byte[] PublicKeyHash(X509Certificate2 certificate) =>
        SHA256.HashData(certificate.PublicKey.ExportSubjectPublicKeyInfo());

    public static bool TryParseKey(string? value, out byte[] key)
    {
        key = [];
        if (value is not { Length: 64 }) return false;
        try { key = Convert.FromHexString(value); return true; }
        catch (FormatException) { return false; }
    }
}
