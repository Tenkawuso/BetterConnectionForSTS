using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace BetterConnection.M5Relay;

internal sealed class RelayServer(IPEndPoint bind, IPAddress advertised, string ticketRoot, TimeSpan lifetime) : IDisposable
{
    private const int RoomLimit = 32;
    private readonly UdpClient _socket = new(bind);
    private readonly ConcurrentDictionary<Guid, Room> _rooms = new();
    private readonly byte[] _cookieKey = RandomNumberGenerator.GetBytes(RelayWire.KeySize);
    public IPEndPoint Endpoint => (IPEndPoint)_socket.Client.LocalEndPoint!;

    public string CreateRoom()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        foreach (var item in _rooms)
        {
            if (item.Value.Expires <= now) _rooms.TryRemove(item.Key, out _);
        }
        if (_rooms.Count >= RoomLimit) throw new InvalidOperationException("The relay room limit was reached.");

        Guid id = Guid.NewGuid();
        var host = new RelayTicket(id, Role.Host, advertised.ToString(), Endpoint.Port,
            now + lifetime, RandomNumberGenerator.GetBytes(RelayWire.KeySize));
        var guest = host with { Role = Role.Guest, Key = RandomNumberGenerator.GetBytes(RelayWire.KeySize) };
        string dir = Path.GetFullPath(Path.Combine(ticketRoot, id.ToString("N")));
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(dir);
        else Directory.CreateDirectory(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        host.Write(Path.Combine(dir, "host.ticket"));
        guest.Write(Path.Combine(dir, "guest.ticket"));
        if (!_rooms.TryAdd(id, new Room(host, guest, _cookieKey))) throw new InvalidOperationException("Duplicate room identifier.");
        return dir;
    }

    public async Task RunAsync(CancellationToken cancellation)
    {
        while (!cancellation.IsCancellationRequested)
        {
            try
            {
                var packet = await _socket.ReceiveAsync(cancellation);
                if (!RelayWire.TryReadHeader(packet.Buffer, out var header) ||
                    header.Kind is not (FrameKind.Hello or FrameKind.Confirm or FrameKind.Uplink) ||
                    !_rooms.TryGetValue(header.Room, out var room) || room.Expires <= DateTimeOffset.UtcNow) continue;

                var route = room.Route(header, packet);
                if (route is { } outgoing)
                {
                    await _socket.SendAsync(outgoing.Bytes, outgoing.Endpoint, cancellation);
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

    public void Dispose() => _socket.Dispose();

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

    private sealed class Room(RelayTicket host, RelayTicket guest, byte[] cookieKey)
    {
        private const int PeerIdleMilliseconds = 8000;
        private readonly Peer _host = new(host);
        private readonly Peer _guest = new(guest);
        private readonly object _state = new();
        public DateTimeOffset Expires { get; } = host.Expires;

        public (IPEndPoint Endpoint, byte[] Bytes, int DataSize)? Route(Header header, UdpReceiveResult packet)
        {
            lock (_state)
            {
                Peer source = header.Role == Role.Host ? _host : _guest;
                Peer target = header.Role == Role.Host ? _guest : _host;
                if (source.Endpoint == null ? header.Kind == FrameKind.Uplink : !source.Endpoint.Equals(packet.RemoteEndPoint)) return null;
                long now = Environment.TickCount64;
                if (!RelayWire.Verify(packet.Buffer, source.Ticket.Key) || !source.SpendBudget(now, packet.Buffer.Length)) return null;

                if (source.Endpoint == null)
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

                source.Endpoint ??= packet.RemoteEndPoint;
                source.LastSeen = now;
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

internal static class UdpErrors
{
    public static bool IsTransient(SocketException ex) => ex.SocketErrorCode is
        SocketError.ConnectionReset or SocketError.ConnectionRefused or SocketError.NetworkReset or SocketError.HostUnreachable or
        SocketError.NetworkUnreachable or SocketError.MessageSize or SocketError.NoBufferSpaceAvailable;
}
