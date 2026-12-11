#if BC_M5
using System;
using System.IO;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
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
    private static readonly System.Net.Http.HttpClient Http = new(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false })
        { Timeout = TimeSpan.FromSeconds(4) };
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static BridgeLease? _guestBridge;
    private static HostPublication? _host;
    private sealed record GuestRoute(string Service, Guid Room, string Recovery);
    private sealed record HostRoute(string Service, string PublishKey, string Key, string Name, string Run);

    public static Uri ParseService(string address)
    {
        if (!Uri.TryCreate(address.Trim(), UriKind.Absolute, out var uri) ||
            (uri.Scheme != "https" && (uri.Scheme != "http" || !uri.IsLoopback)) ||
            uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            throw new ArgumentException("Use HTTPS or a loopback HTTP service address.");
        return new Uri(uri.GetLeftPart(UriPartial.Path).TrimEnd('/') + "/");
    }

    public static async Task<RoomListing[]> ListAsync(Uri service, CancellationToken token) =>
        await Http.GetFromJsonAsync<RoomListing[]>(new Uri(service, "rooms"), Json, token) ?? [];

    public static bool IsCompatible(RoomListing room) => room.Game == LobbyProtocol.GameBuild && room.Protocol == LobbyProtocol.Version;

    public static async Task<bool> JoinListedRoomAsync(Uri service, RoomListing room,
        Func<ushort, Action<NetClientGameService>, Task<bool>> join, CancellationToken token)
    {
        if (!IsCompatible(room)) return false;
        JoinedRoom joined = await IssueGuestRoute(service, room.Id, null, token);
        BridgeLease bridge = await BridgeLease.StartAsync(joined.Route, 0, token);
        bool accepted = false;
        try
        {
            accepted = await join(bridge.Port, connection =>
            {
                Save(GuestPath(connection.NetId), new GuestRoute(service.AbsoluteUri, room.Id, joined.Recovery));
                TrackGuestBridge(connection, bridge);
            });
            if (!accepted) return false;
            var previous = _guestBridge;
            _guestBridge = bridge;
            previous?.Dispose();
            M0LiveDiagnostics.WriteLine("M5.ListJoinAccepted");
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

    private static void TrackGuestBridge(NetClientGameService service, BridgeLease bridge) => service.Disconnected += info =>
    {
        if (ReferenceEquals(_guestBridge, bridge)) _guestBridge = null;
        _ = DisposeAfterDisconnectAsync(bridge);
    };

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
        var service = ParseService(stored.Service);
        JoinedRoom joined = await IssueGuestRoute(service, stored.Room, stored.Recovery, CancellationToken.None);
        BridgeLease bridge = await BridgeLease.StartAsync(joined.Route, 0, CancellationToken.None);
        if (!isCurrent())
        {
            bridge.Dispose();
            return initializer;
        }
        var previous = _guestBridge;
        _guestBridge = bridge;
        previous?.Dispose();
        M0LiveDiagnostics.WriteLine($"M5.GuestRouteRefreshed port={bridge.Port}");
        return new ENetClientConnectionInitializer(netId, "127.0.0.1", bridge.Port);
    }

    private static Task<JoinedRoom> IssueGuestRoute(Uri service, Guid room, string? recovery, CancellationToken token) =>
        PostAsync<JoinedRoom>(service, $"routes/{room:D}/join",
            new JoinRoom(LobbyProtocol.GameBuild, LobbyProtocol.Version, recovery), token);

    public static void BeginHost(NetHostGameService service, Uri directory, string name, string publishKey,
        Button? withdraw, Label? status, Func<int> rosterCount)
    {
        BeginHost(service, new HostRoute(directory.AbsoluteUri, publishKey,
            Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)), name, ""),
            listed: true, withdraw, status, rosterCount);
    }

    public static void RestoreHost(NetHostGameService service, SerializableRun run)
    {
        if (!Enabled || Read<HostRoute>(HostPath) is not { } saved || saved.Run != RunStamp(run)) return;
        BeginHost(service, saved, listed: false, null, null, null);
        M0LiveDiagnostics.WriteLine("M5.HostCheckpointRouteRestored");
    }

    public static void SaveHostRouteForCheckpoint(NetHostGameService service, SerializableRun run) =>
        _host?.SaveForCheckpoint(service, run);

    internal static void StopHostBridgeForTest()
    {
        if (M0LiveDiagnostics.TestControlsEnabled) _host?.StopBridge();
    }

    private static void BeginHost(NetHostGameService service, HostRoute route, bool listed, Button? withdraw,
        Label? status, Func<int>? rosterCount)
    {
        _host?.Cancel();
        _host = new HostPublication(service, route, listed, status, rosterCount);
        HostPublication owner = _host;
        if (withdraw != null) withdraw.Pressed += () => withdraw.Text = owner.ToggleListed()
            ? LanLobbyMenu.Text("从列表撤下", "Unlist room") : LanLobbyMenu.Text("重新发布", "Relist room");
        service.Disconnected += _ => owner.Cancel();
        _ = owner.RunAsync();
    }

    private sealed class HostPublication(NetHostGameService service, HostRoute route, bool listed, Label? status,
        Func<int>? rosterCount)
    {
        private readonly CancellationTokenSource _stop = new();
        private readonly Guid _instance = Guid.NewGuid();
        private BridgeLease? _bridge;
        private bool _listed = listed;
        private string _savedRun = route.Run;
        public bool ToggleListed() => _listed = !_listed;
        public void StopBridge() => _bridge?.Dispose();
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
            Guid transport = Guid.Empty;
            bool previouslyListed = false;
            try
            {
                Uri uri = ParseService(route.Service);
                while (!_stop.IsCancellationRequested && service.IsConnected)
                {
                    bool inRun = ReferenceEquals(RunManager.Instance?.NetService, service);
                    if (inRun) _listed = false;
                    if (_bridge is { IsRunning: false })
                    {
                        _bridge.Dispose();
                        _bridge = null;
                        previouslyListed = false;
                        M0LiveDiagnostics.WriteLine("M5.HostBridgeStopped");
                    }
                    bool publish = _listed && _bridge != null;
                    int players = inRun || (rosterCount?.Invoke() ?? 1) > 1 ? 2 : 1;
                    try
                    {
                        // Let an in-flight publish settle before withdrawing its room on shutdown.
                        Guid? repairRoute = _bridge == null && transport != Guid.Empty ? transport : null;
                        HostedRoom room = await PublishAsync(uri, route, _instance, publish, players, open: id == Guid.Empty, repairRoute);
                        id = room.Id;
                        if (_stop.IsCancellationRequested) break;
                        if (_bridge == null || transport != room.Route.Room)
                        {
                            _bridge?.Dispose();
                            _bridge = null;
                            _bridge = await BridgeLease.StartAsync(room.Route, LanLobbyConnection.GetHostEndpoint(service).Port, _stop.Token);
                            transport = room.Route.Room;
                            M0LiveDiagnostics.WriteLine("M5.HostRouteReady");
                            if (_listed) continue;
                        }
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
                    catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.PreconditionFailed)
                    {
                        if (!_stop.IsCancellationRequested && status != null && GodotObject.IsInstanceValid(status))
                            status.Text = LanLobbyMenu.Text("房间已由另一房主接管。", "Another host has taken ownership of the room.");
                        break;
                    }
                    catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or TimeoutException or IOException or
                                               System.Net.Sockets.SocketException)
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
                _bridge?.Dispose();
                if (id != Guid.Empty)
                {
                    var endpoint = new Uri(ParseService(route.Service), $"rooms/{id:D}/withdraw");
                    await WithdrawAsync(endpoint, _instance);
                }
            }
        }

        private async Task WithdrawAsync(Uri endpoint, Guid instance)
        {
            try
            {
                using var response = await Http.PostAsJsonAsync(endpoint, new RoomOwner(route.Key, instance), Json);
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException) { }
        }
    }

    private static Task<HostedRoom> PublishAsync(Uri service, HostRoute route, Guid instance, bool listed, int players, bool open, Guid? repairRoute) =>
        PostAsync<HostedRoom>(service, "rooms/publish",
            new PublishRoom(route.PublishKey, route.Key, instance, route.Name, LobbyProtocol.GameBuild, LobbyProtocol.Version, listed, players, open, repairRoute),
            CancellationToken.None);

    private static async Task<T> PostAsync<T>(Uri service, string endpoint, object data, CancellationToken token) where T : class
    {
        using var response = await Http.PostAsJsonAsync(new Uri(service, endpoint), data, Json, token);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<T>(Json, token) ?? throw new IOException("Invalid lobby response.");
    }

    private static string RunStamp(SerializableRun run) => $"{run.StartTime}:{run.SerializableRng.Seed}";
    private static string GuestPath(ulong netId) => Path.Combine(M0LiveDiagnostics.DataDirectory, "runtime", $"m5-guest-{netId}.json");
    private static string HostPath => Path.Combine(M0LiveDiagnostics.DataDirectory, "runtime", "m5-host.json");
    private static T? Read<T>(string path) => AtomicJsonStore.Load<T>(path, 1).Value;
    private static void Save<T>(string path, T data) => AtomicJsonStore.Save(path, 1, data);

    private sealed class BridgeLease(CancellationTokenSource stop, ushort port, Task activity) : IDisposable
    {
        private int _disposed;
        public bool IsRunning => !activity.IsCompleted;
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
                return new BridgeLease(stop, checked((ushort)await bridge.Ready), activity);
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
