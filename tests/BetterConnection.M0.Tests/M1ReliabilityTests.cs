using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using BetterConnection.Persistence;
using BetterConnection.Session;
using BetterConnection.Transport;
using Xunit;

namespace BetterConnection.M0.Tests
{
    public sealed class M1ReliabilityTests
    {
        [Fact]
        public void OldHostCheckpointCanBeReadWithoutLanEndpointFields()
        {
            var (coordinator, _, _, _) = M0TestHarness.CreateDualPlayerSession(TransportKind.ENet);
            var snapshot = coordinator.CreateCheckpoint("OLD", 0, 2, 1, "Entry", 1, "{}");
            var payload = JsonSerializer.SerializeToNode(snapshot)!.AsObject();
            payload.Remove(nameof(HostSessionCheckpoint.LanHostPort));
            payload.Remove(nameof(HostSessionCheckpoint.LanBindAddress));

            var legacy = payload.Deserialize<HostSessionCheckpoint>();
            Assert.NotNull(legacy);
            Assert.Equal((ushort)0, legacy.LanHostPort);
            Assert.Equal(string.Empty, legacy.LanBindAddress);
            Assert.Equal(snapshot.Seats.Count, legacy.Seats.Count);
        }

        [Fact]
        public void HostCheckpoint_FallsBackToBackupOnCorruption_AndBumpsGenerationToFenceStalePackets()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "BetterConnectionM1Tests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                string checkpointPath = Path.Combine(tempDir, "host_checkpoint.json");
                var (coordinator, combat, bus, clientToken) = M0TestHarness.CreateDualPlayerSession(TransportKind.ENet);

                // Advance seat 1 to gen=2 and record a settled card play
                coordinator.MarkSeatDisconnected(1, 1, "Drop1");
                var recon = bus.ReconnectAndReconcile(1, 0UL, clientToken, 0);
                Assert.True(recon.Authenticated);
                // Re-anchor bus manually: settle seq=1 on gen=2
                long genBeforeRestart = coordinator.GetSeat(1).ConnectionGeneration;
                Assert.Equal(2, genBeforeRestart);

                var snap1 = coordinator.CreateCheckpoint("SEED_M1", 0, 2, 1, "Room1", 1, "{\"act\":0}", 33817, "127.0.0.1");
                SessionCheckpointStore.SaveHostCheckpoint(checkpointPath, snap1);

                var res1 = coordinator.SubmitNonCombatAction(
                    1,
                    genBeforeRestart,
                    1,
                    () => new ActionSettlementRecord(
                        1, 1, 10, 0, "ShopPurchase:RELIC.LANTERN", 200, 150, 50, 0,
                        ActionExecutionStatus.Completed, null, Array.Empty<RngCounterSnapshot>()));
                Assert.True(res1.Accepted);

                var snap2 = coordinator.CreateCheckpoint("SEED_M1", 0, 3, 2, "ShopRoom", 2, "{\"act\":0,\"room\":2}");
                SessionCheckpointStore.SaveHostCheckpoint(checkpointPath, snap2);

                // Corrupt primary -> must load snap1 from .bak cleanly
                File.WriteAllText(checkpointPath, "{corrupt-checkpoint");
                var loaded = SessionCheckpointStore.LoadHostCheckpoint(checkpointPath);
                Assert.True(loaded.Success);
                Assert.True(loaded.UsedBackup);
                Assert.Equal(1L, loaded.Value!.CheckpointSeq);
                Assert.Equal((ushort)33817, loaded.Value.LanHostPort);
                Assert.Equal("127.0.0.1", loaded.Value.LanBindAddress);

                // Restore coordinator on restarted host -> generation must bump (> genBeforeRestart) and fence old packets
                var restoredCoord = new ReconnectSessionCoordinator(new DualTransportSeatVerifier());
                restoredCoord.RestoreFromCheckpoint(loaded.Value);
                Assert.True(restoredCoord.IsInputPaused);
                Assert.True(restoredCoord.GetSeat(1).ConnectionGeneration > genBeforeRestart);

                var staleAttempt = restoredCoord.SubmitPlayCard(
                    1,
                    genBeforeRestart,
                    99,
                    () => throw new InvalidOperationException("Must not execute stale pre-restart packet."));
                Assert.False(staleAttempt.Accepted);

                Assert.True(restoredCoord.AuthenticateAndClaimSeat(1, TransportKind.ENet, 0UL, clientToken, out long newGen, out _));
                Assert.True(newGen > genBeforeRestart + 1);
                var outcome = restoredCoord.ReconcileReconnect(1, newGen, 0, combat.CreateSnapshot());
                Assert.NotEqual(RecoveryOutcomeKind.BlockedDivergence, outcome.Kind);
                Assert.True(restoredCoord.TryReleasePause(out _));
                _ = bus;
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
        }

