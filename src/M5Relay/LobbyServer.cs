using System.Net;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace BetterConnection.M5Relay;

internal sealed class LobbyCatalog(RelayServer relay, string state, byte[] publishKey, ServerOptions? options)
{
    private readonly object _gate = new();
    private readonly Dictionary<Guid, Room> _rooms = new();
    private readonly Dictionary<Guid, Owner> _owners = new();
    private DateTimeOffset _nextPrune;
    private DateTimeOffset _nextRelaySeatPrune;
    private sealed class Owner(Guid instance, DateTimeOffset lastSeen)
    {
        public Guid Instance = instance;
        public DateTimeOffset LastSeen = lastSeen;
        public readonly HashSet<Guid> Retired = [];
    }

    private sealed class Room(RelayTicket route, string protocol, MultiLobbyRoom? multi = null)
    {
        public RelayTicket Route => Multi?.FirstRoute ?? route;
        public MultiLobbyRoom? Multi { get; } = multi;
        public int Capacity => Multi?.Capacity ?? 2;
        public string Protocol { get; } = protocol;
        public DateTimeOffset ListedUntil;
        public DateTimeOffset GuestRefreshUntil;
        public string Name = "";
        public int Players;
        public int? Ascension;
        public bool Listed;
        public bool LoggedVisible;
        public bool LoggedExpired;
    }

    public (int Rooms, int Players) Occupancy()
    {
        lock (_gate)
        {
            var now = DateTimeOffset.UtcNow;
            var live = _rooms.Values.Where(room => room.ListedUntil > now && HasAnyHost(room)).ToArray();
            return (live.Length, live.Sum(room => room.Players));
        }
    }

    public RoomListing[] Listings()
    {
        lock (_gate)
        {
            var now = DateTimeOffset.UtcNow;
            return _rooms.Where(x => x.Value.Listed && x.Value.ListedUntil > now && HasHost(x.Value))
                .Select(x => new RoomListing(x.Key, x.Value.Name, LobbyProtocol.GameBuild, x.Value.Protocol,
                    x.Value.Multi == null ? Math.Max(x.Value.Players, HasReservation(x.Key, x.Value, now) ? 2 : 1) : x.Value.Players,
                    x.Value.Capacity, x.Value.Multi?.Available(now), x.Value.Ascension)).ToArray();
        }
    }

    public void ObserveListings()
    {
        lock (_gate)
        {
            var now = DateTimeOffset.UtcNow;
            foreach (var (id, room) in _rooms) ObserveListing(id, room, now);
            PruneRelaySeatProofs(now);
        }
    }

    private void ObserveListing(Guid id, Room room, DateTimeOffset now)
    {
        var route = relay.RouteStatus(room.Route.Room);
        bool closed = room.Multi?.AllClosed ?? route.Closed;
        bool expired = room.ListedUntil <= now || (room.Multi == null ? !route.Active : closed);
        bool visible = room.Listed && !expired && HasHost(room);
        if (visible != room.LoggedVisible)
        {
            room.LoggedVisible = visible;
            string state = visible ? "listed" : expired ? "expired" : "unlisted";
            ServerLog.Info($"Directory visibility changed room={id:N} state={state}");
        }
        if (!room.LoggedExpired && closed && (room.Multi == null || room.ListedUntil < now.AddSeconds(-45)))
        {
            room.LoggedExpired = true;
            ServerLog.Info($"Directory room ended room={id:N} reason=expired");
        }
    }

