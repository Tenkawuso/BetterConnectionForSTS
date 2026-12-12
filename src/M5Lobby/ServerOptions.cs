using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace BetterConnection.M5Relay;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record ServerOptions
{
    public string StateDirectory { get; init; } = "private";
    public string ListenAddress { get; init; } = "127.0.0.1";
    public string? AdvertisedAddress { get; init; }
    public int HttpsPort { get; init; } = 25568;
    public int RelayPort { get; init; } = 25566;
    public int? AdvertisedRelayPort { get; init; }
    public int IdleSeconds { get; init; } = 21600;
    public string RoomCreationPolicy { get; init; } = "AuthorizedHosts";
    public int MaxRooms { get; init; } = 32;
    public int MaxPlayersPerRoom { get; init; } = 8;
    public int LogMaxBytes { get; init; } = 4194304;
    public int LogBackups { get; init; } = 3;
    public int StatsIntervalSeconds { get; init; } = 60;

    public static ServerOptions Load(string[] args)
    {
        string path = Path.Combine(AppContext.BaseDirectory, "server.json");
        var overrides = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (args.Length % 2 != 0) throw new InvalidDataException();
        for (int i = 0; i < args.Length; i += 2)
        {
            if (!args[i].StartsWith("--") || !overrides.TryAdd(args[i][2..], args[i + 1]))
                throw new InvalidDataException();
        }
        if (overrides.Remove("config", out var selected)) path = Path.GetFullPath(selected);
        // No arguments use server.json next to the executable, independent of the launch directory.
        string json;
        try { json = File.ReadAllText(path); }
        catch (FileNotFoundException) when (selected == null) { json = "{}"; }
        using var document = JsonDocument.Parse(json);
        var names = new HashSet<string>(StringComparer.Ordinal);
        if (document.RootElement.ValueKind != JsonValueKind.Object ||
            document.RootElement.EnumerateObject().Any(p => !names.Add(p.Name))) throw new InvalidDataException();
        var settings = JsonNode.Parse(json)!.AsObject();
        foreach (var (key, value) in overrides)
        {
            var field = typeof(ServerOptions).GetProperties().SingleOrDefault(p =>
                p.Name.Equals(key, StringComparison.OrdinalIgnoreCase)) ?? throw new InvalidDataException();
            if (field.PropertyType == typeof(string)) settings[field.Name] = value;
            else if (int.TryParse(value, out int number)) settings[field.Name] = number;
            else throw new InvalidDataException();
        }
        var config = settings.Deserialize<ServerOptions>() ?? throw new InvalidDataException();
        if (config.RoomCreationPolicy is not ("AuthorizedHosts" or "InvitedUsers") ||
            string.IsNullOrWhiteSpace(config.StateDirectory) ||
            config.HttpsPort is < 1 or > 65535 || config.RelayPort is < 1 or > 65535 ||
            config.AdvertisedRelayPort is < 1 or > 65535 || config.IdleSeconds is < 5 or > 86400 ||
            config.MaxRooms is < 1 or > 32 || config.MaxPlayersPerRoom is < 2 or > 8 ||
            config.LogMaxBytes is < 1024 or > 1073741824 || config.LogBackups is < 1 or > 20 ||
            config.StatsIntervalSeconds is < 0 or > 86400) throw new InvalidDataException();
        return config with { StateDirectory = Path.GetFullPath(config.StateDirectory, Path.GetDirectoryName(path)!) };
    }

    public static IPAddress Address(string? text) =>
        IPAddress.TryParse(text, out var ip) && ip.AddressFamily == AddressFamily.InterNetwork &&
        ip.ToString() == text && ip.GetAddressBytes()[0] is > 0 and < 224
            ? ip : throw new InvalidDataException();
}