        [Fact]
        public void LoadedCheckpoint_WaitsForCurrentGenerationOfBothSeatsReturningInReverseOrder()
        {
            var coordinator = new ReconnectSessionCoordinator(new DualTransportSeatVerifier());
            var (_, hostHash) = DualTransportSeatVerifier.IssueLanSeatToken();
            var (firstToken, firstHash) = DualTransportSeatVerifier.IssueLanSeatToken();
            var (secondToken, secondHash) = DualTransportSeatVerifier.IssueLanSeatToken();
            coordinator.RegisterSeat(new SeatIdentity(0, TransportKind.ENet, 1, hostHash));
            coordinator.RegisterSeat(new SeatIdentity(1, TransportKind.ENet, 20, firstHash));
            coordinator.RegisterSeat(new SeatIdentity(2, TransportKind.ENet, 30, secondHash));
            var checkpoint = coordinator.CreateCheckpoint("SEED_M1", 0, 2, 1, "RoomEntry", 1, "{}");

            var restored = new ReconnectSessionCoordinator(new DualTransportSeatVerifier());
            restored.RestoreFromCheckpoint(checkpoint);
            Assert.True(restored.AuthenticateAndClaimSeat(2, TransportKind.ENet, 30, secondToken, out long secondGeneration, out _));
            Assert.False(restored.VerifyCheckpointSeat(2, secondGeneration - 1));
            Assert.True(restored.VerifyCheckpointSeat(2, secondGeneration));
            Assert.False(restored.TryReleasePause(out _));

            Assert.True(restored.AuthenticateAndClaimSeat(1, TransportKind.ENet, 20, firstToken, out long firstGeneration, out _));
            Assert.False(restored.TryReleasePause(out _));
            Assert.True(restored.VerifyCheckpointSeat(1, firstGeneration));
            Assert.True(restored.TryReleasePause(out _));
        }

        [Fact]
        public void ReDisconnectDuringRecovery_KeepsPauseEngagedAndInvalidatesPreviousGeneration()
        {
            var (coordinator, combat, _, clientToken) = M0TestHarness.CreateDualPlayerSession(TransportKind.ENet);
            Assert.True(coordinator.MarkSeatDisconnected(1, 1, "InitialDrop"));
            Assert.True(coordinator.AuthenticateAndClaimSeat(1, TransportKind.ENet, 0UL, clientToken, out long gen2, out _));
            Assert.Equal(2, gen2);

            // Drop a second time BEFORE reconciliation/release finishes
            Assert.True(coordinator.MarkSeatDisconnected(1, gen2, "DropDuringRecovery"));
            Assert.True(coordinator.IsInputPaused);

            var staleReconcile = coordinator.ReconcileReconnect(1, gen2, 0, combat.CreateSnapshot());
            Assert.Equal(RecoveryOutcomeKind.BlockedDivergence, staleReconcile.Kind);
            Assert.False(coordinator.TryReleasePause(out _));

            Assert.True(coordinator.AuthenticateAndClaimSeat(1, TransportKind.ENet, 0UL, clientToken, out long gen3, out _));
            Assert.Equal(3, gen3);
            var okReconcile = coordinator.ReconcileReconnect(1, gen3, 0, combat.CreateSnapshot());
            Assert.Equal(RecoveryOutcomeKind.ReturnedToClientForResubmit, okReconcile.Kind);
            Assert.True(coordinator.TryReleasePause(out _));
            Assert.False(coordinator.IsInputPaused);
        }

        [Fact]
        public void NonCombatAction_ShopAndReward_AreIdempotentAndRespectGenerationFence()
        {
            var (coordinator, _, _, clientToken) = M0TestHarness.CreateDualPlayerSession(TransportKind.ENet);
            int goldSpendCount = 0;

            var first = coordinator.SubmitNonCombatAction(
                seatId: 1,
                generation: 1,
                clientActionSeq: 42,
                () =>
                {
                    goldSpendCount++;
                    return new ActionSettlementRecord(
                        1, 42, 7, 0, "ShopPurchase:CARD.ADRENALINE", 150, 75, 75, 0,
                        ActionExecutionStatus.Completed, null, Array.Empty<RngCounterSnapshot>());
                });
            Assert.True(first.Accepted);
            Assert.False(first.WasDuplicate);
            Assert.Equal(1, goldSpendCount);

            // Duplicate after dropped ack returns cached settlement without spending gold again
            var dup = coordinator.SubmitNonCombatAction(
                seatId: 1,
                generation: 1,
                clientActionSeq: 42,
                () => throw new InvalidOperationException("Duplicate non-combat action must not re-execute."));
            Assert.True(dup.Accepted);
            Assert.True(dup.WasDuplicate);
            Assert.Equal(75, dup.Record!.EnergyAfter);
            Assert.Equal(1, goldSpendCount);

            // Rotate generation -> old generation seq is rejected
            coordinator.MarkSeatDisconnected(1, 1, "Drop");
            Assert.True(coordinator.AuthenticateAndClaimSeat(1, TransportKind.ENet, 0UL, clientToken, out long gen2, out _));
            Assert.True(gen2 > 1);
            var staleSeq = coordinator.SubmitNonCombatAction(
                seatId: 1,
                generation: 1,
                clientActionSeq: 43,
                () => throw new InvalidOperationException("Stale generation must not execute."));
            Assert.False(staleSeq.Accepted);
        }