    public IResult Publish(PublishRoom request)
    {
        // Options are supplied only to the private, invitation-authenticated listener.
        if (options?.RoomCreationPolicy != "InvitedUsers" &&
            (!TryKey(request.PublishKey, out var publisher) || !CryptographicOperations.FixedTimeEquals(publishKey, publisher)))
            return Results.Unauthorized();
        if (!LobbyProtocol.IsCompatible(request.Game, request.Protocol)) return Results.StatusCode(409);
        bool multi = LobbyProtocol.IsMulti(request.Protocol);
        bool durable = request.Protocol == LobbyProtocol.CheckpointVersion;
        if (request.Ascension is < 0 or > 255) return Results.BadRequest();
        if (request.Resume && (!durable || !request.InRun || request.Listed)) return Results.BadRequest();
        if (!TryKey(request.HostKey, out var key) || request.Instance == Guid.Empty || request.Name is not { Length: >= 1 and <= 48 } ||
            request.Name.Any(char.IsControl) || request.Players < 1 || request.Players > request.Capacity ||
            (multi ? request.Capacity is < 3 or > LobbyProtocol.MaxCapacity ||
                     request.Roster == null || request.Roster.Length != request.Players - 1 ||
                     request.Roster.Any(peer => peer < 2) || request.Roster.Distinct().Count() != request.Roster.Length ||
                     request.RepairRoutes?.Length > request.Capacity - 1 : request.Capacity != 2))
            return Results.BadRequest();
        Guid id = new(SHA256.HashData(key).AsSpan(0, 16));
        lock (_gate)
        {
            var now = DateTimeOffset.UtcNow;
            foreach (var expired in _rooms.Where(x => x.Key != id &&
                ((x.Value.Multi == null && !relay.IsRouteActive(x.Value.Route.Room)) ||
                 (x.Value.ListedUntil < now.AddSeconds(-45) && !HasAnyHost(x.Value)))).ToArray())
            {
                CloseRoom(expired.Value, "directory-expired");
                ObserveListing(expired.Key, expired.Value, now);
                _rooms.Remove(expired.Key);
            }
            PruneInactiveRecords(now);
            _owners.TryGetValue(id, out var owner);
            bool takeover = owner != null && owner.Instance != request.Instance;
            if (owner != null && (owner.Retired.Contains(request.Instance) || takeover && !request.Open))
                return Results.StatusCode((int)HttpStatusCode.PreconditionFailed);
            _rooms.TryGetValue(id, out var room);
            if (options != null && (request.Capacity > options.MaxPlayersPerRoom ||
                (room == null && _rooms.Count >= options.MaxRooms))) return Results.StatusCode(503);
            if (room != null && (room.Protocol != request.Protocol || room.Capacity != request.Capacity))
                return Results.StatusCode(409);
            if (room == null || takeover || !multi &&
                (room.Route.Room == request.RepairRoute || !relay.IsRouteActive(room.Route.Room)))
            {
                var previous = room;
                var store = durable ? new RelaySeatStore(state, id) : null;
                SavedRelaySeat[]? restored = null;
                bool updateStore = false;
                if (store != null && (request.InRun || request.Roster!.Length > 0))
                {
                    var saved = store.Read(now);
                    restored = saved.Where(seat => request.Roster!.Contains(seat.Peer)).ToArray();
                    if (request.InRun)
                    {
                        if (restored.Length == 0 || restored.Length != request.Roster!.Length)
                            return Results.StatusCode(410);
                        // The checkpoint roster decides which original proofs remain valid.
                        updateStore = restored.Length != saved.Length;
                    }
                }
                if (previous != null)
                {
                    ObserveListing(id, previous, now);
                    if (CloseRoom(previous, "replaced") is null or "expired")
                        ObserveListing(id, previous, now);
                }
                MultiLobbyRoom? group = null;
                try
                {
                    if (multi) group = new MultiLobbyRoom(relay, request.Capacity, store, restored, request.InRun);
                    var replacement = new Room(group?.FirstRoute ?? relay.OpenManagedRoom().Host, request.Protocol, group);
                    if (updateStore) store!.Save(restored!);
                    _rooms[id] = room = replacement;
                }
                catch (InvalidOperationException) { return Results.StatusCode(503); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    group?.Close("directory-save-failed");
                    return Results.StatusCode(503);
                }
                ServerLog.Info($"Directory room {(previous == null ? "created" : "route-replaced")} room={id:N} capacity={room.Capacity}");
                room.LoggedVisible = previous?.LoggedVisible ?? false;
                room.Players = previous?.Players ?? 0;
            }
            if (owner == null) _owners[id] = owner = new Owner(request.Instance, now);
            if (takeover) owner.Retired.Add(owner.Instance);
            owner.Instance = request.Instance;
            owner.LastSeen = now;
            if (room.Multi is { } groupRoom)
            {
                groupRoom.Observe(request.Roster!, request.InRun, now);
                groupRoom.Repair(request.RepairRoutes ?? []);
            }
            room.Name = request.Name;
            room.Ascension = request.Ascension;
            if (room.Players != request.Players)
                ServerLog.Info($"Directory occupancy changed room={id:N} hostReported={request.Players}/{room.Capacity}");
            room.Players = request.Players;
            room.Listed = request.Listed && room.Multi?.CanList != false && HasHost(room);
            room.ListedUntil = now.AddSeconds(12);
            ObserveListing(id, room, now);
            if (!multi)
            {
                string guestPath = GuestPath(id);
                if (GuestValid(guestPath, now) && File.GetLastWriteTimeUtc(guestPath) < now.UtcDateTime.AddDays(-1))
                    File.SetLastWriteTimeUtc(guestPath, now.UtcDateTime);
            }
            return Results.Ok(new HostedRoom(id, room.Route, room.Listed, room.Multi?.Routes));
        }
    }

