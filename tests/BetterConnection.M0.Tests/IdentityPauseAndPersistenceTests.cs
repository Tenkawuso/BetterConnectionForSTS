using System;
using System.IO;
using System.Linq;
using BetterConnection.Persistence;
using BetterConnection.Session;
using BetterConnection.Transport;
using Xunit;

namespace BetterConnection.M0.Tests
{
    public sealed class IdentityPauseAndPersistenceTests
    {
        [Fact]
        public void SteamRejectsMismatchedSteamId_AndENetRejectsWrongToken()
        {
            var (_, _, steamBus, _) = M0TestHarness.CreateDualPlayerSession(TransportKind.Steam);
            steamBus.Coordinator.MarkSeatDisconnected(1, 1, "Drop");

            var wrongSteam = steamBus.ReconnectAndReconcile(1, 76561198999999999UL, null, 0);
            Assert.False(wrongSteam.Authenticated);
            Assert.True(steamBus.Coordinator.IsInputPaused);

            var (_, _, enetBus, validToken) = M0TestHarness.CreateDualPlayerSession(TransportKind.ENet);
            enetBus.Coordinator.MarkSeatDisconnected(1, 1, "Drop");

            var wrongToken = enetBus.ReconnectAndReconcile(1, 0UL, "forged-token", 0);
            Assert.False(wrongToken.Authenticated);
            Assert.True(enetBus.Coordinator.IsInputPaused);

            var ok = enetBus.ReconnectAndReconcile(1, 0UL, validToken, 0);
            Assert.True(ok.Authenticated);
            Assert.True(ok.PauseReleased);
        }

        [Fact]
        public void PauseBarrierRemainsEngagedUntilAllDisconnectedSeatsVerifyInAnyOrder()
        {
            var verifier = new DualTransportSeatVerifier();
            var coordinator = new ReconnectSessionCoordinator(verifier);
            coordinator.RegisterSeat(new SeatIdentity(0, TransportKind.Steam, M0TestHarness.HostSteamId, null));
            coordinator.RegisterSeat(new SeatIdentity(1, TransportKind.Steam, M0TestHarness.ClientSteamId, null));
            coordinator.RegisterSeat(new SeatIdentity(2, TransportKind.Steam, 76561198000000003UL, null));

            var combat = M0TestHarness.CreateBaselineCombat();
            combat.AddSeat(2, 3, 3, new[] { new SimCardInstance(301, "CARD.STRIKE_RED", 1, false, false, 0, 0, false) });
            var snap = combat.CreateSnapshot();

            coordinator.MarkSeatDisconnected(1, 1, "Drop1");
            coordinator.MarkSeatDisconnected(2, 1, "Drop2");
            Assert.True(coordinator.IsInputPaused);

            // Seat 2 returns BEFORE seat 1
            Assert.True(coordinator.AuthenticateAndClaimSeat(2, TransportKind.Steam, 76561198000000003UL, null, out long gen2, out _));
            var rec2 = coordinator.ReconcileReconnect(2, gen2, 0, snap);
            Assert.Equal(RecoveryOutcomeKind.ReturnedToClientForResubmit, rec2.Kind);
            Assert.False(coordinator.TryReleasePause(out _));
            Assert.True(coordinator.IsInputPaused);

            // Seat 1 returns second -> pause releases only now
            Assert.True(coordinator.AuthenticateAndClaimSeat(1, TransportKind.Steam, M0TestHarness.ClientSteamId, null, out long gen1, out _));
            var rec1 = coordinator.ReconcileReconnect(1, gen1, 0, snap);
            Assert.Equal(RecoveryOutcomeKind.ReturnedToClientForResubmit, rec1.Kind);
            Assert.True(coordinator.TryReleasePause(out _));
            Assert.False(coordinator.IsInputPaused);
        }

        [Fact]
        public void DivergentPendingChoiceSnapshot_BlocksReleaseInsteadOfSilentRollback()
        {
            var (coordinator, combat, bus, clientToken) = M0TestHarness.CreateDualPlayerSession(TransportKind.ENet);
            bus.DropNextHostToClientAck = true;
            bus.SendPlayCard(1, 1, 1, 201);

            Assert.True(coordinator.AuthenticateAndClaimSeat(1, TransportKind.ENet, 0UL, clientToken, out long newGen, out _));

            // Strip pending choices from snapshot to simulate missing choice capture
            var original = combat.CreateSnapshot();
            var brokenSnapshot = new CombatSnapshot(
                original.CombatId,
                original.TurnNumber,
                original.Seats,
                original.RngStreams,
                pendingChoices: System.Array.Empty<PendingChoiceSnapshot>(),
                original.ActionRecords);

            var outcome = coordinator.ReconcileReconnect(1, newGen, 1, brokenSnapshot);
            Assert.Equal(RecoveryOutcomeKind.BlockedDivergence, outcome.Kind);
            Assert.False(coordinator.TryReleasePause(out _));
            Assert.True(coordinator.IsInputPaused);
        }

        [Fact]
        public void AtomicPersistence_RoundTripsCombatCheckpointAndFallsBackToBackupOnCorruption()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "BetterConnectionM0Tests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                string checkpointPath = Path.Combine(tempDir, "combat_checkpoint.json");
                string credPath = Path.Combine(tempDir, "lan_seat.json");

                var (rawToken, _) = DualTransportSeatVerifier.IssueLanSeatToken();
                SessionCheckpointStore.SaveLanCredential(credPath, new PersistedLanSeatCredential
                {
                    HostFingerprint = "local-m0-host",
                    SeatId = 1,
                    RawToken = rawToken,
                    IssuedUtc = DateTimeOffset.UtcNow
                });
                var loadedCred = SessionCheckpointStore.LoadLanCredential(credPath);
                Assert.True(loadedCred.Success);
                Assert.Equal(rawToken, loadedCred.Value!.RawToken);

                var combat = M0TestHarness.CreateBaselineCombat();
                combat.ExecutePlayCard(1, 1, 201);
                var snap1 = combat.CreateSnapshot();
                SessionCheckpointStore.SaveCombatCheckpoint(checkpointPath, snap1);

                // Second write creates .bak from snap1, then writes snap2
                combat.ResolvePendingChoice(snap1.PendingChoices.Single(), new uint[] { 203 });
                var snap2 = combat.CreateSnapshot();
                SessionCheckpointStore.SaveCombatCheckpoint(checkpointPath, snap2);

                var loadedPrimary = SessionCheckpointStore.LoadCombatCheckpoint(checkpointPath);
                Assert.True(loadedPrimary.Success);
                Assert.False(loadedPrimary.UsedBackup);
                Assert.Equal(2, loadedPrimary.Value!.Seats.First(s => s.SeatId == 1).CurrentEnergy);

                // Corrupt primary file -> must detect checksum failure and fall back to valid .bak (snap1)
                File.WriteAllText(checkpointPath, "{corrupted-json");
                var fallback = SessionCheckpointStore.LoadCombatCheckpoint(checkpointPath);
                Assert.True(fallback.Success);
                Assert.True(fallback.UsedBackup);
                Assert.Single(fallback.Value!.PendingChoices);
                Assert.Equal(201u, fallback.Value.PendingChoices[0].SourceCardCombatId);
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
        }
    }
}
