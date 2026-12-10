using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using BetterConnection.M5Relay;

using var shutdown = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; shutdown.Cancel(); };

try
{
    if (Console.IsOutputRedirected)
    {
        var output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
        Console.SetOut(output);
    }

    if (args is ["serve", var folder, ..] && args.Length <= 6)
    {
        IPAddress bind = args.Length > 2 ? ParseIpv4(args[2]) : IPAddress.Loopback;
        int port = args.Length > 3 ? ParseInt(args[3], 0, 65535) : 25566;
        IPAddress advertised = args.Length > 4 ? ParseIpv4(args[4]) : bind;
        if (bind.Equals(IPAddress.Any) || advertised.Equals(IPAddress.Any))
        {
            Console.Error.WriteLine("Use a specific IPv4 address for both listening and advertising.");
            return 2;
        }
        int seconds = args.Length > 5 ? ParseInt(args[5], 2, 7200) : 2700;
        using var relay = new RelayServer(new IPEndPoint(bind, port), advertised, folder, TimeSpan.FromSeconds(seconds));
        Console.WriteLine($"listening={relay.Endpoint} roomSeconds={seconds}");
        _ = Task.Run(() => ReadControlsAsync(relay, shutdown));
        await relay.RunAsync(shutdown.Token);
        return 0;
    }

    if (args is ["host" or "join", var file, var portText])
    {
        Role role = args[0] == "host" ? Role.Host : Role.Guest;
        int port = ParseInt(portText, 1, 65535);
        await new RelayBridge(RelayTicket.Load(file, role), port).RunAsync(shutdown.Token);
        return 0;
    }

    Console.Error.WriteLine("serve <ticket-directory> [listen-ip [udp-port [advertised-ip [room-seconds]]]]");
    Console.Error.WriteLine("host <host.ticket> <loopback-game-port>");
    Console.Error.WriteLine("join <guest.ticket> <loopback-listen-port>");
    return 2;
}
catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { return 0; }
catch (SocketException ex)
{
    Console.Error.WriteLine($"UDP setup or communication failed ({ex.SocketErrorCode}).");
    return 1;
}
catch (Exception ex) when (ex is ArgumentException or IOException or InvalidDataException or JsonException or UnauthorizedAccessException)
{
    Console.Error.WriteLine("Check arguments, ticket role and expiration, and access to the ticket directory.");
    return 1;
}

static IPAddress ParseIpv4(string text) => IPAddress.TryParse(text, out var address) &&
    address.AddressFamily == AddressFamily.InterNetwork ? address : throw new ArgumentException("Expected IPv4.");

static int ParseInt(string text, int min, int max) => int.TryParse(text, out int value) &&
    value >= min && value <= max ? value : throw new ArgumentException("Value out of range.");

static async Task ReadControlsAsync(RelayServer relay, CancellationTokenSource shutdown)
{
    while (await Console.In.ReadLineAsync(shutdown.Token) is { } line)
    {
        switch (line.Trim())
        {
            case "create":
                try { Console.WriteLine($"roomCreated={relay.CreateRoom()}"); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
                { Console.Error.WriteLine("Room could not be created. Check directory access and room capacity."); }
                break;
            case "stats":
                relay.LogStats();
                break;
            case "quit":
                await shutdown.CancelAsync();
                return;
            default:
                Console.WriteLine("Commands: create, stats, quit");
                break;
        }
    }
}