    public IResult Withdraw(Guid id, RoomOwner owner)
    {
        if (!TryKey(owner.HostKey, out var key) || new Guid(SHA256.HashData(key).AsSpan(0, 16)) != id)
            return Results.NotFound();
        lock (_gate)
        {
            if (_owners.TryGetValue(id, out var known) && known.Instance == owner.Instance)
            {
                known.Retired.Add(owner.Instance);
                known.LastSeen = DateTimeOffset.UtcNow;
                if (_rooms.Remove(id, out var room))
                {
                    string? closed = CloseRoom(room, "host-ended");
                    if (room.Multi != null || closed == "host-ended")
                        ServerLog.Info($"Directory room ended room={id:N} reason=host-ended");
                    else
                        ObserveListing(id, room, DateTimeOffset.UtcNow);
                }
            }
            return Results.NoContent();
        }
    }

    public IResult Join(Guid id, JoinRoom request)
    {
        if (!LobbyProtocol.IsCompatible(request.Game, request.Protocol)) return Results.StatusCode(409);
        lock (_gate)
        {
            var now = DateTimeOffset.UtcNow;
            if (!_rooms.TryGetValue(id, out var room) || room.ListedUntil <= now)
            {
                if (request.Protocol != LobbyProtocol.CheckpointVersion || !TryKey(request.Recovery, out var proof))
                    return Results.NotFound();
                var hash = SHA256.HashData(proof);
                bool known = new RelaySeatStore(state, id).Read(now).Any(seat =>
                    seat.Peer == request.PeerId && RelaySeatStore.Matches(seat, hash));
                if (!known) return Results.StatusCode(410);
                return Results.StatusCode(room != null && HasAnyHost(room) ? 503 : (int)HttpStatusCode.Locked);
            }
            if (room.Protocol != request.Protocol) return Results.StatusCode(409);
            if (room.Multi is { } group) return group.Join(request, room.Listed, now);
            if (!HasHost(room)) return Results.NotFound();
            var path = GuestPath(id);
            byte[] key;
            if (request.Recovery == null)
            {
                if (!room.Listed || room.Players >= 2 || HasReservation(id, room, now)) return Results.StatusCode(409);
                key = RandomNumberGenerator.GetBytes(32);
                var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
                if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                using var file = new FileStream(path, options);
                file.Write(key);
            }
            else if (!TryKey(request.Recovery, out key) || !GuestValid(path, now) ||
                     !CryptographicOperations.FixedTimeEquals(key, File.ReadAllBytes(path)))
            {
                return Results.NotFound();
            }
            try
            {
                var ticket = relay.ReplaceGuest(room.Route.Room);
                // Rotation clears the old UDP peer. Protect the replacement while
                // it authenticates, independently of the durable proof lifetime.
                if (request.Recovery != null) room.GuestRefreshUntil = now.AddSeconds(20);
                return Results.Ok(new JoinedRoom(ticket, Convert.ToHexString(key)));
            }
            catch (InvalidOperationException) { return Results.NotFound(); }
        }
    }

    private string GuestPath(Guid id) => Path.Combine(state, id.ToString("N") + ".guest");

    private static bool GuestValid(string path, DateTimeOffset now) =>
        File.Exists(path) && File.GetLastWriteTimeUtc(path) > now.UtcDateTime - RelaySeatStore.Lifetime;

