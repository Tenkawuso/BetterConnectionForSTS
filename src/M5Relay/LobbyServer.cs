using System.Net;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace BetterConnection.M5Relay;

internal sealed class LobbyCatalog(RelayServer relay, string state, byte[] publishKey)
{
    private readonly object _gate = new();
    private readonly Dictionary<Guid, Room> _rooms = new();
    private readonly Dictionary<Guid, Owner> _owners = new();
    private DateTimeOffset _nextPrune;
    private sealed class Owner(Guid instance, DateTimeOffset lastSeen)
    {
        public Guid Instance = instance;
        public DateTimeOffset LastSeen = lastSeen;
        public readonly HashSet<Guid> Retired = [];
    }

    private sealed class Room(RelayTicket route)
    {
        public readonly RelayTicket Route = route;
        public DateTimeOffset ListedUntil;
        public string Name = "";
        public int Players;
        public bool Listed;
    }

    public RoomListing[] Listings()
    {
        lock (_gate)
        {
            var now = DateTimeOffset.UtcNow;
            return _rooms.Where(x => x.Value.Listed && x.Value.ListedUntil > now && relay.IsRouteActive(x.Value.Route.Room) &&
                    relay.HasLivePeer(x.Value.Route.Room, Role.Host))
                .Select(x => new RoomListing(x.Key, x.Value.Name, LobbyProtocol.GameBuild, LobbyProtocol.Version,
                    Math.Max(x.Value.Players, HasReservation(x.Key, x.Value, now) ? 2 : 1), 2)).ToArray();
        }
    }

