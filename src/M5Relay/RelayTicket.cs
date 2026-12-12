using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BetterConnection.M5Relay;

internal sealed record RelayTicket(Guid Room, Role Role, string Address, int Port, DateTimeOffset Expires, byte[] Key,
    bool Renewable = false)
{
    [JsonIgnore]
    public IPEndPoint Endpoint => new(IPAddress.Parse(Address), Port);

    public static RelayTicket Load(string path, Role role)
    {
        var value = JsonSerializer.Deserialize<RelayTicket>(File.ReadAllBytes(path));
        if (value == null || value.Role != role || value.Key?.Length != RelayWire.KeySize || value.Room == Guid.Empty ||
            !IPAddress.TryParse(value.Address, out var address) || address.AddressFamily != AddressFamily.InterNetwork ||
            address.Equals(IPAddress.Any) || value.Port is < 1 or > 65535 || value.Expires <= DateTimeOffset.UtcNow)
            throw new InvalidDataException("Invalid, expired, or mismatched room ticket.");
        return value;
    }

    public void Write(string path)
    {
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using var file = new FileStream(path, options);
        JsonSerializer.Serialize(file, this);
    }
}
