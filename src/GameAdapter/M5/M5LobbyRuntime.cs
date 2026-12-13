#if BC_M5
using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using BetterConnection.GameAdapter.Diagnostics;
using BetterConnection.GameAdapter.UI;
using BetterConnection.M5Relay;
using BetterConnection.Persistence;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Connection;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;

[assembly: System.Runtime.Versioning.SupportedOSPlatform("windows")]

namespace BetterConnection.GameAdapter.M5;

internal static class M5LobbyRuntime
{
    public static readonly bool Enabled = File.Exists(Path.Combine(
        Path.GetDirectoryName(typeof(M5LobbyRuntime).Assembly.Location)!, "m5-lobby.enabled"));
    private static BridgeLease? _guestBridge;
    private static NetClientGameService? _guestService;
    public static bool HasGuestRelay => _guestBridge != null && _guestService?.IsConnected == true;
    public static int? GuestRelayMilliseconds => HasGuestRelay ? _guestBridge?.RoundTripMilliseconds : null;
    private static HostPublication? _host;
    internal static bool RetryingHostAuthorization => _host?.RetryingAuthorization == true;
    private sealed record GuestRoute(string Service, Guid Room, string Recovery, string? Fingerprint = null, string Protocol = LobbyProtocol.Version);
    private sealed record HostRoute(string Service, string PublishKey, string Key, string Name, string Run, string? Fingerprint = null, int Capacity = 2);

    internal static ulong? LastGuestWithRoute()
    {
        try
        {
            return M0LiveCoordinator.LastRelayCandidate() is { } id &&
                Read<GuestRoute>(GuestPath(id)) is { } route && LobbyInvitation.TryParseKey(route.Recovery, out _)
                ? id : null;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException) { return null; }
    }

    public static Guid? PreviousRoom(LobbyEndpoint endpoint)
    {
        try
        {
            if (M0LiveCoordinator.LastRelayCandidate() is not { } id ||
                Read<GuestRoute>(GuestPath(id)) is not { } saved ||
                !LobbyInvitation.TryParseKey(saved.Recovery, out _) ||
                LobbyEndpoint.Restore(saved.Service, saved.Fingerprint) != endpoint) return null;
            return saved.Room;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException) { return null; }
    }

    public static bool IsCompatible(RoomListing room) => LobbyProtocol.IsCompatible(room.Game, room.Protocol);

    public static async Task<bool> JoinListedRoomAsync(LobbyEndpoint endpoint, RoomListing room,
        Func<ushort, ulong, Action<NetClientGameService>, Task<bool>> join, CancellationToken token)
    {
        if (!IsCompatible(room)) return false;
        ulong guestId = LanLobbyConnection.CreateGuestId();
        JoinedRoom joined = await IssueGuestRoute(endpoint, room.Id, room.Protocol, null, guestId, token);
        BridgeLease bridge = await BridgeLease.StartAsync(joined.Route, 0, token);
        bool accepted = false;
        try
        {
            accepted = await join(bridge.Port, guestId, connection =>
            {
                Save(GuestPath(connection.NetId), new GuestRoute(endpoint.Address.AbsoluteUri, room.Id, joined.Recovery, endpoint.Fingerprint, room.Protocol));
                TrackGuestBridge(connection, bridge);
            });
            if (!accepted) return false;
            var previous = _guestBridge;
            _guestBridge = bridge;
            previous?.Dispose();
            M0LiveDiagnostics.WriteLine("M5.ListJoinAccepted");
            M0LiveDiagnostics.WriteLine($"M5.GuestRouteBound route={joined.Route.Room:N} port={bridge.Port}");
            return true;
        }
        finally
        {
            if (!accepted) bridge.Dispose();
        }
    }

    public static void TrackRefreshedGuest(NetClientGameService service)
    {
        if (_guestBridge is { } bridge) TrackGuestBridge(service, bridge);
    }

    private static void TrackGuestBridge(NetClientGameService service, BridgeLease bridge)
    {
        _guestService = service;
        service.Disconnected += info =>
        {
            if (ReferenceEquals(_guestBridge, bridge) && ReferenceEquals(_guestService, service))
            {
                _guestBridge = null;
                _guestService = null;
            }
            _ = DisposeAfterDisconnectAsync(bridge);
        };
    }

