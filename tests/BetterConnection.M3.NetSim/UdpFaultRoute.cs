using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace BetterConnection.M3.NetSim;

/// <summary>
/// Bidirectional UDP forwarder binding one local proxy port and multiplexing each downstream client socket
/// onto a dedicated upstream socket toward the host ENet port, applying deterministic per-direction faults.
/// </summary>
public sealed class UdpFaultRoute : IDisposable
{
    private const int MaxDelaySamples = 8192;

    private readonly UdpClient _downstreamListener;
    private readonly IPEndPoint _targetEndPoint;
    private readonly Random _rng;
    private readonly object _faultLock = new();
    private readonly object _queueLock = new();
    private readonly object _telemetryLock = new();
    private readonly ConcurrentDictionary<IPEndPoint, UpstreamClientSession> _sessions = new();
    private readonly PriorityQueue<ScheduledDatagram, (long TargetTick, long Seq)> _sendQueue = new();
    private readonly AutoResetEvent _queueSignal = new(false);
    private readonly CancellationTokenSource _cts = new();
    private readonly long _startTick;
    private readonly List<ProxyEventRecord> _events = new();

    private DirectionalFaultProfile _c2hConfig = new();
    private DirectionalFaultProfile _h2cConfig = new();
    private readonly TelemetryBucket _c2hTelemetry = new();
    private readonly TelemetryBucket _h2cTelemetry = new();
    private long _nextSeq;
    private long _blackoutsTriggered;
    private int _disposed;
    private Task? _recvLoopTask;
    private Thread? _senderThread;

    public UdpFaultRoute(string routeId, int listenPort, IPEndPoint targetEndPoint, int seed, long hubStartTick = 0)
    {
        if (string.IsNullOrWhiteSpace(routeId)) throw new ArgumentNullException(nameof(routeId));
        _targetEndPoint = targetEndPoint ?? throw new ArgumentNullException(nameof(targetEndPoint));

        RouteId = routeId;
        Seed = seed;
        _startTick = hubStartTick > 0 ? hubStartTick : Stopwatch.GetTimestamp();
        _rng = new Random(seed);

        _downstreamListener = new UdpClient(new IPEndPoint(IPAddress.Loopback, listenPort));
        ListenPort = ((IPEndPoint)_downstreamListener.Client.LocalEndPoint!).Port;
    }

    public string RouteId { get; }
    public int ListenPort { get; }
    public int Seed { get; }
    public IPEndPoint TargetEndPoint => _targetEndPoint;

    public void Start()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (_recvLoopTask != null) return;

