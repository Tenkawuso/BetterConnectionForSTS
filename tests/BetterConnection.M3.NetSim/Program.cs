using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Runtime.InteropServices;
using System.Threading;

namespace BetterConnection.M3.NetSim;

internal static class Program
{
    [DllImport("winmm.dll")]
    private static extern uint timeBeginPeriod(uint period);

    [DllImport("winmm.dll")]
    private static extern uint timeEndPeriod(uint period);

    private static int Main(string[] args)
    {
        int hostPort = ParseIntArg(args, "--host-port", 33771);
        int controlPort = ParseIntArg(args, "--control-port", 34900);
        int seed = ParseIntArg(args, "--seed", 20261202);
        int c2hDelay = ParseIntArg(args, "--c2h-delay", 0);
        int c2hJitter = ParseIntArg(args, "--c2h-jitter", 0);
        double c2hLoss = ParseDoubleArg(args, "--c2h-loss", 0.0);
        int h2cDelay = ParseIntArg(args, "--h2c-delay", 0);
        int h2cJitter = ParseIntArg(args, "--h2c-jitter", 0);
        double h2cLoss = ParseDoubleArg(args, "--h2c-loss", 0.0);
        string? metricsOut = ParseStringArg(args, "--metrics-out");
        List<(string RouteId, int ListenPort)> routes = ParseRoutes(args);

        if (routes.Count == 0)
        {
            Console.Error.WriteLine("At least one --route=<routeId>:<listenPort> or --routes=1000:34101,... is required.");
            return 2;
        }

        bool highResTimerActive = false;
        if (OperatingSystem.IsWindows())
        {
            highResTimerActive = timeBeginPeriod(1) == 0;
        }

        using var shutdownEvent = new ManualResetEventSlim(false);
        using var hub = new MultiSeatUdpProxyHub(seed);
        try
        {
            var target = new IPEndPoint(IPAddress.Loopback, hostPort);
            foreach ((string routeId, int listenPort) in routes)
            {
                var route = hub.AddRoute(routeId, listenPort, target);
                if (c2hDelay > 0 || c2hJitter > 0 || c2hLoss > 0 || h2cDelay > 0 || h2cJitter > 0 || h2cLoss > 0)
                {
                    route.UpdateFaults(
                        new DirectionalFaultUpdate { BaseDelayMs = c2hDelay, JitterMs = c2hJitter, LossRate = c2hLoss },
                        new DirectionalFaultUpdate { BaseDelayMs = h2cDelay, JitterMs = h2cJitter, LossRate = h2cLoss });
                }
                Console.WriteLine($"[NetSim] Route {routeId}: 127.0.0.1:{route.ListenPort} -> 127.0.0.1:{hostPort}");
            }

            hub.StartControlServer(controlPort, () => shutdownEvent.Set());
            Console.WriteLine($"[NetSim] Ready control=http://127.0.0.1:{controlPort}/ seed={seed} highResTimer={highResTimerActive}");
            Console.CancelKeyPress += (_, e) =>
            {
                e.Cancel = true;
                shutdownEvent.Set();
            };

            shutdownEvent.Wait();
            if (!string.IsNullOrWhiteSpace(metricsOut))
            {
                hub.SaveMetricsFile(metricsOut);
                Console.WriteLine($"[NetSim] Wrote metrics to {metricsOut}");
            }
            return 0;
        }
        finally
        {
            if (highResTimerActive)
            {
                timeEndPeriod(1);
            }
        }
    }

    private static List<(string RouteId, int ListenPort)> ParseRoutes(string[] args)
    {
        var result = new List<(string, int)>();
        foreach (string arg in args)
        {
            if (arg.StartsWith("--route=", StringComparison.OrdinalIgnoreCase))
            {
                AddPair(arg.Substring("--route=".Length), result);
            }
            else if (arg.StartsWith("--routes=", StringComparison.OrdinalIgnoreCase))
            {
                string raw = arg.Substring("--routes=".Length);
                foreach (string item in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    AddPair(item, result);
                }
            }
        }
        return result;

        static void AddPair(string pair, List<(string, int)> dest)
        {
            string[] parts = pair.Split(':');
            if (parts.Length == 2 && int.TryParse(parts[1], out int port))
            {
                dest.Add((parts[0], port));
            }
        }
    }

    private static string? ParseStringArg(string[] args, string key)
    {
        string prefix = key + "=";
        foreach (string arg in args)
        {
            if (arg.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return arg.Substring(prefix.Length);
            }
        }
        return null;
    }

    private static int ParseIntArg(string[] args, string key, int fallback) =>
        int.TryParse(ParseStringArg(args, key), NumberStyles.Integer, CultureInfo.InvariantCulture, out int val)
            ? val
            : fallback;

    private static double ParseDoubleArg(string[] args, string key, double fallback) =>
        double.TryParse(ParseStringArg(args, key), NumberStyles.Float, CultureInfo.InvariantCulture, out double val)
            ? val
            : fallback;
}