    private static async Task DisposeAfterDisconnectAsync(BridgeLease bridge)
    {
        // Let native ENet send its close before removing the local UDP listener.
        await Task.Delay(500);
        bridge.Dispose();
    }

    public static async Task<ENetClientConnectionInitializer> RefreshGuestAsync(ENetClientConnectionInitializer initializer, Func<bool> isCurrent)
    {
        if (AccessTools.Field(typeof(ENetClientConnectionInitializer), "_netId")?.GetValue(initializer)
            is not ulong netId) return initializer;
        string path = GuestPath(netId);
        if (!File.Exists(path) && !File.Exists(path + ".bak")) return initializer;
        var stored = Read<GuestRoute>(path) ?? throw new IOException("Lobby recovery token unavailable.");
        var service = LobbyEndpoint.Restore(stored.Service, stored.Fingerprint);
        if (!isCurrent()) return initializer;
        JoinedRoom joined = await IssueGuestRoute(service, stored.Room, stored.Protocol, stored.Recovery, netId, CancellationToken.None);
        BridgeLease bridge = await BridgeLease.StartAsync(joined.Route, 0, CancellationToken.None);
        if (!isCurrent())
        {
            bridge.Dispose();
            return initializer;
        }
        var previous = _guestBridge;
        _guestService = null;
        _guestBridge = bridge;
        previous?.Dispose();
        M0LiveDiagnostics.WriteLine($"M5.GuestRouteRefreshed port={bridge.Port} route={joined.Route.Room:N}");
        return new ENetClientConnectionInitializer(netId, "127.0.0.1", bridge.Port);
    }

    private static async Task<JoinedRoom> IssueGuestRoute(LobbyEndpoint endpoint, Guid room, string protocol, string? recovery, ulong peerId, CancellationToken token)
    {
        using var directory = new M5LobbyDirectory(endpoint);
        return await directory.PostAsync<JoinedRoom>($"routes/{room:D}/join",
            new JoinRoom(LobbyProtocol.GameBuild, protocol, recovery, peerId), token);
    }

