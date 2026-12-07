using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace BetterConnection.M3.NetSim;

public enum TrafficDirection
{
    ClientToHost,
    HostToClient
}

public sealed record DirectionalFaultProfile
{
    public int BaseDelayMs { get; init; }
    public int JitterMs { get; init; }
    public double LossRate { get; init; }
    public bool ManualBlackout { get; init; }
    public long BlackoutUntilTick { get; init; }

    public bool IsBlackoutActive(long nowTicks) =>
        ManualBlackout || (BlackoutUntilTick > 0 && nowTicks < BlackoutUntilTick);

    public DirectionalFaultProfileDto ToDto(long nowTicks) => new()
    {
        BaseDelayMs = BaseDelayMs,
        JitterMs = JitterMs,
        LossRate = LossRate,
        ManualBlackout = ManualBlackout,
        TimedBlackoutRemainingMs = BlackoutUntilTick > nowTicks
            ? (BlackoutUntilTick - nowTicks) * 1000.0 / System.Diagnostics.Stopwatch.Frequency
            : 0.0
    };
}

public sealed class DirectionalFaultProfileDto
{
    public int BaseDelayMs { get; set; }
    public int JitterMs { get; set; }
    public double LossRate { get; set; }
    public bool ManualBlackout { get; set; }
    public double TimedBlackoutRemainingMs { get; set; }
}

public sealed class DirectionalStatsSnapshot
{
    public long PacketsReceived { get; set; }
    public long PacketsForwarded { get; set; }
    public long PacketsDroppedLoss { get; set; }
    public long PacketsDroppedBlackout { get; set; }
    public long BytesReceived { get; set; }
    public long BytesForwarded { get; set; }
    public double AppliedDelayMinMs { get; set; }
    public double AppliedDelayMeanMs { get; set; }
    public double AppliedDelayP95Ms { get; set; }
    public double AppliedDelayMaxMs { get; set; }
    public int DelaySampleCount { get; set; }
}

public sealed class ProxyEventRecord
{
    public double MonotonicMs { get; set; }
    public string TimestampUtc { get; set; } = string.Empty;
    public string RouteId { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty;
    public string Direction { get; set; } = string.Empty;
    public int? DurationMs { get; set; }
    public string? Detail { get; set; }
}

public sealed class RouteStatsSnapshot
{
    public string RouteId { get; set; } = string.Empty;
    public int ListenPort { get; set; }
    public string TargetIp { get; set; } = string.Empty;
    public int TargetPort { get; set; }
    public int ActiveClientSockets { get; set; }
    public long BlackoutsTriggered { get; set; }
    public DirectionalFaultProfileDto ClientToHostConfig { get; set; } = new();
    public DirectionalFaultProfileDto HostToClientConfig { get; set; } = new();
    public DirectionalStatsSnapshot ClientToHostStats { get; set; } = new();
    public DirectionalStatsSnapshot HostToClientStats { get; set; } = new();
}

public sealed class ProxyHubStatsSnapshot
{
    public int Seed { get; set; }
    public double UptimeMs { get; set; }
    public string CapturedAtUtc { get; set; } = string.Empty;
    public List<RouteStatsSnapshot> Routes { get; set; } = new();
    public List<ProxyEventRecord> Events { get; set; } = new();
}

public sealed class FaultUpdateRequest
{
    public string? RouteId { get; set; }
    public DirectionalFaultUpdate? ClientToHost { get; set; }
    public DirectionalFaultUpdate? HostToClient { get; set; }
}

public sealed class DirectionalFaultUpdate
{
    public int? BaseDelayMs { get; set; }
    public int? JitterMs { get; set; }
    public double? LossRate { get; set; }
    public bool? ManualBlackout { get; set; }
}

public sealed class BlackoutRequest
{
    public string? RouteId { get; set; }
    public string? Direction { get; set; } // "both", "c2h", "h2c", "clear"
    public int DurationMs { get; set; }
    public string? Reason { get; set; }
}
