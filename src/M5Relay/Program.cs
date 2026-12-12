using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BetterConnection.M5Relay;

using var shutdown = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; shutdown.Cancel(); };
using var terminate = OperatingSystem.IsWindows() ? null : PosixSignalRegistration.Create(PosixSignal.SIGTERM, signal =>
{
    signal.Cancel = true;
    shutdown.Cancel();
});

try
{
    if (Console.IsOutputRedirected)
    {
        var output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
        Console.SetOut(output);
    }

#if BC_M5_LOBBY
    if (args is ["export-invite", var invitationState, var outputPath, var name, var endpoint])
    {
        PrivateLobbyIdentity.Export(invitationState, outputPath, name, endpoint);
        Console.WriteLine("Private invitation saved.");
        return 0;
    }

    if (args is ["export-host", var hostState, var hostOutput, var hostName, var hostEndpoint])
    {
        PrivateLobbyIdentity.ExportHost(hostState, hostOutput, hostName, hostEndpoint);
        Console.WriteLine("Host invitation and publish ticket saved.");
        return 0;
    }

    ServerOptions? config = null;
    if (args.Length == 0 || args[0].StartsWith("--"))
    {
        try
        {
            config = ServerOptions.Load(args);
            var bindAddress = ServerOptions.Address(config.ListenAddress);
            var external = ServerOptions.Address(config.AdvertisedAddress ?? config.ListenAddress);
            args = ["serve-private-lobby", config.StateDirectory, config.HttpsPort.ToString(),
                config.RelayPort.ToString(), bindAddress.ToString(), external.ToString(),
                (config.AdvertisedRelayPort ?? config.RelayPort).ToString(), config.IdleSeconds.ToString()];
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or ArgumentException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine("Invalid server configuration. Check server.json, --config and --Field value pairs.");
            return 2;
        }
    }

    if (args is ["serve-lobby" or "serve-private-lobby", var state, ..] && args.Length <= 8)
    {
        int http = args.Length > 2 ? ParseInt(args[2], 0, 65535) : 25568;
        int udp = args.Length > 3 ? ParseInt(args[3], 0, 65535) : 25566;
        var address = args.Length > 4 ? ParseIpv4(args[4]) : IPAddress.Loopback;
        var advertised = args.Length > 5 ? ParseIpv4(args[5]) : address;
        if (address.Equals(IPAddress.Any) || advertised.Equals(IPAddress.Any)) return 2;
        int advertisedPort = args.Length > 6 ? ParseInt(args[6], 0, 65535) : 0;
        int idleSeconds = args.Length > 7 ? ParseInt(args[7], 5, 86400) : 21600;
        bool privateMode = args[0] == "serve-private-lobby";
        if (privateMode) state = Path.GetFullPath(state);
        if (config != null)
        {
            // Reject an occupied TCP port before creating or updating private state.
            using var probe = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            try { probe.Bind(new IPEndPoint(address, http)); }
            catch (SocketException)
            {
                Console.Error.WriteLine($"Directory TCP listener failed. Check bind address and port {http}.");
                return 1;
            }
        }
        using var server = new RelayServer(new IPEndPoint(address, udp), advertised, state, TimeSpan.FromSeconds(idleSeconds), advertisedPort);
        using var stateLock = PrivateLobbyIdentity.LockState(state, privateMode);
        if (!privateMode && PrivateLobbyIdentity.IsPrivate(state))
        {
            Console.Error.WriteLine("This state directory requires serve-private-lobby.");
            return 2;
        }
        if (config != null) ServerLog.EnableFiles(state, config.LogMaxBytes, config.LogBackups);
        using var identity = privateMode ? new PrivateLobbyIdentity(state, address, advertised) : null;
        await using var directory = new LobbyServer(server, state, http, identity == null ? IPAddress.Loopback : address, identity, config);
        try { await directory.StartAsync(shutdown.Token); }
        catch (IOException)
        {
            Console.Error.WriteLine($"Directory TCP listener failed. Check bind address and port {http}.");
            return 1;
        }
        Console.WriteLine($"listening={server.Endpoint}");
        _ = Task.Run(() => LobbyControlsAsync(directory, server, shutdown));
        if (config != null) ServerLog.Info("Private lobby started. Commands: stats, rotate-invites, quit");
        long nextStats = 0;
        void Observe()
        {
            directory.ObserveRooms();
            if (config is { StatsIntervalSeconds: > 0 } && Environment.TickCount64 >= nextStats)
            {
                directory.LogSummary();
                nextStats = Environment.TickCount64 + config.StatsIntervalSeconds * 1000L;
            }
        }
        try { await server.RunAsync(shutdown.Token, Observe); }
        catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { }
        if (config != null) ServerLog.Info("Private lobby stopped");
        return 0;
    }

    Console.Error.WriteLine("[--config server.json] [--HttpsPort 25568] [--RelayPort 25566] [--StateDirectory private]");
    Console.Error.WriteLine("serve-lobby <private-state-directory> [http-port [udp-port [bind-ipv4 [advertised-ipv4 [advertised-udp-port [idle-seconds]]]]]]");
    Console.Error.WriteLine("serve-private-lobby <private-state-directory> [https-port [udp-port [bind-ipv4 [advertised-ipv4 [advertised-udp-port [idle-seconds]]]]]]");
    Console.Error.WriteLine("export-invite <private-state-directory> <output.m5invite> <server-name> <public-ipv4:tcp-port>");
    Console.Error.WriteLine("export-host <private-state-directory> <new-output-directory> <server-name> <public-ipv4:tcp-port>");
#else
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
#endif
    return 2;
}
catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { return 0; }
catch (SocketException ex)
{
    Console.Error.WriteLine($"UDP setup or communication failed ({ex.SocketErrorCode}).");
    return 1;
}
#if BC_M5_LOBBY
catch (PrivateLobbyIdentity.UnsupportedStorageException ex)
{
    Console.Error.WriteLine(ex.Message);
    return 1;
}
#endif
catch (Exception ex) when (ex is ArgumentException or IOException or InvalidDataException or JsonException or UnauthorizedAccessException or CryptographicException)
{
    Console.Error.WriteLine("Check arguments, ticket role and expiration, and access to the ticket directory.");
    return 1;
}
finally { await ServerLog.FinishAsync(); }

static IPAddress ParseIpv4(string text) => IPAddress.TryParse(text, out var address) &&
    address.AddressFamily == AddressFamily.InterNetwork ? address : throw new ArgumentException("Expected IPv4.");

static int ParseInt(string text, int min, int max) => int.TryParse(text, out int value) &&
    value >= min && value <= max ? value : throw new ArgumentException("Value out of range.");

#if !BC_M5_LOBBY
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

#else
static async Task LobbyControlsAsync(LobbyServer lobby, RelayServer relay, CancellationTokenSource shutdown)
{
    try
    {
        while (await Console.In.ReadLineAsync(shutdown.Token) is { } command)
        {
            switch (command.Trim())
            {
                case "directory-stop": await lobby.StopAsync(); break;
                case "directory-start": await lobby.StartAsync(shutdown.Token); break;
                case "rotate-invites": lobby.RotateInvites(); break;
                case "stats": lobby.LogSummary(); relay.LogStats(); break;
                case "quit": await shutdown.CancelAsync(); return;
                default: Console.WriteLine("Commands: directory-stop, directory-start, rotate-invites, stats, quit"); break;
            }
        }
    }
    catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { }
    catch (IOException) { Console.Error.WriteLine("Directory listener unavailable."); }
}
#endif