    private void PruneInactiveRecords(DateTimeOffset now)
    {
        if (_nextPrune > now) return;
        _nextPrune = now.AddHours(1);
        var cutoff = now - RelaySeatStore.Lifetime;
        foreach (var entry in _owners.Where(x => !_rooms.ContainsKey(x.Key) && x.Value.LastSeen < cutoff).ToArray())
            _owners.Remove(entry.Key);
        foreach (string path in Directory.EnumerateFiles(state, "*.guest"))
        {
            if (Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "N", out Guid id) && !_rooms.ContainsKey(id) &&
                File.GetLastWriteTimeUtc(path) <= cutoff.UtcDateTime) File.Delete(path);
        }
    }

    private void PruneRelaySeatProofs(DateTimeOffset now)
    {
        if (_nextRelaySeatPrune > now) return;
        _nextRelaySeatPrune = now.AddHours(1);
        try
        {
            RelaySeatStore.Prune(state, now, id => _rooms.TryGetValue(id, out var room) &&
                (room.ListedUntil > now || HasAnyHost(room)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ServerLog.Info("Directory recovery record cleanup unavailable");
        }
    }

    private bool HasReservation(Guid id, Room room, DateTimeOffset now)
    {
        string path = GuestPath(id);
        return GuestValid(path, now) && (room.GuestRefreshUntil > now ||
            relay.HasLivePeer(room.Route.Room, Role.Guest) || File.GetLastWriteTimeUtc(path) > now.UtcDateTime.AddSeconds(-20));
    }

    private bool HasHost(Room room) => room.Multi?.HostsOnline ??
        (relay.IsRouteActive(room.Route.Room) && relay.HasLivePeer(room.Route.Room, Role.Host));

    private bool HasAnyHost(Room room) => room.Multi?.AnyHostOnline ?? HasHost(room);

    private string? CloseRoom(Room room, string reason) => room.Multi is { } group
        ? group.Close(reason) : relay.CloseRoute(room.Route.Room, reason);

    internal static bool TryKey(string? value, out byte[] key)
    {
        key = [];
        if (value is not { Length: 64 }) return false;
        try { key = Convert.FromHexString(value); return true; }
        catch (FormatException) { return false; }
    }
}

internal sealed class LobbyServer(RelayServer relay, string state, int port, IPAddress address,
    PrivateLobbyIdentity? identity, ServerOptions? options) : IAsyncDisposable
{
    private LobbyCatalog? _catalog;
    private WebApplication? _app;

    public void LogSummary()
    {
        var (rooms, players) = Volatile.Read(ref _catalog)?.Occupancy() ?? (0, 0);
        ServerLog.Info($"rooms={rooms} hostReportedPlayers={players} {relay.TrafficSummary()}");
    }

    public void ObserveRooms() => Volatile.Read(ref _catalog)?.ObserveListings();

    public async Task StartAsync(CancellationToken token)
    {
        if (_app != null) return;
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(state);
        else Directory.CreateDirectory(state, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var catalog = _catalog ??= new LobbyCatalog(relay, state, LoadPublishKey(), identity == null ? null : options);
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel(options =>
        {
            options.Listen(address, port, listener =>
            {
                if (identity != null) listener.UseHttps(identity.Certificate);
            });
            options.Limits.MaxRequestBodySize = 2048;
            options.Limits.MaxRequestHeadersTotalSize = 4096;
        });
        var app = builder.Build();
        if (identity != null)
        {
            app.Use(next => context =>
            {
                var key = context.Request.Headers[LobbyInvitation.Header];
                if (context.Request.IsHttps && key.Count == 1 && identity.Authorize(key[0])) return next(context);
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return Task.CompletedTask;
            });
        }
        app.MapGet("/rooms", (HttpContext context) =>
        {
            if (identity != null)
            {
                context.Response.Headers.CacheControl = "no-store";
                context.Response.Headers[LobbyProtocol.PolicyHeader] = options?.RoomCreationPolicy ?? "AuthorizedHosts";
                context.Response.Headers[LobbyProtocol.CapacityHeader] = (options?.MaxPlayersPerRoom ?? LobbyProtocol.MaxCapacity).ToString();
            }
            return catalog.Listings();
        });
        app.MapPost("/rooms/publish", catalog.Publish);
        app.MapPost("/rooms/{id:guid}/withdraw", catalog.Withdraw);
        app.MapPost("/routes/{id:guid}/join", catalog.Join);
        try
        {
            await app.StartAsync(token);
            _app = app;
            Console.WriteLine($"lobbyReady={app.Urls.Single()}");
            ServerLog.Info($"Room directory started mode={(identity == null ? "loopback" : "private")}");
        }
        catch
        {
            await app.DisposeAsync();
            throw;
        }
    }

    private byte[] LoadPublishKey()
    {
        string path = Path.Combine(state, LobbyInvitation.PublishTicketName);
        if (!File.Exists(path))
        {
            var ticket = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)) + "\n";
            PrivateLobbyIdentity.WritePrivate(path, System.Text.Encoding.ASCII.GetBytes(ticket), overwrite: false);
        }
        else if (OperatingSystem.IsWindows())
            PrivateLobbyIdentity.ProtectLegacyTicket(path);
        byte[] key;
        try { key = Convert.FromHexString(File.ReadAllText(path).Trim()); }
        catch (FormatException) { throw new InvalidDataException("Invalid publish ticket."); }
        return key.Length == 32 ? key : throw new InvalidDataException("Invalid publish ticket.");
    }

    public async Task StopAsync()
    {
        if (_app == null) return;
        var app = _app;
        _app = null;
        await app.StopAsync();
        await app.DisposeAsync();
        Console.WriteLine("lobbyStopped");
        ServerLog.Info("Room directory stopped");
    }

    public void RotateInvites()
    {
        if (identity == null)
        {
            Console.WriteLine("Invitation rotation requires serve-private-lobby.");
            return;
        }
        try
        {
            identity.Rotate();
            Console.WriteLine("lobbyAccessRotated");
        }
        catch (PrivateLobbyIdentity.UnsupportedStorageException ex)
        {
            Console.Error.WriteLine(ex.Message);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine("Could not save a new lobby access key.");
            ServerLog.Warn("Invitation rotation failed");
        }
    }

    public async ValueTask DisposeAsync() => await StopAsync();
}