        [Fact]
        public void NonCombatReservation_SettlesAcrossDisconnect_AndReplayOnlyCannotCreateAction()
        {
            var (coordinator, _, _, token) = M0TestHarness.CreateDualPlayerSession(TransportKind.ENet);
            var reservation = coordinator.SubmitNonCombatAction(1, 1, 1,
                () => new ActionSettlementRecord(1, 1, 0, 10, "MerchantPurchase", -1, 0, -1, 0,
                    ActionExecutionStatus.AcceptedPendingExecution, null, Array.Empty<RngCounterSnapshot>()));
            Assert.True(reservation.Accepted);
            Assert.True(coordinator.MarkSeatDisconnected(1, 1, "Result lost"));
            Assert.True(coordinator.CompleteNonCombatAction(reservation.Record!, completed: true));
            Assert.False(coordinator.CompleteNonCombatAction(reservation.Record!, completed: false));
            Assert.True(coordinator.AuthenticateAndClaimSeat(1, TransportKind.ENet, 0UL, token, out long nextGeneration, out _));

            var replay = coordinator.SubmitNonCombatAction(1, nextGeneration, 1,
                () => throw new InvalidOperationException("Replay must only return a prior settlement."), replayOnly: true);
            Assert.True(replay.WasDuplicate);
            Assert.Equal(ActionExecutionStatus.Completed, replay.Record!.Status);
            Assert.True(coordinator.VerifyCheckpointSeat(1, nextGeneration));
            Assert.True(coordinator.TryReleasePause(out _));
            Assert.False(coordinator.SubmitNonCombatAction(1, nextGeneration, 2,
                () => throw new InvalidOperationException("Unknown replay must not establish a reservation."), replayOnly: true).Accepted);
        }

        [Fact]
        public void ClientBookmark_RoundTripsAndFallsBackToBackupOnCorruption()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "BetterConnectionM1Bookmark_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                string bookmarkPath = Path.Combine(tempDir, "bookmark_last.json");
                var (token1, _) = DualTransportSeatVerifier.IssueLanSeatToken();
                var (token2, _) = DualTransportSeatVerifier.IssueLanSeatToken();

                SessionCheckpointStore.SaveClientBookmark(bookmarkPath, new PersistedClientSessionBookmark
                {
                    NetId = 1000,
                    Transport = TransportKind.ENet,
                    HostIp = "127.0.0.1",
                    HostPort = 33771,
                    SeatId = 1,
                    ReconnectToken = token1,
                    LastActionSeq = 2,
                    UpdatedUtc = DateTimeOffset.UtcNow
                });

                SessionCheckpointStore.SaveClientBookmark(bookmarkPath, new PersistedClientSessionBookmark
                {
                    NetId = 1000,
                    Transport = TransportKind.ENet,
                    HostIp = "127.0.0.1",
                    HostPort = 33771,
                    SeatId = 1,
                    ReconnectToken = token2,
                    LastActionSeq = 5,
                    UpdatedUtc = DateTimeOffset.UtcNow
                });

                File.WriteAllText(bookmarkPath, "corrupted-bookmark");
                var loaded = SessionCheckpointStore.LoadClientBookmark(bookmarkPath);
                Assert.True(loaded.Success);
                Assert.True(loaded.UsedBackup);
                Assert.Equal(1000UL, loaded.Value!.NetId);
                Assert.Equal(token1, loaded.Value.ReconnectToken);
                Assert.Equal(2L, loaded.Value.LastActionSeq);
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
        }

        [Fact]
        public void ReconnectBackoffPolicy_UsesExponentialScheduleCappedAt8Seconds()
        {
            var policy = new ReconnectBackoffPolicy();
            Assert.Equal(TimeSpan.FromSeconds(1), policy.NextDelay());
            Assert.Equal(TimeSpan.FromSeconds(2), policy.NextDelay());
            Assert.Equal(TimeSpan.FromSeconds(4), policy.NextDelay());
            Assert.Equal(TimeSpan.FromSeconds(8), policy.NextDelay());
            Assert.Equal(TimeSpan.FromSeconds(8), policy.NextDelay());
            policy.Reset();
            Assert.Equal(TimeSpan.FromSeconds(1), policy.NextDelay());
        }
    }
}