    public static void BeginHost(NetHostGameService service, LobbyEndpoint directory, string name, string publishKey,
        int capacity, Button? withdraw, Label? status, Func<ulong[]> roster, Func<int?> ascension)
    {
        BeginHost(service, new HostRoute(directory.Address.AbsoluteUri, publishKey,
            Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)), name, "", directory.Fingerprint, capacity),
            listed: true, withdraw, status, roster, ascension: ascension);
    }

    public static void RestoreHost(NetHostGameService service, SerializableRun run)
    {
        if (!Enabled || Read<HostRoute>(HostPath) is not { } saved || saved.Run != RunStamp(run)) return;
        BeginHost(service, saved, listed: false, null, null,
            () => run.Players.Where(player => player.NetId != service.NetId).Select(player => player.NetId).ToArray(),
            fromCheckpoint: true);
        M0LiveDiagnostics.WriteLine("M5.HostCheckpointRouteRestored");
    }

    public static void SaveHostRouteForCheckpoint(NetHostGameService service, SerializableRun run) =>
        _host?.SaveForCheckpoint(service, run);

    internal static void StopHostBridgeForTest()
    {
        if (M0LiveDiagnostics.TestControlsEnabled) _host?.StopBridge();
    }

    private static void BeginHost(NetHostGameService service, HostRoute route, bool listed, Button? withdraw,
        Label? status, Func<ulong[]>? roster, bool fromCheckpoint = false, Func<int?>? ascension = null)
    {
        _host?.Cancel();
        _host = new HostPublication(service, route, listed, status, roster, fromCheckpoint, ascension);
        HostPublication owner = _host;
        if (withdraw != null) withdraw.Pressed += () => withdraw.Text = owner.ToggleListed()
            ? LanLobbyMenu.Text("从列表撤下", "Unlist room") : LanLobbyMenu.Text("重新发布", "Relist room");
        service.Disconnected += _ => owner.Cancel();
        _ = owner.RunAsync();
    }

    private sealed class HostPublication(NetHostGameService service, HostRoute route, bool listed, Label? status,
        Func<ulong[]>? roster, bool fromCheckpoint, Func<int?>? ascension)
    {
        private readonly CancellationTokenSource _stop = new();
        private readonly Guid _instance = Guid.NewGuid();
        private readonly Dictionary<Guid, HostBridge> _bridges = new();
        private readonly HashSet<Guid> _repairs = [];
        private bool IsMulti => route.Capacity > 2;
        private bool _listed = listed;
        private int _authorizationFailures;
        public bool RetryingAuthorization => _authorizationFailures >= 3 && !_stop.IsCancellationRequested && service.IsConnected;
        private string _savedRun = route.Run;
        public bool ToggleListed() => _listed = !_listed;
        public void StopBridge() => _bridges.Values.FirstOrDefault(bridge => bridge.Lease != null)?.Lease?.Dispose();
        public void Cancel()
        {
            if (!_stop.IsCancellationRequested) _stop.Cancel();
        }

        public void SaveForCheckpoint(NetHostGameService checkpointHost, SerializableRun run)
        {
            if (!ReferenceEquals(checkpointHost, service)) return;
            string stamp = RunStamp(run);
            if (stamp == _savedRun) return;
            try
            {
                Save(HostPath, route with { Run = stamp });
                _savedRun = stamp;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { M0LiveDiagnostics.WriteLine("M5.HostRouteSaveFailed"); }
        }

        public async Task RunAsync()
        {
            Guid id = Guid.Empty;
            bool previouslyListed = false;
            M5LobbyDirectory? directory = null;
            try
            {
                var endpoint = LobbyEndpoint.Restore(route.Service, route.Fingerprint);
                directory = new M5LobbyDirectory(endpoint);
                // A checkpoint predates any later policy change or ticket rotation.
                // Keep manual authorization for hosts without a matching ticket file.
                var publishKey = fromCheckpoint ? M5LobbyInvitations.ReadPublishKey(endpoint) ?? route.PublishKey : route.PublishKey;
                while (!_stop.IsCancellationRequested && service.IsConnected)
                {
                    bool inRun = ReferenceEquals(RunManager.Instance?.NetService, service);
                    if (inRun) _listed = false;
                    foreach (var (key, bridge) in _bridges.Where(entry => entry.Value.HasStopped).ToArray())
                    {
                        _bridges.Remove(key);
                        if (bridge.Lease != null)
                        {
                            _repairs.Add(key);
                            previouslyListed = false;
                            M0LiveDiagnostics.WriteLine("M5.HostBridgeStopped");
                        }
                        bridge.Dispose();
                    }
                    bool publish = _listed && _bridges.Values.Count(bridge => bridge.Lease?.IsRunning == true) == route.Capacity - 1;
                    ulong[]? inRunRoster = inRun
                        ? RunManager.Instance?.DebugOnlyGetState()?.Players.Where(p => p.NetId != service.NetId).Select(p => p.NetId).ToArray()
                        : null;
                    ulong[] guests = inRunRoster ?? roster?.Invoke() ?? [];
                    int players = IsMulti ? guests.Length + 1 : inRun || guests.Length > 0 ? 2 : 1;
                    try
                    {
                        // Let an in-flight publish settle before withdrawing its room on shutdown.
                        string protocol = IsMulti ? LobbyProtocol.CheckpointVersion : LobbyProtocol.Version;
                        Guid? repair = !IsMulti && _repairs.Count > 0 ? _repairs.First() : null;
                        HostedRoom room = await directory.PostAsync<HostedRoom>("rooms/publish",
                            new PublishRoom(publishKey, route.Key, _instance, route.Name, LobbyProtocol.GameBuild,
                                protocol, publish, players, id == Guid.Empty, repair, route.Capacity, IsMulti ? guests : null,
                                inRun || fromCheckpoint, IsMulti ? _repairs.ToArray() : null,
                                IsMulti && fromCheckpoint, inRun ? null : ascension?.Invoke()), CancellationToken.None);
                        id = room.Id;
                        if (_authorizationFailures != 0)
                        {
                            M0LiveDiagnostics.WriteLine("M5.HostAuthorizationRestored");
                            _authorizationFailures = 0;
                        }
                        if (_stop.IsCancellationRequested) break;
                        _repairs.Clear();
                        var routes = room.Routes ?? [room.Route];
                        foreach (Guid stale in _bridges.Keys.Except(routes.Select(ticket => ticket.Room)).ToArray())
                        {
                            _bridges.Remove(stale, out var bridge);
                            bridge?.Dispose();
                        }
                        ushort port = LanLobbyConnection.GetHostEndpoint(service).Port;
                        foreach (var ticket in routes)
                            if (!_bridges.ContainsKey(ticket.Room))
                                _bridges.Add(ticket.Room, new HostBridge(ticket, port));
                        if (room.Listed != previouslyListed)
                        {
                            M0LiveDiagnostics.WriteLine(room.Listed ? "M5.RoomPublished" : "M5.RoomWithdrawn");
                            previouslyListed = room.Listed;
                        }
                        if (status != null && GodotObject.IsInstanceValid(status))
                            status.Text = room.Listed ? LanLobbyMenu.Text("已发布到房间列表", "Listed in the room directory") :
                                _listed ? LanLobbyMenu.Text("正在等待中继连接…", "Waiting for the relay…") :
                                    LanLobbyMenu.Text("已从列表撤下", "Unlisted");
                    }
                    catch (HttpRequestException ex) when (fromCheckpoint &&
                        ex.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden)
                    {
                        if (_stop.IsCancellationRequested) break;
                        if (id == Guid.Empty)
                        {
                            // A valid manual override can coexist with a stale ticket file.
                            if (!string.IsNullOrEmpty(route.PublishKey) &&
                                !string.Equals(publishKey, route.PublishKey, StringComparison.OrdinalIgnoreCase))
                            {
                                publishKey = route.PublishKey;
                                continue;
                            }
                            RecoveryBanner.ShowHostAuthorizationRequired();
                            break;
                        }
                        // Established bridges must survive invitation rotation. SendAsync
                        // reloads the invitation on each heartbeat.
                        if (++_authorizationFailures == 1)
                            M0LiveDiagnostics.WriteLine("M5.HostAuthorizationPending");
                        else if (_authorizationFailures == 3)
                            M0LiveDiagnostics.WriteLine("M5.HostAuthorizationRetryWarning");
                        var current = M5LobbyInvitations.ReadPublishKey(endpoint);
                        if (current != null && !string.Equals(current, publishKey, StringComparison.OrdinalIgnoreCase))
                            publishKey = current;
                        else if (!string.IsNullOrEmpty(route.PublishKey))
                            publishKey = route.PublishKey;
                    }
                    catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.PreconditionFailed)
                    {
                        if (!_stop.IsCancellationRequested && status != null && GodotObject.IsInstanceValid(status))
                            status.Text = LanLobbyMenu.Text("房间已由另一房主接管。", "Another host has taken ownership of the room.");
                        break;
                    }
                    catch (HttpRequestException ex) when (IsMulti && ex.StatusCode == System.Net.HttpStatusCode.Gone)
                    {
                        M0LiveDiagnostics.WriteLine("M5.HostCheckpointRelayExpired");
                        if (!_stop.IsCancellationRequested) RecoveryBanner.ShowRelayExpired(host: true);
                        break;
                    }
                    catch (HttpRequestException ex) when (IsMulti && ex.StatusCode == System.Net.HttpStatusCode.Conflict)
                    {
                        M0LiveDiagnostics.WriteLine("M5.HostProtocolUnsupported");
                        if (!_stop.IsCancellationRequested && status != null && GodotObject.IsInstanceValid(status))
                            status.Text = LanLobbyMenu.Text("服务器不支持当前多人协议。请使用两人房或更新服务端。",
                                "This server does not support the multiplayer protocol. Choose two seats or update the server.");
                        break;
                    }
                    catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or TimeoutException or IOException or
                                               UnauthorizedAccessException or System.Net.Sockets.SocketException)
                    {
                        if (!_stop.IsCancellationRequested && status != null && GodotObject.IsInstanceValid(status))
                            status.Text = LanLobbyMenu.Text("目录或中继暂不可用，正在重试", "Directory or relay unavailable. Retrying.");
                    }
                    await Task.Delay(TimeSpan.FromSeconds(2), _stop.Token);
                }
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
            catch (Exception ex) { M0LiveDiagnostics.WriteLine($"M5.HostPublicationFailed error={ex.GetType().Name}"); }
            finally
            {
                _authorizationFailures = 0;
                foreach (var bridge in _bridges.Values) bridge.Dispose();
                _bridges.Clear();
                using (directory)
                {
                    if (directory != null && id != Guid.Empty)
                    {
                        try { await directory.WithdrawAsync($"rooms/{id:D}/withdraw", new RoomOwner(route.Key, _instance)); }
                        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException or UnauthorizedAccessException) { }
                    }
                }
            }
        }
    }

    private sealed class HostBridge : IDisposable
    {
        private readonly CancellationTokenSource _stop = new();
        private readonly Task<BridgeLease?> _startup;

        public HostBridge(RelayTicket ticket, ushort port) => _startup = StartAsync(ticket, port);

        public BridgeLease? Lease => _startup.IsCompletedSuccessfully ? _startup.Result : null;
        public bool HasStopped => _startup.IsCompleted && Lease?.IsRunning != true;

        private async Task<BridgeLease?> StartAsync(RelayTicket ticket, ushort port)
        {
            try
            {
                BridgeLease lease = await BridgeLease.StartAsync(ticket, port, _stop.Token);
                if (!_stop.IsCancellationRequested)
                    M0LiveDiagnostics.WriteLine($"M5.HostRouteReady route={ticket.Room:N}");
                return lease;
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { return null; }
            catch (Exception ex)
            {
                M0LiveDiagnostics.WriteLine($"M5.HostRouteStartupFailed error={ex.GetType().Name}");
                return null;
            }
        }

        public void Dispose()
        {
            _stop.Cancel();
            _ = DisposeWhenReadyAsync();
        }

        private async Task DisposeWhenReadyAsync()
        {
            using (_stop)
                (await _startup)?.Dispose();
        }
    }

    private static string RunStamp(SerializableRun run) => $"{run.StartTime}:{run.SerializableRng.Seed}";
    private static string GuestPath(ulong netId) => Path.Combine(M0LiveDiagnostics.DataDirectory, "runtime", $"m5-guest-{netId}.json");
    private static string HostPath => Path.Combine(M0LiveDiagnostics.DataDirectory, "runtime", "m5-host.json");
    private static T? Read<T>(string path) => AtomicJsonStore.Load<T>(path, 1).Value;
    private static void Save<T>(string path, T data) => AtomicJsonStore.Save(path, 1, data);

    private sealed class BridgeLease(CancellationTokenSource stop, ushort port, Task activity, RelayBridge bridge) : IDisposable
    {
        private int _disposed;
        public bool IsRunning => Volatile.Read(ref _disposed) == 0 && !activity.IsCompleted;
        public int? RoundTripMilliseconds => IsRunning ? bridge.RoundTripMilliseconds : null;
        public ushort Port { get; } = port;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            stop.Cancel();
            stop.Dispose();
        }

        public static async Task<BridgeLease> StartAsync(RelayTicket route, int gamePort, CancellationToken token)
        {
            var stop = new CancellationTokenSource();
            var bridge = new RelayBridge(route, gamePort);
            Task activity = bridge.RunAsync(stop.Token);
            try
            {
                await Task.WhenAny(activity, bridge.Ready).WaitAsync(TimeSpan.FromSeconds(4), token);
                if (activity.IsCompleted)
                {
                    await activity;
                    throw new IOException("Relay did not confirm the route.");
                }
                _ = activity.ContinueWith(task => M0LiveDiagnostics.WriteLine(
                    $"M5.BridgeFailed error={task.Exception?.GetBaseException().GetType().Name}"),
                    CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
                return new BridgeLease(stop, checked((ushort)await bridge.Ready), activity, bridge);
            }
            catch
            {
                stop.Cancel();
                stop.Dispose();
                throw;
            }
        }
    }
}
#endif
