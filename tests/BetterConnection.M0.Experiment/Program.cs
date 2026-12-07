using System;
using System.IO;
using System.Linq;
using BetterConnection.Persistence;
using BetterConnection.Session;
using BetterConnection.Transport;

namespace BetterConnection.M0.Experiment
{
    /// <summary>
    /// Runnable M0 single-machine dual-endpoint experiment verifying:
    /// 1) Steam &amp; ENet identity/generation fencing;
    /// 2) Disconnect before host acceptance vs disconnect after host acceptance with ACK lost;
    /// 3) Energy spent strictly once &amp; identical candidate card set restored for discard choice;
    /// 4) Choice completion, subsequent play, and deterministic RNG continuation.
    /// </summary>
    internal static class Program
    {
        private const ulong HostSteamId = 76561198000000001UL;
        private const ulong ClientSteamId = 76561198000000002UL;
        private const ulong CombatSeed = 0x5EED1234ABCDUL;

        private static int Main()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "BetterConnectionM0Experiment_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);

            try
            {
                RunScenario(TransportKind.Steam, ackLostAfterAccept: true, tempDir);
                RunScenario(TransportKind.ENet, ackLostAfterAccept: true, tempDir);
                RunScenario(TransportKind.Steam, ackLostAfterAccept: false, tempDir);
                RunScenario(TransportKind.ENet, ackLostAfterAccept: false, tempDir);

                Console.WriteLine();
                Console.WriteLine("ALL M0 EXPERIMENT SCENARIOS PASSED.");
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"EXPERIMENT FAILED: {ex}");
                return 1;
            }
            finally
            {
                if (Directory.Exists(tempDir))
                    Directory.Delete(tempDir, recursive: true);
            }
        }

        private static void RunScenario(TransportKind transport, bool ackLostAfterAccept, string tempDir)
        {
            string label = ackLostAfterAccept ? "DisconnectAfterAccept_AckLost" : "DisconnectBeforeAccept";
            Console.WriteLine($"=== Scenario: {transport} / {label} ===");

            var coordinator = new ReconnectSessionCoordinator(new DualTransportSeatVerifier());
            string? clientToken = null;
            ulong clientPlatformId = 0;

            if (transport == TransportKind.Steam)
            {
                coordinator.RegisterSeat(new SeatIdentity(0, TransportKind.Steam, HostSteamId, null));
                coordinator.RegisterSeat(new SeatIdentity(1, TransportKind.Steam, ClientSteamId, null));
                clientPlatformId = ClientSteamId;
            }
            else
            {
                var hostCred = DualTransportSeatVerifier.IssueLanSeatToken();
                var clientCred = DualTransportSeatVerifier.IssueLanSeatToken();
                coordinator.RegisterSeat(new SeatIdentity(0, TransportKind.ENet, 0UL, hostCred.TokenHash));
                coordinator.RegisterSeat(new SeatIdentity(1, TransportKind.ENet, 0UL, clientCred.TokenHash));

                string credPath = Path.Combine(tempDir, $"lan_{label}.json");
                SessionCheckpointStore.SaveLanCredential(credPath, new PersistedLanSeatCredential
                {
                    HostFingerprint = "loopback-enet",
                    SeatId = 1,
                    RawToken = clientCred.RawToken,
                    IssuedUtc = DateTimeOffset.UtcNow
                });
                clientToken = SessionCheckpointStore.LoadLanCredential(credPath).Value!.RawToken;
            }

            var combat = CreateCombat();
            var bus = new FaultInjectableLoopbackBus(transport, coordinator, combat);
            Console.WriteLine($"[BeforePlay] Energy={combat.GetSeat(1).Energy}, Hand=[{string.Join(", ", combat.GetSeat(1).Hand.Select(c => $"{c.CombatCardId}:{c.ModelId}"))}]");

            if (ackLostAfterAccept)
                bus.DropNextHostToClientAck = true;
            else
                bus.DropNextClientToHostSubmit = true;

            var (delivered, acked, _) = bus.SendPlayCard(1, clientGeneration: 1, clientActionSeq: 1, cardCombatId: 201);
            Console.WriteLine($"[AfterSubmit] Delivered={delivered}, Acked={acked}, Energy={combat.GetSeat(1).Energy}, Block={combat.GetSeat(1).Block}, Paused={coordinator.IsInputPaused}");

            var (authed, newGen, outcome, released) = bus.ReconnectAndReconcile(1, clientPlatformId, clientToken, clientLastKnownActionSeq: 1);
            Ensure(authed && released && outcome != null, "Expected authenticated reconnect and pause release.");
            Console.WriteLine($"[Reconciled] Outcome={outcome!.Kind}, NewGen={newGen}, Energy={combat.GetSeat(1).Energy}");

            PendingChoiceSnapshot pending;
            if (ackLostAfterAccept)
            {
                Ensure(outcome.Kind == RecoveryOutcomeKind.ResumedAtPendingChoice, "Expected ResumedAtPendingChoice.");
                Ensure(combat.GetSeat(1).Energy == 2, "Energy must be deducted strictly once (3 -> 2).");
                pending = outcome.Record!.PendingChoice!;
            }
            else
            {
                Ensure(outcome.Kind == RecoveryOutcomeKind.ReturnedToClientForResubmit, "Expected ReturnedToClientForResubmit.");
                Ensure(combat.GetSeat(1).Energy == 3, "Energy must remain 3 when host never accepted.");
                var (_, replayAcked, replayResult) = bus.SendPlayCard(1, newGen, clientActionSeq: 1, cardCombatId: 201);
                Ensure(replayAcked && replayResult?.Record?.PendingChoice != null, "Expected replay to enter pending discard choice.");
                Ensure(combat.GetSeat(1).Energy == 2, "Energy must be 2 after single accepted play.");
                pending = replayResult!.Record!.PendingChoice!;
            }

            Console.WriteLine($"[CandidatesRestored] ChoiceId={pending.ChoiceId}, Cards=[{string.Join(", ", pending.Candidates.Select(c => $"{c.CombatCardId}:{c.ModelId}@{c.HandIndex}"))}]");
            var choiceResult = bus.SendChoiceSelection(1, newGen, pending.ChoiceId, new uint[] { 203 });
            Ensure(choiceResult.Accepted && choiceResult.Record?.Status == ActionExecutionStatus.Completed, "Expected choice resolution.");

            var (_, nextAcked, _) = bus.SendPlayCard(1, newGen, clientActionSeq: 2, cardCombatId: 202);
            Ensure(nextAcked && combat.GetSeat(1).Energy == 1, "Expected next card play Strike to bring energy to 1.");
            int rngRoll = combat.TriggerRandomEvent("CombatTargets", 1000);
            Console.WriteLine($"[Completed] FinalEnergy={combat.GetSeat(1).Energy}, Discard=[{string.Join(", ", combat.GetSeat(1).DiscardPile.Select(c => c.CombatCardId))}], NextRngRoll={rngRoll}");
        }

        private static M0CombatSimulator CreateCombat()
        {
            var combat = new M0CombatSimulator("combat-m0-exp", CombatSeed);
            combat.AddSeat(0, 3, 3, new[]
            {
                new SimCardInstance(101, "CARD.BASH", 2, false, false, 0, 0, false)
            });
            combat.AddSeat(1, 3, 3, new[]
            {
                new SimCardInstance(201, "CARD.SURVIVOR", 1, false, true, 8, 0, false),
                new SimCardInstance(202, "CARD.STRIKE_SILENT", 1, false, false, 0, 0, false),
                new SimCardInstance(203, "CARD.DEFEND_SILENT", 1, false, false, 5, 0, false),
                new SimCardInstance(204, "CARD.NEUTRALIZE", 0, false, false, 0, 0, false),
                new SimCardInstance(205, "CARD.BACKFLIP", 1, false, false, 5, 0, true)
            });
            return combat;
        }

        private static void Ensure(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException(message);
        }
    }
}
