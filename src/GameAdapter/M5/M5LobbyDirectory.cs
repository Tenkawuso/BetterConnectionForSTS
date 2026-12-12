#if BC_M5
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Json;
using System.Net.Security;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BetterConnection.M5Relay;

namespace BetterConnection.GameAdapter.M5;

internal sealed record LobbyEndpoint(Uri Address, string? Fingerprint = null)
{
    public static LobbyEndpoint Restore(string address, string? fingerprint = null)
    {
        if (!Uri.TryCreate(address.Trim(), UriKind.Absolute, out var uri) ||
            (uri.Scheme != "https" && (uri.Scheme != "http" || !uri.IsLoopback)) ||
            uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            throw new InvalidDataException("Use HTTPS or a loopback HTTP service address.");

        if (fingerprint != null)
        {
            if (!LobbyInvitation.TryParseKey(fingerprint, out _) || uri.Scheme != "https" ||
                uri != LobbyInvitation.ParseEndpoint($"{uri.Host}:{uri.Port}"))
                throw new InvalidDataException("Invalid pinned lobby address.");
            return new LobbyEndpoint(uri, fingerprint.ToUpperInvariant());
        }

        return new LobbyEndpoint(new Uri(uri.GetLeftPart(UriPartial.Path).TrimEnd('/') + "/"));
    }

    public static LobbyEndpoint FromInvitation(LobbyInvitation invitation) =>
        new(invitation.Validate(), invitation.Fingerprint.ToUpperInvariant());
}

internal static class M5LobbyInvitations
{
    public static string Folder => Path.Combine(Path.GetDirectoryName(typeof(M5LobbyInvitations).Assembly.Location)!, "servers");

    public static LobbyInvitation[] Read()
    {
        var invites = new List<LobbyInvitation>();
        string[] files;
        try { files = Directory.GetFiles(Folder, "*" + LobbyInvitation.Extension); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
        Array.Sort(files, StringComparer.Ordinal);
        foreach (string file in files)
        {
            try { invites.Add(LobbyInvitation.Read(file)); }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException) { }
        }
        return invites.ToArray();
    }

    public static string? ReadPublishKey(LobbyEndpoint endpoint)
    {
        if (endpoint.Fingerprint is not { } fingerprint ||
            !LobbyInvitation.TryParseKey(fingerprint, out _)) return null;

        try
        {
            using var stream = File.OpenRead(Path.Combine(Folder, LobbyInvitation.PublishTicketFile(fingerprint)));
            if (stream.Length > 4096) return null;
            using var reader = new StreamReader(stream);
            string key = reader.ReadToEnd().Trim();
            return LobbyInvitation.TryParseKey(key, out _) ? key : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static string AccessKey(LobbyEndpoint endpoint)
    {
        var keys = Read().Where(invitation => LobbyEndpoint.FromInvitation(invitation) == endpoint)
            .Select(invitation => invitation.AccessKey.ToUpperInvariant()).Distinct().Take(2).ToArray();
        if (keys.Length != 1) throw new IOException("Install one current invitation for this server.");
        return keys[0];
    }
}

internal sealed class M5LobbyDirectory : IDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly LobbyEndpoint _endpoint;
    private readonly HttpClient _http;

    public M5LobbyDirectory(LobbyEndpoint endpoint)
    {
        _endpoint = endpoint;
        var handler = new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false };
        if (endpoint.Fingerprint != null)
        {
            if (endpoint.Address.Scheme != "https" || !LobbyInvitation.TryParseKey(endpoint.Fingerprint, out var pin))
                throw new InvalidDataException("Invalid pinned lobby address.");
            handler.SslOptions.RemoteCertificateValidationCallback = (_, certificate, _, errors) =>
            {
                // The invitation supplies trust for a self-signed certificate. Keep endpoint identity checks enabled.
                if (certificate == null || (errors & ~SslPolicyErrors.RemoteCertificateChainErrors) != SslPolicyErrors.None)
                    return false;
                using var leaf = new System.Security.Cryptography.X509Certificates.X509Certificate2(certificate);
                var now = DateTime.UtcNow;
                return leaf.NotBefore.ToUniversalTime() <= now && now <= leaf.NotAfter.ToUniversalTime() &&
                    CryptographicOperations.FixedTimeEquals(pin, LobbyInvitation.PublicKeyHash(leaf));
            };
        }
        _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(4) };
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, object? data, CancellationToken token)
    {
        using var request = new HttpRequestMessage(method, new Uri(_endpoint.Address, path));
        if (data != null) request.Content = JsonContent.Create(data, data.GetType(), options: Json);
        if (_endpoint.Fingerprint != null)
            request.Headers.Add(LobbyInvitation.Header, M5LobbyInvitations.AccessKey(_endpoint));
        return await _http.SendAsync(request, token);
    }

    public async Task<(RoomListing[] Rooms, bool Invited, int Capacity)> ListAsync(CancellationToken token)
    {
        using var response = await SendAsync(HttpMethod.Get, "rooms", null, token);
        response.EnsureSuccessStatusCode();
        bool invited = _endpoint.Fingerprint != null &&
            response.Headers.TryGetValues(LobbyProtocol.PolicyHeader, out var policy) &&
            policy.SequenceEqual(new[] { "InvitedUsers" });
        int capacity = response.Headers.TryGetValues(LobbyProtocol.CapacityHeader, out var limit) &&
            int.TryParse(limit.FirstOrDefault(), out int max) && max is >= 2 and <= LobbyProtocol.MaxCapacity
            ? max : LobbyProtocol.MaxCapacity;
        return (await response.Content.ReadFromJsonAsync<RoomListing[]>(Json, token) ?? [], invited, capacity);
    }

    public async Task<T> PostAsync<T>(string path, object data, CancellationToken token) where T : class
    {
        using var response = await SendAsync(HttpMethod.Post, path, data, token);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<T>(Json, token) ?? throw new IOException("Invalid lobby response.");
    }

    public async Task WithdrawAsync(string path, RoomOwner owner)
    {
        using var response = await SendAsync(HttpMethod.Post, path, owner, CancellationToken.None);
    }

    public void Dispose() => _http.Dispose();
}
#endif