        _senderThread = new Thread(SenderLoop)
        {
            IsBackground = true,
            Name = $"NetSim-Sender-{RouteId}",
            Priority = ThreadPriority.AboveNormal
        };
        _senderThread.Start();
        _recvLoopTask = Task.Run(DownstreamReceiveLoopAsync);
    }

    public void UpdateFaults(DirectionalFaultUpdate? c2h, DirectionalFaultUpdate? h2c)
    {
        lock (_faultLock)
        {
            if (c2h != null) _c2hConfig = ApplyUpdate(_c2hConfig, c2h);
            if (h2c != null) _h2cConfig = ApplyUpdate(_h2cConfig, h2c);
        }

        RecordEvent("FaultUpdated", "both", null,
            $"c2h=({_c2hConfig.BaseDelayMs}+-{_c2hConfig.JitterMs}ms,loss={_c2hConfig.LossRate:P1},blk={_c2hConfig.ManualBlackout}) " +
            $"h2c=({_h2cConfig.BaseDelayMs}+-{_h2cConfig.JitterMs}ms,loss={_h2cConfig.LossRate:P1},blk={_h2cConfig.ManualBlackout})");
    }

    public (long StartedTick, long? EndsTick) SetBlackout(string direction, int durationMs, string? reason = null)
    {
        string normalized = string.IsNullOrWhiteSpace(direction) ? "both" : direction.Trim().ToLowerInvariant();
        bool enableManual = durationMs <= 0 && normalized != "clear";
        long startedTick;
        long untilTick;

        lock (_faultLock)
        {
            startedTick = Stopwatch.GetTimestamp();
            untilTick = durationMs > 0 && normalized != "clear"
                ? startedTick + (long)(durationMs * (Stopwatch.Frequency / 1000.0))
                : 0;
            if (normalized == "clear")
            {
                _c2hConfig = _c2hConfig with { ManualBlackout = false, BlackoutUntilTick = 0 };
                _h2cConfig = _h2cConfig with { ManualBlackout = false, BlackoutUntilTick = 0 };
            }
            else
            {
                if (normalized is "both" or "c2h" or "clienttohost")
                {
                    _c2hConfig = _c2hConfig with { ManualBlackout = enableManual, BlackoutUntilTick = untilTick };
                }
                if (normalized is "both" or "h2c" or "hosttoclient")
                {
                    _h2cConfig = _h2cConfig with { ManualBlackout = enableManual, BlackoutUntilTick = untilTick };
                }
                Interlocked.Increment(ref _blackoutsTriggered);
            }
        }

        RecordEvent(normalized == "clear" ? "BlackoutCleared" : "BlackoutStarted", normalized,
            durationMs > 0 ? durationMs : null, reason);
        return (startedTick, untilTick > 0 ? untilTick : null);
    }

    public RouteStatsSnapshot GetSnapshot()
    {
        long now = Stopwatch.GetTimestamp();
        DirectionalFaultProfile c2h;
        DirectionalFaultProfile h2c;
        lock (_faultLock)
        {
            c2h = _c2hConfig;
            h2c = _h2cConfig;
        }

        return new RouteStatsSnapshot
        {
            RouteId = RouteId,
            ListenPort = ListenPort,
            TargetIp = _targetEndPoint.Address.ToString(),
            TargetPort = _targetEndPoint.Port,
            ActiveClientSockets = _sessions.Count,
            BlackoutsTriggered = Interlocked.Read(ref _blackoutsTriggered),
            ClientToHostConfig = c2h.ToDto(now),
            HostToClientConfig = h2c.ToDto(now),
            ClientToHostStats = _c2hTelemetry.Snapshot(),
            HostToClientStats = _h2cTelemetry.Snapshot()
        };
    }

    public IReadOnlyList<ProxyEventRecord> GetEvents()
    {
        lock (_telemetryLock)
        {
            return _events.ToArray();
        }
    }

    private async Task DownstreamReceiveLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            UdpReceiveResult result;
            try
            {
                result = await _downstreamListener.ReceiveAsync(_cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException)
            {
                if (_cts.IsCancellationRequested) break;
                continue;
            }

            UpstreamClientSession session = GetOrCreateSession(result.RemoteEndPoint);
            session.LastActivityTicks = Stopwatch.GetTimestamp();
            HandlePacket(TrafficDirection.ClientToHost, result.Buffer, session);
        }
    }

    private UpstreamClientSession GetOrCreateSession(IPEndPoint clientEndPoint)
    {
        return _sessions.GetOrAdd(clientEndPoint, ep =>
        {
            var upstream = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            var session = new UpstreamClientSession(ep, upstream);
            session.ReceiveTask = Task.Run(() => UpstreamReceiveLoopAsync(session));
            RecordEvent("ClientSocketBound", "c2h", null,
                $"client={ep.Address}:{ep.Port} upstreamPort={((IPEndPoint)upstream.Client.LocalEndPoint!).Port}");
            return session;
        });
    }

    private async Task UpstreamReceiveLoopAsync(UpstreamClientSession session)
    {
        while (!_cts.IsCancellationRequested)
        {
            UdpReceiveResult result;
            try
            {
                result = await session.UpstreamClient.ReceiveAsync(_cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException)
            {
                if (_cts.IsCancellationRequested) break;
                continue;
            }

            session.LastActivityTicks = Stopwatch.GetTimestamp();
            HandlePacket(TrafficDirection.HostToClient, result.Buffer, session);
        }
    }

    private void HandlePacket(TrafficDirection direction, byte[] payload, UpstreamClientSession session)
    {
        long now = Stopwatch.GetTimestamp();
        TelemetryBucket bucket = direction == TrafficDirection.ClientToHost ? _c2hTelemetry : _h2cTelemetry;
        DirectionalFaultProfile profile;
        bool dropBlackout;
        bool dropLoss = false;
        double delayMs = 0;

        lock (_faultLock)
        {
            bucket.RecordReceive(payload.Length);
            profile = direction == TrafficDirection.ClientToHost ? _c2hConfig : _h2cConfig;
            dropBlackout = profile.IsBlackoutActive(Stopwatch.GetTimestamp());
            if (!dropBlackout)
            {
                if (profile.LossRate > 0.0 && _rng.NextDouble() < profile.LossRate)
                {
                    dropLoss = true;
                }
                else
                {
                    double jitterOffset = profile.JitterMs > 0
                        ? (_rng.NextDouble() * 2.0 - 1.0) * profile.JitterMs
                        : 0.0;
                    delayMs = Math.Max(0.0, profile.BaseDelayMs + jitterOffset);
                }
            }
        }

        if (dropBlackout)
        {
            bucket.RecordBlackoutDrop();
            return;
        }

        if (dropLoss)
        {
            bucket.RecordLossDrop();
            return;
        }

        if (delayMs <= 0.05)
        {
            SendDatagram(direction, payload, session, bucket, 0.0);
            return;
        }

        long delayTicks = (long)(delayMs * (Stopwatch.Frequency / 1000.0));
        long targetTick = now + delayTicks;
        lock (_queueLock)
        {
            long seq = Interlocked.Increment(ref _nextSeq);
            _sendQueue.Enqueue(new ScheduledDatagram(direction, payload, session, delayMs), (targetTick, seq));
        }
        _queueSignal.Set();
    }

    private void SenderLoop()
    {
        while (!_cts.IsCancellationRequested)
        {
            ScheduledDatagram? due = null;
            int waitMs = Timeout.Infinite;

            lock (_queueLock)
            {
                if (_sendQueue.TryPeek(out _, out var priority))
                {
                    long now = Stopwatch.GetTimestamp();
                    long remainingTicks = priority.TargetTick - now;
                    if (remainingTicks <= 0)
                    {
                        due = _sendQueue.Dequeue();
                    }
                    else
                    {
                        double remainingMs = remainingTicks * 1000.0 / Stopwatch.Frequency;
                        waitMs = remainingMs > 2.0 ? Math.Max(1, (int)(remainingMs - 1.0)) : 0;
                    }
                }
            }

            if (due != null)
            {
                TelemetryBucket bucket = due.Direction == TrafficDirection.ClientToHost ? _c2hTelemetry : _h2cTelemetry;
                SendDatagram(due.Direction, due.Payload, due.Session, bucket, due.DelayMs);
                continue;
            }

            if (waitMs == 0)
            {
                Thread.SpinWait(64);
                continue;
            }

            _queueSignal.WaitOne(waitMs == Timeout.Infinite ? 50 : waitMs);
        }
    }

    private void SendDatagram(
        TrafficDirection direction,
        byte[] payload,
        UpstreamClientSession session,
        TelemetryBucket bucket,
        double appliedDelayMs)
    {
        try
        {
            lock (_faultLock)
            {
                DirectionalFaultProfile profile = direction == TrafficDirection.ClientToHost ? _c2hConfig : _h2cConfig;
                if (profile.IsBlackoutActive(Stopwatch.GetTimestamp()))
                {
                    bucket.RecordBlackoutDrop();
                    return;
                }

                if (direction == TrafficDirection.ClientToHost)
                {
                    session.UpstreamClient.Send(payload, payload.Length, _targetEndPoint);
                }
                else
                {
                    _downstreamListener.Send(payload, payload.Length, session.ClientEndPoint);
                }
            }

            bucket.RecordForwarded(payload.Length, appliedDelayMs);
        }
        catch (ObjectDisposedException)
        {
        }
        catch (SocketException)
        {
        }
    }

    private static DirectionalFaultProfile ApplyUpdate(DirectionalFaultProfile current, DirectionalFaultUpdate update)
    {
        int baseDelay = update.BaseDelayMs.HasValue ? Math.Max(0, update.BaseDelayMs.Value) : current.BaseDelayMs;
        int jitter = update.JitterMs.HasValue ? Math.Max(0, update.JitterMs.Value) : current.JitterMs;
        double loss = update.LossRate.HasValue ? Math.Clamp(update.LossRate.Value, 0.0, 1.0) : current.LossRate;
        bool manualBlackout = update.ManualBlackout ?? current.ManualBlackout;
        return current with
        {
            BaseDelayMs = baseDelay,
            JitterMs = jitter,
            LossRate = loss,
            ManualBlackout = manualBlackout,
            BlackoutUntilTick = update.ManualBlackout == false ? 0 : current.BlackoutUntilTick
        };
    }

    private void RecordEvent(string kind, string direction, int? durationMs, string? detail)
    {
        double monoMs = (Stopwatch.GetTimestamp() - _startTick) * 1000.0 / Stopwatch.Frequency;
        lock (_telemetryLock)
        {
            _events.Add(new ProxyEventRecord
            {
                MonotonicMs = Math.Round(monoMs, 2),
                TimestampUtc = DateTimeOffset.UtcNow.ToString("O"),
                RouteId = RouteId,
                Kind = kind,
                Direction = direction,
                DurationMs = durationMs,
                Detail = detail
            });
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        _cts.Cancel();
        _queueSignal.Set();
        try { _downstreamListener.Close(); } catch { }
        try { _downstreamListener.Dispose(); } catch { }

        foreach (var kv in _sessions)
        {
            try { kv.Value.UpstreamClient.Close(); } catch { }
            try { kv.Value.UpstreamClient.Dispose(); } catch { }
        }
        _sessions.Clear();

        if (_senderThread != null && _senderThread.IsAlive)
        {
            _senderThread.Join(TimeSpan.FromSeconds(1));
        }
        _queueSignal.Dispose();
        _cts.Dispose();
    }

    private sealed class UpstreamClientSession
    {
        public UpstreamClientSession(IPEndPoint clientEndPoint, UdpClient upstreamClient)
        {
            ClientEndPoint = clientEndPoint;
            UpstreamClient = upstreamClient;
            LastActivityTicks = Stopwatch.GetTimestamp();
        }

        public IPEndPoint ClientEndPoint { get; }
        public UdpClient UpstreamClient { get; }
        public long LastActivityTicks;
        public Task? ReceiveTask;
    }

    private sealed record ScheduledDatagram(
        TrafficDirection Direction,
        byte[] Payload,
        UpstreamClientSession Session,
        double DelayMs);

    private sealed class TelemetryBucket
    {
        private readonly object _lock = new();
        private long _packetsReceived;
        private long _packetsForwarded;
        private long _packetsDroppedLoss;
        private long _packetsDroppedBlackout;
        private long _bytesReceived;
        private long _bytesForwarded;
        private double _delaySumMs;
        private double _delayMinMs = double.MaxValue;
        private double _delayMaxMs;
        private readonly double[] _delaySamples = new double[MaxDelaySamples];
        private int _sampleWriteIndex;
        private int _sampleTotalCount;

        public void RecordReceive(int bytes)
        {
            lock (_lock)
            {
                _packetsReceived++;
                _bytesReceived += bytes;
            }
        }

        public void RecordBlackoutDrop()
        {
            lock (_lock)
            {
                _packetsDroppedBlackout++;
            }
        }

        public void RecordLossDrop()
        {
            lock (_lock)
            {
                _packetsDroppedLoss++;
            }
        }

        public void RecordForwarded(int bytes, double delayMs)
        {
            lock (_lock)
            {
                _packetsForwarded++;
                _bytesForwarded += bytes;
                _delaySumMs += delayMs;
                if (delayMs < _delayMinMs) _delayMinMs = delayMs;
                if (delayMs > _delayMaxMs) _delayMaxMs = delayMs;

                _delaySamples[_sampleWriteIndex % MaxDelaySamples] = delayMs;
                _sampleWriteIndex++;
                if (_sampleTotalCount < MaxDelaySamples) _sampleTotalCount++;
            }
        }

        public DirectionalStatsSnapshot Snapshot()
        {
            lock (_lock)
            {
                double p95 = 0.0;
                if (_sampleTotalCount > 0)
                {
                    var copy = _delaySamples.Take(_sampleTotalCount).ToArray();
                    Array.Sort(copy);
                    int idx = Math.Min(copy.Length - 1, (int)Math.Floor(0.95 * (copy.Length - 1)));
                    p95 = copy[idx];
                }

                return new DirectionalStatsSnapshot
                {
                    PacketsReceived = _packetsReceived,
                    PacketsForwarded = _packetsForwarded,
                    PacketsDroppedLoss = _packetsDroppedLoss,
                    PacketsDroppedBlackout = _packetsDroppedBlackout,
                    BytesReceived = _bytesReceived,
                    BytesForwarded = _bytesForwarded,
                    AppliedDelayMinMs = _packetsForwarded > 0 ? Math.Round(_delayMinMs, 3) : 0.0,
                    AppliedDelayMeanMs = _packetsForwarded > 0 ? Math.Round(_delaySumMs / _packetsForwarded, 3) : 0.0,
                    AppliedDelayP95Ms = Math.Round(p95, 3),
                    AppliedDelayMaxMs = Math.Round(_delayMaxMs, 3),
                    DelaySampleCount = _sampleTotalCount
                };
            }
        }
    }
}
