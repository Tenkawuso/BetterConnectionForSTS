using System;
using System.Text.Json.Serialization;

namespace BetterConnection.M5Relay;

internal static class LobbyProtocol
{
    public const string GameBuild = "v0.115.0/5b7e59a8";
    public const string Version = "m5-b5";
    public const string MultiVersion = "m5-c1";
    public const string CheckpointVersion = "m5-c3";
    public const string PolicyHeader = "X-M5-Room-Creation";
    public const string CapacityHeader = "X-M5-Max-Players";
    public const int MaxCapacity = 8;

    public static bool IsCompatible(string game, string protocol) =>
        game == GameBuild && (protocol == Version || IsMulti(protocol));

    public static bool IsMulti(string protocol) => protocol is MultiVersion or CheckpointVersion;
}

internal sealed record RoomListing(Guid Id, string Name, string Game, string Protocol, int Players, int Capacity,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Available = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Ascension = null);
internal sealed record PublishRoom(string PublishKey, string HostKey, Guid Instance, string Name, string Game, string Protocol,
    bool Listed, int Players, bool Open, Guid? RepairRoute, int Capacity = 2,
    ulong[]? Roster = null, bool InRun = false, Guid[]? RepairRoutes = null, bool Resume = false, int? Ascension = null);
internal sealed record HostedRoom(Guid Id, RelayTicket Route, bool Listed, RelayTicket[]? Routes = null);
internal sealed record JoinRoom(string Game, string Protocol, string? Recovery, ulong? PeerId = null);
internal sealed record JoinedRoom(RelayTicket Route, string Recovery);
internal sealed record RoomOwner(string HostKey, Guid Instance);