    public IResult Publish(PublishRoom request)
    {
        if (!TryKey(request.PublishKey, out var publisher) || !CryptographicOperations.FixedTimeEquals(publishKey, publisher))
            return Results.Unauthorized();
        if (!Compatible(request.Game, request.Protocol)) return Results.StatusCode(409);
        if (!TryKey(request.HostKey, out var key) || request.Instance == Guid.Empty || request.Name is not { Length: >= 1 and <= 48 } ||
            request.Name.Any(char.IsControl) || request.Players is < 1 or > 2) return Results.BadRequest();
        Guid id = new(SHA256.HashData(key).AsSpan(0, 16));
        lock (_gate)
        {
            var now = DateTimeOffset.UtcNow;
            foreach (var expired in _rooms.Where(x => x.Key != id && (!relay.IsRouteActive(x.Value.Route.Room) ||
                (x.Value.ListedUntil < now.AddSeconds(-45) && !relay.HasLivePeer(x.Value.Route.Room, Role.Host)))).ToArray())
            {
                relay.CloseRoute(expired.Value.Route.Room);
                _rooms.Remove(expired.Key);
            }
            PruneInactiveRecords(now);
            _owners.TryGetValue(id, out var owner);
            bool takeover = owner != null && owner.Instance != request.Instance;
            if (owner != null && (owner.Retired.Contains(request.Instance) || takeover && !request.Open))
                return Results.StatusCode((int)HttpStatusCode.PreconditionFailed);
            _rooms.TryGetValue(id, out var room);
            if (room == null || takeover || room.Route.Room == request.RepairRoute || !relay.IsRouteActive(room.Route.Room))
            {
                if (room != null) relay.CloseRoute(room.Route.Room);
                try { _rooms[id] = room = new Room(relay.OpenManagedRoom().Host); }
                catch (InvalidOperationException) { return Results.StatusCode(503); }
            }
            if (owner == null) _owners[id] = owner = new Owner(request.Instance, now);
            if (takeover) owner.Retired.Add(owner.Instance);
            owner.Instance = request.Instance;
            owner.LastSeen = now;
            room.Name = request.Name;
            room.Players = request.Players;
            room.Listed = request.Listed && relay.HasLivePeer(room.Route.Room, Role.Host);
            room.ListedUntil = now.AddSeconds(12);
            string guestPath = GuestPath(id);
            if (File.Exists(guestPath) && File.GetLastWriteTimeUtc(guestPath) < now.UtcDateTime.AddDays(-1))
                File.SetLastWriteTimeUtc(guestPath, now.UtcDateTime);
            return Results.Ok(new HostedRoom(id, room.Route, room.Listed));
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
                if (_rooms.Remove(id, out var room)) relay.CloseRoute(room.Route.Room);
            }
            return Results.NoContent();
        }
    }

    public IResult Join(Guid id, JoinRoom request)
    {
        if (!Compatible(request.Game, request.Protocol)) return Results.StatusCode(409);
        lock (_gate)
        {
            var now = DateTimeOffset.UtcNow;
            if (!_rooms.TryGetValue(id, out var room) || !relay.IsRouteActive(room.Route.Room) || room.ListedUntil <= now ||
                !relay.HasLivePeer(room.Route.Room, Role.Host))
                return Results.NotFound();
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
            else if (!TryKey(request.Recovery, out key) || !File.Exists(path) ||
                     !CryptographicOperations.FixedTimeEquals(key, File.ReadAllBytes(path)))
            {
                return Results.NotFound();
            }
            try { return Results.Ok(new JoinedRoom(relay.ReplaceGuest(room.Route.Room), Convert.ToHexString(key))); }
            catch (InvalidOperationException) { return Results.NotFound(); }
        }
    }

    private string GuestPath(Guid id) => Path.Combine(state, id.ToString("N") + ".guest");

    private void PruneInactiveRecords(DateTimeOffset now)
    {
        if (_nextPrune > now) return;
        _nextPrune = now.AddHours(1);
        var cutoff = now.AddDays(-7);
        foreach (var entry in _owners.Where(x => !_rooms.ContainsKey(x.Key) && x.Value.LastSeen < cutoff).ToArray())
            _owners.Remove(entry.Key);
        foreach (string path in Directory.EnumerateFiles(state, "*.guest"))
        {
            if (Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "N", out Guid id) && !_rooms.ContainsKey(id) &&
                File.GetLastWriteTimeUtc(path) < cutoff.UtcDateTime) File.Delete(path);
        }
    }

    private bool HasReservation(Guid id, Room room, DateTimeOffset now)
    {
        string path = GuestPath(id);
        return File.Exists(path) && (relay.HasLivePeer(room.Route.Room, Role.Guest) || File.GetLastWriteTimeUtc(path) > now.UtcDateTime.AddSeconds(-20));
    }

    private static bool Compatible(string game, string protocol) =>
        game == LobbyProtocol.GameBuild && protocol == LobbyProtocol.Version;

    private static bool TryKey(string? value, out byte[] key)
    {
        key = [];
        if (value is not { Length: 64 }) return false;
        try { key = Convert.FromHexString(value); return true; }
        catch (FormatException) { return false; }
    }
}

internal sealed class LobbyServer(RelayServer relay, string state, int port) : IAsyncDisposable
{
    private LobbyCatalog? _catalog;
    private WebApplication? _app;

    public async Task StartAsync(CancellationToken token)
    {
        if (_app != null) return;
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(state);
        else Directory.CreateDirectory(state, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var catalog = _catalog ??= new LobbyCatalog(relay, state, LoadPublishKey());
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel(options =>
        {
            options.Listen(IPAddress.Loopback, port);
            options.Limits.MaxRequestBodySize = 2048;
            options.Limits.MaxRequestHeadersTotalSize = 4096;
        });
        var app = builder.Build();
        app.MapGet("/rooms", catalog.Listings);
        app.MapPost("/rooms/publish", catalog.Publish);
        app.MapPost("/rooms/{id:guid}/withdraw", catalog.Withdraw);
        app.MapPost("/routes/{id:guid}/join", catalog.Join);
        try
        {
            await app.StartAsync(token);
            _app = app;
            Console.WriteLine($"lobbyReady={app.Urls.Single()}");
        }
        catch
        {
            await app.DisposeAsync();
            throw;
        }
    }

    private byte[] LoadPublishKey()
    {
        string path = Path.Combine(state, "publish.ticket");
        if (!File.Exists(path))
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using var writer = new StreamWriter(new FileStream(path, options));
            writer.WriteLine(Convert.ToHexString(RandomNumberGenerator.GetBytes(32)));
        }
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
    }

    public async ValueTask DisposeAsync() => await StopAsync();
}
