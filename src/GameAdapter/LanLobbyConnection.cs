using System;
using System.Runtime.CompilerServices;
using BetterConnection.Transport;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Connection;

namespace BetterConnection.GameAdapter;

internal static class LanLobbyConnection
{
    internal sealed record HostEndpoint(ushort Port, string BindAddress);

    private static readonly ConditionalWeakTable<NetHostGameService, HostEndpoint> HostEndpoints = new();
    private static readonly ConditionalWeakTable<IClientConnectionInitializer, object> FirstJoins = new();
    [ThreadStatic] private static string? _requestedBindAddress;

    public static NetErrorInfo? StartHost(NetHostGameService service, ushort port, string bindAddress, int capacity)
    {
        string? previous = _requestedBindAddress;
        _requestedBindAddress = bindAddress;
        try
        {
            NetErrorInfo? error = service.StartENetHost(port, capacity);
            if (error == null) LanPlayerIdentity.StartHost(service);
            return error;
        }
        finally
        {
            _requestedBindAddress = previous;
        }
    }

    public static string GetRequestedBindAddress() => _requestedBindAddress ?? LanEndpoint.AutomaticBindAddress;

    public static void RememberHostEndpoint(NetHostGameService service, ushort port) =>
        HostEndpoints.AddOrUpdate(service, new HostEndpoint(port, GetRequestedBindAddress()));

    public static HostEndpoint GetHostEndpoint(NetHostGameService service) =>
        HostEndpoints.TryGetValue(service, out var endpoint) ? endpoint : new HostEndpoint(LanEndpoint.LegacyPort, LanEndpoint.AutomaticBindAddress);

    // The native ENet host uses 1. Reserve it and 0, the unset identifier.
    public static ulong CreateGuestId() => BitConverter.ToUInt64(Guid.NewGuid().ToByteArray()) | (1UL << 62);

    public static ENetClientConnectionInitializer CreateFirstJoin(string address, ushort port, ulong? guestId = null)
    {
        var initializer = new ENetClientConnectionInitializer(guestId ?? CreateGuestId(), address, port);
        FirstJoins.Add(initializer, new object());
        return initializer;
    }

    public static bool IsFirstJoin(IClientConnectionInitializer initializer) => FirstJoins.TryGetValue(initializer, out _);
}
