using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace BetterConnection.M5Relay;

internal sealed class RelayServer(IPEndPoint bind, IPAddress advertised, string ticketRoot, TimeSpan lifetime,
    int advertisedPort = 0) : IDisposable
{
    private readonly long _started = Environment.TickCount64;
    private long _received, _sent;

    public string TrafficSummary()
    {
        int online = _rooms.Values.Count(room => room.BothOnline());
        return $"onlineRoutes={online} udpRxBytes={Interlocked.Read(ref _received)} udpTxBytes={Interlocked.Read(ref _sent)} uptimeSeconds={(Environment.TickCount64 - _started) / 1000}";
    }

    private const int RoomLimit = 32;
    private readonly UdpClient _socket = new(bind);
    private readonly ConcurrentDictionary<Guid, Room> _rooms = new();
    private readonly byte[] _cookieKey = RandomNumberGenerator.GetBytes(RelayWire.KeySize);
    public IPEndPoint Endpoint => (IPEndPoint)_socket.Client.LocalEndPoint!;

    public (RelayTicket Host, RelayTicket Guest) OpenManagedRoom()
    {
        var tickets = MakeRoom(renewable: true);
        Register(tickets.Host, tickets.Guest);
        return tickets;
    }

    public RelayTicket ReplaceGuest(Guid route)
    {
        if (!_rooms.TryGetValue(route, out var room) || !room.IsActive())
            throw new InvalidOperationException("Relay route expired.");
        return room.ReplaceGuest();
    }

    public string? CloseRoute(Guid route, string reason) =>
        _rooms.TryRemove(route, out var room) ? room.Close(reason) : null;

    public (bool Active, bool HostOnline, bool Closed) RouteStatus(Guid route) =>
        _rooms.TryGetValue(route, out var room) ? room.Status() : (false, false, true);

    public bool HasLivePeer(Guid route, Role role) => _rooms.TryGetValue(route, out var room) && room.HasLivePeer(role);

    public bool IsRouteActive(Guid route) => _rooms.TryGetValue(route, out var room) && room.IsActive();

    public string CreateRoom()
    {
        var (host, guest) = MakeRoom();
        string dir = Path.GetFullPath(Path.Combine(ticketRoot, host.Room.ToString("N")));
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(dir);
        else Directory.CreateDirectory(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        host.Write(Path.Combine(dir, "host.ticket"));
        guest.Write(Path.Combine(dir, "guest.ticket"));
        Register(host, guest);
        return dir;
    }

    private (RelayTicket Host, RelayTicket Guest) MakeRoom(bool renewable = false)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        ObserveRooms();
        if (_rooms.Count >= RoomLimit) throw new InvalidOperationException("The relay room limit was reached.");
        var host = new RelayTicket(Guid.NewGuid(), Role.Host, advertised.ToString(), advertisedPort == 0 ? Endpoint.Port : advertisedPort,
            now + lifetime, RandomNumberGenerator.GetBytes(RelayWire.KeySize), renewable);
        return (host, host with { Role = Role.Guest, Key = RandomNumberGenerator.GetBytes(RelayWire.KeySize) });
    }

    private void Register(RelayTicket host, RelayTicket guest)
    {
        if (!_rooms.TryAdd(host.Room, new Room(host, guest, _cookieKey, lifetime)))
            throw new InvalidOperationException("Duplicate room identifier.");
        ServerLog.Info($"Relay room created route={host.Room:N} mode={(host.Renewable ? "managed" : "standalone")}");
    }

    public async Task RunAsync(CancellationToken cancellation, Action? observeDirectory = null)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        Task supervisor = MonitorRoomsAsync(observeDirectory, stop.Token);
        try { await ReceiveAsync(stop.Token); }
        finally
        {
            await stop.CancelAsync();
            await supervisor;
        }
    }

    private async Task MonitorRoomsAsync(Action? observeDirectory, CancellationToken cancellation)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        try
        {
            while (await timer.WaitForNextTickAsync(cancellation))
            {
                ObserveRooms();
                observeDirectory?.Invoke();
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
    }

    private void ObserveRooms()
    {
        foreach (var (id, room) in _rooms)
        {
            if (room.ObserveAndExpire()) _rooms.TryRemove(id, out _);
        }
    }

    private async Task ReceiveAsync(CancellationToken cancellation)
    {
        while (!cancellation.IsCancellationRequested)
        {
            try
            {
                var packet = await _socket.ReceiveAsync(cancellation);
                Interlocked.Add(ref _received, packet.Buffer.Length);
                if (!RelayWire.TryReadHeader(packet.Buffer, out var header) ||
                    header.Kind is not (FrameKind.Hello or FrameKind.Confirm or FrameKind.Uplink or FrameKind.Probe) ||
                    !_rooms.TryGetValue(header.Room, out var room) || !room.IsActive()) continue;

                var route = room.Route(header, packet);
                if (route is { } outgoing)
                {
                    int sent = await _socket.SendAsync(outgoing.Bytes, outgoing.Endpoint, cancellation);
                    Interlocked.Add(ref _sent, sent);
                    if (outgoing.DataSize != 0) room.CountForwarded(header.Role, outgoing.DataSize);
                }
            }
            catch (SocketException ex) when (UdpErrors.IsTransient(ex))
            {
                // An ICMP rejection from one peer must not stop the relay for other rooms.
            }
        }
    }

    public void LogStats()
    {
        foreach (var pair in _rooms) Console.WriteLine($"room={pair.Key:N} {pair.Value.Stats()}");
    }

    public void Dispose()
    {
        foreach (Guid id in _rooms.Keys) CloseRoute(id, "shutdown");
        _socket.Dispose();
    }

    private sealed class Peer(RelayTicket ticket)
    {
        public RelayTicket Ticket { get; } = ticket;
        public IPEndPoint? Endpoint { get; set; }
        public SequenceWindow Incoming { get; } = new();
        public ulong Outgoing { get; set; }
        public long LastSeen { get; set; }
        public long WindowStart { get; set; }
        public int WindowPackets { get; set; }
        public int WindowBytes { get; set; }
        public long ForwardedPackets { get; set; }
        public long ForwardedBytes { get; set; }

        public bool SpendBudget(long now, int bytes)
        {
            if (now - WindowStart >= 1000)
            {
                WindowStart = now;
                WindowPackets = 0;
                WindowBytes = 0;
            }
            if (WindowPackets >= 1000 || WindowBytes + bytes > 1_048_576) return false;
            WindowPackets++;
            WindowBytes += bytes;
            return true;
        }
    }

    private sealed class Room(RelayTicket host, RelayTicket guest, byte[] cookieKey, TimeSpan lifetime)
    {
        private const int PeerIdleMilliseconds = 8000;
        private readonly Peer _host = new(host);
        private Peer _guest = new(guest);
        private readonly object _state = new();
        private long _lastVerified = Environment.TickCount64;
        private string? _closureReason;
        private bool _hostOnline;
        private bool _guestOnline;

        public bool ObserveAndExpire()
        {
            lock (_state)
            {
                if (IsClosed) return true;
                if (!IsActive())
                {
                    Close("expired");
                    return true;
                }
                ObservePeers(Environment.TickCount64);
                return false;
            }
        }

        private static bool Online(Peer peer, long now) =>
            peer.Endpoint != null && now - peer.LastSeen < PeerIdleMilliseconds;

        private void ObservePeers(long now)
        {
            if (IsClosed) return;
            LogPeerChange(Online(_host, now), Online(_guest, now));
        }

        private void LogPeerChange(bool hostOnline, bool guestOnline)
        {
            if (hostOnline == _hostOnline && guestOnline == _guestOnline) return;
            _hostOnline = hostOnline;
            _guestOnline = guestOnline;
            int online = (hostOnline ? 1 : 0) + (guestOnline ? 1 : 0);
            ServerLog.Info($"Relay peers changed route={host.Room:N} online={online}/2 host={hostOnline} guest={guestOnline}");
        }

        public string Close(string reason)
        {
            lock (_state)
            {
                if (_closureReason is { } previous) return previous;
                string actualReason = IsActive() ? reason : "expired";
                Volatile.Write(ref _closureReason, actualReason);
                LogPeerChange(hostOnline: false, guestOnline: false);
                ServerLog.Info($"Relay room ended route={host.Room:N} reason={actualReason}");
                return actualReason;
            }
        }

        public bool IsClosed => Volatile.Read(ref _closureReason) != null;

        public bool IsActive() => !IsClosed && (host.Renewable
            ? Environment.TickCount64 - Interlocked.Read(ref _lastVerified) < lifetime.TotalMilliseconds
            : DateTimeOffset.UtcNow < host.Expires);

        public RelayTicket ReplaceGuest()
        {
            lock (_state)
            {
                if (IsClosed) throw new InvalidOperationException("Relay route expired.");
                var ticket = _guest.Ticket with { Key = RandomNumberGenerator.GetBytes(RelayWire.KeySize) };
                _guest = new Peer(ticket);
                ObservePeers(Environment.TickCount64);
                return ticket;
            }
        }

        public bool BothOnline()
        {
            lock (_state)
            {
                long now = Environment.TickCount64;
                return IsActive() && Online(_host, now) && Online(_guest, now);
            }
        }

        public (bool Active, bool HostOnline, bool Closed) Status()
        {
            lock (_state) return (IsActive(), Online(_host, Environment.TickCount64), IsClosed);
        }

        public bool HasLivePeer(Role role)
        {
            lock (_state)
            {
                Peer peer = role == Role.Host ? _host : _guest;
                return !IsClosed && Online(peer, Environment.TickCount64);
            }
        }

        public (IPEndPoint Endpoint, byte[] Bytes, int DataSize)? Route(Header header, UdpReceiveResult packet)
        {
            lock (_state)
            {
                if (!IsActive()) return null;
                Peer source = header.Role == Role.Host ? _host : _guest;
                Peer target = header.Role == Role.Host ? _guest : _host;
                long now = Environment.TickCount64;
                bool needsProof = !packet.RemoteEndPoint.Equals(source.Endpoint);
                if (needsProof && (header.Kind is FrameKind.Uplink or FrameKind.Probe ||
                    source.Endpoint != null && (!host.Renewable || now - source.LastSeen < 3000))) return null;
                if (!RelayWire.Verify(packet.Buffer, source.Ticket.Key) || !source.SpendBudget(now, packet.Buffer.Length)) return null;

                if (needsProof)
                {
                    long slot = now / 5000;
                    Span<byte> cookie = stackalloc byte[32];
                    WriteCookie(header, packet.RemoteEndPoint, slot, cookie);
                    if (header.Kind == FrameKind.Hello)
                    {
                        var challenge = header with { Kind = FrameKind.Challenge, Sequence = ++source.Outgoing };
                        return (packet.RemoteEndPoint, RelayWire.Encode(challenge, source.Ticket.Key, cookie[..RelayWire.CookieSize]), 0);
                    }
                    if (!MatchesCookie(packet.Buffer, cookie))
                    {
                        WriteCookie(header, packet.RemoteEndPoint, slot - 1, cookie);
                        if (!MatchesCookie(packet.Buffer, cookie)) return null;
                    }
                }

                if (!source.Incoming.Accept(header.Sequence)) return null;

                if (header.Kind == FrameKind.Probe)
                {
                    if (now - source.LastSeen >= PeerIdleMilliseconds) return null;
                    Span<byte> echoed = stackalloc byte[RelayWire.ProbeSize];
                    BinaryPrimitives.WriteUInt64BigEndian(echoed, header.Sequence);
                    var pong = header with { Kind = FrameKind.Pong, Sequence = ++source.Outgoing };
                    return (packet.RemoteEndPoint, RelayWire.Encode(pong, source.Ticket.Key, echoed), 0);
                }

                source.Endpoint = packet.RemoteEndPoint;
                source.LastSeen = now;
                Interlocked.Exchange(ref _lastVerified, now);
                ObservePeers(now);
                if (header.Kind is FrameKind.Hello or FrameKind.Confirm)
                {
                    var ready = header with { Kind = FrameKind.Ready, Sequence = ++source.Outgoing };
                    return (source.Endpoint, RelayWire.Encode(ready, source.Ticket.Key), 0);
                }

                if (target.Endpoint == null || now - target.LastSeen >= PeerIdleMilliseconds) return null;
                ReadOnlySpan<byte> payload = RelayWire.Payload(packet.Buffer);
                var forwarded = new Header(FrameKind.Downlink, target.Ticket.Role, header.Room, ++target.Outgoing);
                return (target.Endpoint, RelayWire.Encode(forwarded, target.Ticket.Key, payload), payload.Length);
            }
        }

        private static bool MatchesCookie(byte[] packet, ReadOnlySpan<byte> cookie) =>
            CryptographicOperations.FixedTimeEquals(RelayWire.Payload(packet), cookie[..RelayWire.CookieSize]);

        private void WriteCookie(Header header, IPEndPoint endpoint, long slot, Span<byte> cookie)
        {
            Span<byte> input = stackalloc byte[31];
            header.Room.TryWriteBytes(input[..16], bigEndian: true, out _);
            input[16] = (byte)header.Role;
            endpoint.Address.TryWriteBytes(input.Slice(17, 4), out _);
            BinaryPrimitives.WriteUInt16BigEndian(input.Slice(21, 2), (ushort)endpoint.Port);
            BinaryPrimitives.WriteInt64BigEndian(input[23..], slot);
            HMACSHA256.HashData(cookieKey, input, cookie);
        }

        public void CountForwarded(Role role, int bytes)
        {
            lock (_state)
            {
                Peer source = role == Role.Host ? _host : _guest;
                source.ForwardedPackets++;
                source.ForwardedBytes += bytes;
            }
        }

        public string Stats()
        {
            lock (_state)
            {
                return $"hostBound={_host.Endpoint != null} guestBound={_guest.Endpoint != null} " +
                    $"h2gPackets={_host.ForwardedPackets} h2gBytes={_host.ForwardedBytes} " +
                    $"g2hPackets={_guest.ForwardedPackets} g2hBytes={_guest.ForwardedBytes}";
            }
        }
    }
}
