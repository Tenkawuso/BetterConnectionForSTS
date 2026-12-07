using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;
using BetterConnection.M3.NetSim;
using Xunit;

namespace BetterConnection.M0.Tests;

public class M3NetSimProxyTests
{
    [Fact]
    public async Task LosslessMultiRouteProxyForwardsBidirectionallyAndIsolatesSingleRouteBlackout()
    {
        using var targetHost = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        int hostPort = ((IPEndPoint)targetHost.Client.LocalEndPoint!).Port;
        using var hub = new MultiSeatUdpProxyHub(seed: 12345);

        var route1 = hub.AddRoute("1000", listenPort: 0, new IPEndPoint(IPAddress.Loopback, hostPort));
        var route2 = hub.AddRoute("2000", listenPort: 0, new IPEndPoint(IPAddress.Loopback, hostPort));

        using var client1 = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var client2 = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));

        // Echo loop on targetHost sending every datagram back to its observed upstream source endpoint.
        using var hostCts = new System.Threading.CancellationTokenSource();
        Task hostEcho = Task.Run(async () =>
        {
            while (!hostCts.IsCancellationRequested)
            {
                try
                {
                    var rx = await targetHost.ReceiveAsync(hostCts.Token);
                    await targetHost.SendAsync(rx.Buffer, rx.RemoteEndPoint, hostCts.Token);
                }
                catch
                {
                    break;
                }
            }
        });

        try
        {
            byte[] ping1 = Encoding.UTF8.GetBytes("c1-lossless");
            byte[] ping2 = Encoding.UTF8.GetBytes("c2-lossless");
            await client1.SendAsync(ping1, new IPEndPoint(IPAddress.Loopback, route1.ListenPort));
            await client2.SendAsync(ping2, new IPEndPoint(IPAddress.Loopback, route2.ListenPort));

            var rx1 = await ReceiveWithTimeoutAsync(client1, 2000);
            var rx2 = await ReceiveWithTimeoutAsync(client2, 2000);
            Assert.NotNull(rx1);
            Assert.NotNull(rx2);
            Assert.Equal("c1-lossless", Encoding.UTF8.GetString(rx1!.Value.Buffer));
            Assert.Equal("c2-lossless", Encoding.UTF8.GetString(rx2!.Value.Buffer));

            // Blackout route 1 only; route 2 must stay completely unaffected.
            route1.SetBlackout("both", durationMs: 0, reason: "SingleSeatIsolationTest");
            await client1.SendAsync(Encoding.UTF8.GetBytes("c1-blocked"), new IPEndPoint(IPAddress.Loopback, route1.ListenPort));
            await client2.SendAsync(Encoding.UTF8.GetBytes("c2-alive"), new IPEndPoint(IPAddress.Loopback, route2.ListenPort));

            var blockedRx1 = await ReceiveWithTimeoutAsync(client1, 250);
            Assert.Null(blockedRx1);

            var aliveRx2 = await ReceiveWithTimeoutAsync(client2, 2000);
            Assert.NotNull(aliveRx2);
            Assert.Equal("c2-alive", Encoding.UTF8.GetString(aliveRx2!.Value.Buffer));

            // Clear blackout on route 1 -> traffic resumes immediately.
            route1.SetBlackout("clear", 0);
            await client1.SendAsync(Encoding.UTF8.GetBytes("c1-resumed"), new IPEndPoint(IPAddress.Loopback, route1.ListenPort));
            var resumedRx1 = await ReceiveWithTimeoutAsync(client1, 2000);
            Assert.NotNull(resumedRx1);
            Assert.Equal("c1-resumed", Encoding.UTF8.GetString(resumedRx1!.Value.Buffer));

            var snap1 = route1.GetSnapshot();
            var snap2 = route2.GetSnapshot();
            Assert.Equal(1, snap1.ClientToHostStats.PacketsDroppedBlackout);
            Assert.Equal(2, snap1.ClientToHostStats.PacketsForwarded);
            Assert.Equal(0, snap2.ClientToHostStats.PacketsDroppedBlackout);
            Assert.Equal(2, snap2.ClientToHostStats.PacketsForwarded);
        }
        finally
        {
            hostCts.Cancel();
            targetHost.Close();
            await hostEcho;
        }
    }

    [Fact]
    public async Task DeterministicDirectionalDelayAndLossMatchSeedAndBounds()
    {
        using var targetHost = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        int hostPort = ((IPEndPoint)targetHost.Client.LocalEndPoint!).Port;
        using var hub = new MultiSeatUdpProxyHub(seed: 987654);

        var route = hub.AddRoute("1000", listenPort: 0, new IPEndPoint(IPAddress.Loopback, hostPort));
        route.UpdateFaults(
            new DirectionalFaultUpdate { BaseDelayMs = 40, JitterMs = 15, LossRate = 0.25 },
            new DirectionalFaultUpdate { BaseDelayMs = 20, JitterMs = 10, LossRate = 0.0 });

        using var client = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var delaysObserved = new List<double>();
        var sw = Stopwatch.StartNew();

        using var hostCts = new System.Threading.CancellationTokenSource();
        int hostReceived = 0;
        Task hostTask = Task.Run(async () =>
        {
            while (!hostCts.IsCancellationRequested)
            {
                try
                {
                    var rx = await targetHost.ReceiveAsync(hostCts.Token);
                    hostReceived++;
                    await targetHost.SendAsync(rx.Buffer, rx.RemoteEndPoint, hostCts.Token);
                }
                catch
                {
                    break;
                }
            }
        });

        try
        {
            for (int i = 0; i < 40; i++)
            {
                byte[] msg = Encoding.UTF8.GetBytes($"pkt-{i}");
                await client.SendAsync(msg, new IPEndPoint(IPAddress.Loopback, route.ListenPort));
            }

            await Task.Delay(350);
            while (client.Available > 0)
            {
                _ = await client.ReceiveAsync();
            }

            var snap = route.GetSnapshot();
            Assert.Equal(40, snap.ClientToHostStats.PacketsReceived);
            Assert.InRange(snap.ClientToHostStats.PacketsDroppedLoss, 3, 20);
            Assert.Equal(40, snap.ClientToHostStats.PacketsForwarded + snap.ClientToHostStats.PacketsDroppedLoss);
            Assert.InRange(snap.ClientToHostStats.AppliedDelayMinMs, 24.9, 55.1);
            Assert.InRange(snap.ClientToHostStats.AppliedDelayMaxMs, 24.9, 55.1);
            Assert.InRange(snap.HostToClientStats.AppliedDelayMinMs, 9.9, 30.1);
            Assert.InRange(snap.HostToClientStats.AppliedDelayMaxMs, 9.9, 30.1);
            Assert.Equal(hostReceived, snap.ClientToHostStats.PacketsForwarded);
            Assert.Equal(0, snap.HostToClientStats.PacketsDroppedLoss);
            delaysObserved.Add(sw.Elapsed.TotalMilliseconds);
        }
        finally
        {
            hostCts.Cancel();
            targetHost.Close();
            await hostTask;
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BlackoutDropsPreviouslyDelayedTrafficOnlyInTheAffectedDirection(bool clientToHost)
    {
        using var host = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var client = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var hub = new MultiSeatUdpProxyHub(seed: 12345);
        var route = hub.AddRoute("1000", 0, (IPEndPoint)host.Client.LocalEndPoint!);
        var proxy = new IPEndPoint(IPAddress.Loopback, route.ListenPort);
        byte[] handshake = { 1 };
        byte[] queued = { 2 };
        byte[] unaffected = { 3 };
        await client.SendAsync(handshake, proxy);
        var connected = await ReceiveWithTimeoutAsync(host, 2000);
        Assert.NotNull(connected);
        IPEndPoint upstream = connected.Value.RemoteEndPoint;

        var delay = new DirectionalFaultUpdate { BaseDelayMs = 1000 };
        route.UpdateFaults(clientToHost ? delay : null, clientToHost ? null : delay);
        UdpClient blockedReceiver = clientToHost ? host : client;
        if (clientToHost)
            await client.SendAsync(queued, proxy);
        else
            await host.SendAsync(queued, upstream);

        var deadline = Stopwatch.StartNew();
        long expectedReceives = clientToHost ? 2 : 1;
        DirectionalStatsSnapshot DirectionStats()
        {
            var stats = route.GetSnapshot();
            return clientToHost ? stats.ClientToHostStats : stats.HostToClientStats;
        }

        while (DirectionStats().PacketsReceived < expectedReceives && deadline.ElapsedMilliseconds < 700)
            await Task.Delay(10);
        Assert.Equal(expectedReceives, DirectionStats().PacketsReceived);
        Assert.Equal(expectedReceives - 1, DirectionStats().PacketsForwarded);
        route.SetBlackout(clientToHost ? "c2h" : "h2c", durationMs: 0);

        if (clientToHost)
            await host.SendAsync(unaffected, upstream);
        else
            await client.SendAsync(unaffected, proxy);
        var opposite = await ReceiveWithTimeoutAsync(clientToHost ? client : host, 2000);
        Assert.NotNull(opposite);
        Assert.Equal(unaffected, opposite.Value.Buffer);

        Assert.Null(await ReceiveWithTimeoutAsync(blockedReceiver, 1300));
        Assert.Equal(1, DirectionStats().PacketsDroppedBlackout);
        Assert.Equal(expectedReceives - 1, DirectionStats().PacketsForwarded);
    }

    [Fact]
    public void M3LiveBackoffSchedule_CapsPlateauAt4SecondsAfterAttempt3()
    {
        var policy = new BetterConnection.Transport.ReconnectBackoffPolicy(new[] { 1, 2, 4, 4 });
        Assert.Equal(TimeSpan.FromSeconds(1), policy.NextDelay());
        Assert.Equal(TimeSpan.FromSeconds(2), policy.NextDelay());
        Assert.Equal(TimeSpan.FromSeconds(4), policy.NextDelay());
        Assert.Equal(TimeSpan.FromSeconds(4), policy.NextDelay());
        Assert.Equal(TimeSpan.FromSeconds(4), policy.NextDelay());
        policy.Reset();
        Assert.Equal(TimeSpan.FromSeconds(1), policy.NextDelay());
    }

    private static async Task<UdpReceiveResult?> ReceiveWithTimeoutAsync(UdpClient client, int timeoutMs)
    {
        using var cts = new System.Threading.CancellationTokenSource(timeoutMs);
        try
        {
            return await client.ReceiveAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
    }
}
