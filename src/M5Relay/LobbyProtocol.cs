using System;

namespace BetterConnection.M5Relay;

internal static class LobbyProtocol
{
    public const string GameBuild = "v0.114.0/a7b9a9c0";
    public const string Version = "m5-b5";
}

internal sealed record RoomListing(Guid Id, string Name, string Game, string Protocol, int Players, int Capacity);
internal sealed record PublishRoom(string PublishKey, string HostKey, Guid Instance, string Name, string Game, string Protocol,
    bool Listed, int Players, bool Open, Guid? RepairRoute);
internal sealed record HostedRoom(Guid Id, RelayTicket Route, bool Listed);
internal sealed record JoinRoom(string Game, string Protocol, string? Recovery);
internal sealed record JoinedRoom(RelayTicket Route, string Recovery);
internal sealed record RoomOwner(string HostKey, Guid Instance);
