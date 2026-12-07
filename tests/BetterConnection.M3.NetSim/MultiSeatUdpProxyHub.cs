using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace BetterConnection.M3.NetSim;

/// <summary>
/// Hosts isolated per-seat UDP fault-injecting routes sharing one monotonic clock and RNG seed progression,
/// plus an optional localhost HTTP control API for dynamic mid-run blackout/delay/loss adjustments.
/// </summary>
public sealed class MultiSeatUdpProxyHub : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private readonly Dictionary<string, UdpFaultRoute> _routes = new(StringComparer.OrdinalIgnoreCase);
    private readonly long _startTick = Stopwatch.GetTimestamp();
    private HttpListener? _http;
    private CancellationTokenSource? _httpCts;
    private Task? _httpTask;
    private int _disposed;

    public MultiSeatUdpProxyHub(int seed)
    {
        Seed = seed;
    }

    public int Seed { get; }

    public IReadOnlyCollection<UdpFaultRoute> Routes => _routes.Values;

    public UdpFaultRoute AddRoute(string routeId, int listenPort, IPEndPoint targetEndPoint, int? routeSeedOffset = null)
    {
        int offset = routeSeedOffset ?? _routes.Count;
        int routeSeed = unchecked(Seed + (offset * 7919));
        var route = new UdpFaultRoute(routeId, listenPort, targetEndPoint, routeSeed, _startTick);
        _routes[routeId] = route;
        route.Start();
        return route;
    }

    public bool TryGetRoute(string routeId, out UdpFaultRoute? route) =>
        _routes.TryGetValue(routeId, out route);

    public ProxyHubStatsSnapshot CaptureSnapshot()
    {
        double uptimeMs = (Stopwatch.GetTimestamp() - _startTick) * 1000.0 / Stopwatch.Frequency;
        var routes = _routes.Values
            .OrderBy(r => r.RouteId, StringComparer.OrdinalIgnoreCase)
            .Select(r => r.GetSnapshot())
            .ToList();
        var events = _routes.Values
            .SelectMany(r => r.GetEvents())
            .OrderBy(e => e.MonotonicMs)
            .ToList();

        return new ProxyHubStatsSnapshot
        {
            Seed = Seed,
            UptimeMs = Math.Round(uptimeMs, 2),
            CapturedAtUtc = DateTimeOffset.UtcNow.ToString("O"),
            Routes = routes,
            Events = events
        };
    }

    public void SaveMetricsFile(string outputPath)
    {
        string? dir = Path.GetDirectoryName(Path.GetFullPath(outputPath));
        if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
        File.WriteAllText(outputPath, JsonSerializer.Serialize(CaptureSnapshot(), JsonOptions));
    }

    public void StartControlServer(int controlPort, Action? onShutdownRequested = null)
    {
        if (_http != null) return;
        _httpCts = new CancellationTokenSource();
        _http = new HttpListener();
        _http.Prefixes.Add($"http://127.0.0.1:{controlPort}/");
        _http.Start();
        _httpTask = Task.Run(() => ServeControlLoopAsync(_httpCts.Token, onShutdownRequested));
    }

    private async Task ServeControlLoopAsync(CancellationToken ct, Action? onShutdownRequested)
    {
        while (!ct.IsCancellationRequested && _http != null && _http.IsListening)
        {
            HttpListenerContext ctx;
            try
            {
                ctx = await _http.GetContextAsync().ConfigureAwait(false);
            }
            catch (HttpListenerException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }

            try
            {
                string path = ctx.Request.Url?.AbsolutePath.TrimEnd('/').ToLowerInvariant() ?? string.Empty;
                if (path == "/health")
                {
                    await WriteJsonAsync(ctx, 200, new { ok = true, seed = Seed, routes = _routes.Count });
                }
                else if (path == "/stats")
                {
                    await WriteJsonAsync(ctx, 200, CaptureSnapshot());
                }
                else if (path == "/fault" && string.Equals(ctx.Request.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase))
                {
                    string body = await ReadBodyAsync(ctx.Request);
                    var req = JsonSerializer.Deserialize<FaultUpdateRequest>(body, JsonOptions)
                              ?? new FaultUpdateRequest();
                    int updated = ApplyFaultRequest(req);
                    await WriteJsonAsync(ctx, 200, new { ok = true, updatedRoutes = updated });
                }
                else if (path == "/blackout" && string.Equals(ctx.Request.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase))
                {
                    string body = await ReadBodyAsync(ctx.Request);
                    var req = JsonSerializer.Deserialize<BlackoutRequest>(body, JsonOptions)
                              ?? new BlackoutRequest();
                    var timings = SelectTargets(req.RouteId).Select(route =>
                    {
                        var blackout = route.SetBlackout(req.Direction ?? "both", req.DurationMs, req.Reason);
                        return new { route.RouteId, blackout.StartedTick, blackout.EndsTick };
                    }).ToArray();
                    await WriteJsonAsync(ctx, 200, new { ok = true, updatedRoutes = timings.Length, timings });
                }
                else if (path == "/shutdown" && string.Equals(ctx.Request.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase))
                {
                    var snap = CaptureSnapshot();
                    await WriteJsonAsync(ctx, 200, snap);
                    onShutdownRequested?.Invoke();
                }
                else
                {
                    await WriteJsonAsync(ctx, 404, new { ok = false, error = "NotFound" });
                }
            }
            catch (Exception ex)
            {
                try
                {
                    await WriteJsonAsync(ctx, 500, new { ok = false, error = ex.Message });
                }
                catch
                {
                }
            }
        }
    }

    private int ApplyFaultRequest(FaultUpdateRequest req)
    {
        IEnumerable<UdpFaultRoute> targets = SelectTargets(req.RouteId);
        int count = 0;
        foreach (var route in targets)
        {
            route.UpdateFaults(req.ClientToHost, req.HostToClient);
            count++;
        }
        return count;
    }

    private IEnumerable<UdpFaultRoute> SelectTargets(string? routeId)
    {
        if (string.IsNullOrWhiteSpace(routeId) || string.Equals(routeId, "all", StringComparison.OrdinalIgnoreCase))
        {
            return _routes.Values;
        }
        return _routes.TryGetValue(routeId, out var route) ? new[] { route } : Array.Empty<UdpFaultRoute>();
    }

    private static async Task<string> ReadBodyAsync(HttpListenerRequest request)
    {
        using var reader = new StreamReader(request.InputStream, request.ContentEncoding ?? Encoding.UTF8);
        return await reader.ReadToEndAsync().ConfigureAwait(false);
    }

    private static async Task WriteJsonAsync(HttpListenerContext ctx, int statusCode, object payload)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload, JsonOptions));
        ctx.Response.StatusCode = statusCode;
        ctx.Response.ContentType = "application/json; charset=utf-8";
        ctx.Response.ContentLength64 = bytes.Length;
        await ctx.Response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
        ctx.Response.Close();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        _httpCts?.Cancel();
        try { _http?.Stop(); } catch { }
        try { _http?.Close(); } catch { }
        _httpCts?.Dispose();

        foreach (var route in _routes.Values)
        {
            route.Dispose();
        }
        _routes.Clear();
    }
}
