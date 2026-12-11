using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace BetterConnection.M5Relay;

internal sealed class RelayBridge(RelayTicket ticket, int gamePort)
{
    private readonly TaskCompletionSource<int> _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _localPort;
    public Task<int> Ready => _ready.Task;
    private long _sequence;
    private IPEndPoint? _guestGame;
    private long _sentPackets;
    private long _sentBytes;
    private long _deliveredPackets;
    private long _deliveredBytes;

    public async Task RunAsync(CancellationToken cancellation)
    {
        using var relay = new UdpClient(AddressFamily.InterNetwork);
        using var game = new UdpClient(new IPEndPoint(IPAddress.Loopback, ticket.Role == Role.Host ? 0 : gamePort));
        _localPort = ((IPEndPoint)game.Client.LocalEndPoint!).Port;
        if (ticket.Role == Role.Host) game.Connect(new IPEndPoint(IPAddress.Loopback, gamePort));
        relay.Connect(ticket.Endpoint);
        Console.WriteLine($"bridgeRole={ticket.Role} gamePort={gamePort}");

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        if (!ticket.Renewable)
        {
            var remaining = ticket.Expires - DateTimeOffset.UtcNow;
            stop.CancelAfter(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero);
        }
        Task[] activity = [HeartbeatAsync(relay, stop.Token), ReadGameAsync(game, relay, stop.Token), ReadRelayAsync(relay, game, stop.Token)];
        try
        {
            await Task.WhenAny(activity);
            await stop.CancelAsync();
            await Task.WhenAll(activity);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        finally
        {
            Console.WriteLine($"bridgeStats role={ticket.Role} sentPackets={_sentPackets} sentBytes={_sentBytes} " +
                $"deliveredPackets={_deliveredPackets} deliveredBytes={_deliveredBytes}");
        }
    }

    private async Task HeartbeatAsync(UdpClient relay, CancellationToken token)
    {
        using var heartbeat = new PeriodicTimer(TimeSpan.FromSeconds(1));
        var padding = new byte[RelayWire.CookieSize];
        do { await SendAsync(relay, FrameKind.Hello, padding, token); }
        while (await heartbeat.WaitForNextTickAsync(token));
    }

    private async Task ReadGameAsync(UdpClient game, UdpClient relay, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                var data = await game.ReceiveAsync(token);
                if (data.Buffer.Length is 0 or > RelayWire.PayloadLimit) continue;
                if (ticket.Role == Role.Guest)
                {
                    var known = Interlocked.CompareExchange(ref _guestGame, data.RemoteEndPoint, null);
                    if (known != null && !known.Equals(data.RemoteEndPoint)) continue;
                }
                if (await SendAsync(relay, FrameKind.Uplink, data.Buffer, token))
                {
                    _sentPackets++;
                    _sentBytes += data.Buffer.Length;
                }
            }
            catch (SocketException ex) when (UdpErrors.IsTransient(ex)) { }
        }
    }

    private async Task ReadRelayAsync(UdpClient relay, UdpClient game, CancellationToken token)
    {
        var seen = new SequenceWindow();
        bool ready = false;
        while (!token.IsCancellationRequested)
        {
            try
            {
                var data = await relay.ReceiveAsync(token);
                if (!RelayWire.TryReadHeader(data.Buffer, out var header) || header.Room != ticket.Room || header.Role != ticket.Role ||
                    header.Kind is not (FrameKind.Ready or FrameKind.Downlink or FrameKind.Challenge) || !RelayWire.Verify(data.Buffer, ticket.Key) ||
                    !seen.Accept(header.Sequence)) continue;

                if (header.Kind == FrameKind.Challenge)
                {
                    await SendAsync(relay, FrameKind.Confirm, RelayWire.Payload(data.Buffer).ToArray(), token);
                    continue;
                }

                if (header.Kind == FrameKind.Ready)
                {
                    if (!ready) Console.WriteLine($"relayReady role={ticket.Role}");
                    ready = true;
                    _ready.TrySetResult(_localPort);
                    continue;
                }

                var payload = RelayWire.Payload(data.Buffer).ToArray();
                if (ticket.Role == Role.Host) await game.SendAsync(payload, token);
                else if (Volatile.Read(ref _guestGame) is { } client) await game.SendAsync(payload, client, token);
                else continue;
                _deliveredPackets++;
                _deliveredBytes += payload.Length;
            }
            catch (SocketException ex) when (UdpErrors.IsTransient(ex)) { }
        }
    }

    private async ValueTask<bool> SendAsync(UdpClient relay, FrameKind kind, ReadOnlyMemory<byte> payload, CancellationToken token)
    {
        ulong seq = (ulong)Interlocked.Increment(ref _sequence);
        var header = new Header(kind, ticket.Role, ticket.Room, seq);
        var bytes = RelayWire.Encode(header, ticket.Key, payload.Span);
        try
        {
            await relay.SendAsync(bytes, token);
            return true;
        }
        catch (SocketException ex) when (UdpErrors.IsTransient(ex)) { return false; }
    }
}
