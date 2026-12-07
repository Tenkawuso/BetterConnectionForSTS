using System.Linq;
using BetterConnection.Session;
using Xunit;

namespace BetterConnection.M0.Tests
{
    public sealed class M0DisconnectCardChoiceTests
    {
        [Theory]
        [InlineData(TransportKind.Steam)]
        [InlineData(TransportKind.ENet)]
        public void DisconnectAfterHostAcceptAckLost_DeductsEnergyOnce_RestoresSameCandidateCards_AndCompletesNextPlay(TransportKind transport)
        {
            var (coordinator, combat, bus, clientLanToken) = M0TestHarness.CreateDualPlayerSession(transport);
            ulong clientPlatformId = transport == TransportKind.Steam ? M0TestHarness.ClientSteamId : 0UL;

            // Baseline reference run for RNG parity check
            var baseline = M0TestHarness.CreateBaselineCombat();
            var basePlay = baseline.ExecutePlayCard(1, 1, 201);
            baseline.ResolvePendingChoice(basePlay.PendingChoice!, new uint[] { 203 });
            baseline.ExecutePlayCard(1, 2, 202);
            int expectedNextRng = baseline.TriggerRandomEvent("CombatTargets", 1000);

            // Step 1: Before play
            Assert.Equal(3, combat.GetSeat(1).Energy);
            Assert.Equal(5, combat.GetSeat(1).Hand.Count);

            // Step 2: Client submits Survivor (card 201), host accepts & deducts energy, but ACK to client is dropped
            bus.DropNextHostToClientAck = true;
            var (delivered, acked, hostSubmitResult) = bus.SendPlayCard(1, clientGeneration: 1, clientActionSeq: 1, cardCombatId: 201);

            Assert.True(delivered);
            Assert.False(acked);
            Assert.NotNull(hostSubmitResult);
            Assert.True(hostSubmitResult!.Accepted);
            Assert.Equal(ActionExecutionStatus.AwaitingPlayerChoice, hostSubmitResult.Record!.Status);
            Assert.Equal(2, combat.GetSeat(1).Energy); // Deducted exactly once (3 -> 2)
            Assert.Equal(8, combat.GetSeat(1).Block);
            Assert.Single(combat.GetSeat(1).PlayPile); // Survivor currently in PlayPile awaiting choice
            Assert.True(coordinator.IsInputPaused);

            // Stale connection generation packet must be ignored and MUST NOT re-deduct energy
            var staleRetry = bus.SendPlayCard(1, clientGeneration: 1, clientActionSeq: 1, cardCombatId: 201);
            Assert.False(staleRetry.HostResult!.Accepted);
            Assert.Equal(2, combat.GetSeat(1).Energy);

            // Step 3: Client reconnects and reconciles
            var (authed, newGen, outcome, released) = bus.ReconnectAndReconcile(
                1,
                clientPlatformId,
                clientLanToken,
                clientLastKnownActionSeq: 1);

            Assert.True(authed);
            Assert.Equal(2, newGen);
            Assert.True(released);
            Assert.False(coordinator.IsInputPaused);
            Assert.NotNull(outcome);
            Assert.Equal(RecoveryOutcomeKind.ResumedAtPendingChoice, outcome!.Kind);
            Assert.NotNull(outcome.Record?.PendingChoice);

            // Verify restored candidate cards match exact hand order/IDs/costs before disconnect
            var restoredChoice = outcome.Record!.PendingChoice!;
            Assert.Equal(new uint[] { 202, 203, 204, 205 }, restoredChoice.Candidates.Select(c => c.CombatCardId).ToArray());
            Assert.Equal(new[] { "CARD.STRIKE_SILENT", "CARD.DEFEND_SILENT", "CARD.NEUTRALIZE", "CARD.BACKFLIP" },
                restoredChoice.Candidates.Select(c => c.ModelId).ToArray());
            Assert.Equal(2, outcome.VerifiedSnapshot!.Seats.First(s => s.SeatId == 1).CurrentEnergy);

            // Step 4: Even if client foolishly retries seq=1 on new generation, ledger returns cached settlement without spending energy
            var dupRetry = bus.SendPlayCard(1, newGen, clientActionSeq: 1, cardCombatId: 201);
            Assert.True(dupRetry.HostResult!.Accepted);
            Assert.True(dupRetry.HostResult.WasDuplicate);
            Assert.Equal(2, combat.GetSeat(1).Energy);

            // Step 5: Client resolves the restored discard choice (discard Defend 203)
            var choiceResult = bus.SendChoiceSelection(1, newGen, restoredChoice.ChoiceId, new uint[] { 203 });
            Assert.True(choiceResult.Accepted);
            Assert.Equal(ActionExecutionStatus.Completed, choiceResult.Record!.Status);
            Assert.Equal(2, combat.GetSeat(1).Energy); // Energy remains 2!
            Assert.Empty(combat.GetSeat(1).PlayPile);
            Assert.Equal(new uint[] { 203, 201 }, combat.GetSeat(1).DiscardPile.Select(c => c.CombatCardId).ToArray());

            // Duplicate completion of same choiceId must be rejected
            var dupChoice = bus.SendChoiceSelection(1, newGen, restoredChoice.ChoiceId, new uint[] { 202 });
            Assert.False(dupChoice.Accepted);

            // Step 6: Complete next play (Strike 202) and verify RNG parity
            var (_, nextAcked, nextPlay) = bus.SendPlayCard(1, newGen, clientActionSeq: 2, cardCombatId: 202);
            Assert.True(nextAcked);
            Assert.Equal(1, combat.GetSeat(1).Energy);
            Assert.Equal(expectedNextRng, combat.TriggerRandomEvent("CombatTargets", 1000));
        }

        [Theory]
        [InlineData(TransportKind.Steam)]
        [InlineData(TransportKind.ENet)]
        public void DisconnectBeforeHostAccept_DoesNotDeductEnergy_ReturnsActionToClient_AndAllowsCleanResubmit(TransportKind transport)
        {
            var (coordinator, combat, bus, clientLanToken) = M0TestHarness.CreateDualPlayerSession(transport);
            ulong clientPlatformId = transport == TransportKind.Steam ? M0TestHarness.ClientSteamId : 0UL;

            // Drop client->host submit BEFORE host sees it
            bus.DropNextClientToHostSubmit = true;
            var (delivered, acked, hostResult) = bus.SendPlayCard(1, clientGeneration: 1, clientActionSeq: 1, cardCombatId: 201);

            Assert.False(delivered);
            Assert.False(acked);
            Assert.Null(hostResult);
            Assert.Equal(3, combat.GetSeat(1).Energy); // Energy untouched!
            Assert.Equal(5, combat.GetSeat(1).Hand.Count);
            Assert.True(coordinator.IsInputPaused);

            // Reconnect & reconcile: host reports action was never accepted -> return to client for resubmit
            var (authed, newGen, outcome, released) = bus.ReconnectAndReconcile(
                1,
                clientPlatformId,
                clientLanToken,
                clientLastKnownActionSeq: 1);

            Assert.True(authed);
            Assert.True(released);
            Assert.Equal(RecoveryOutcomeKind.ReturnedToClientForResubmit, outcome!.Kind);
            Assert.Equal(3, combat.GetSeat(1).Energy);

            // Client re-submits Survivor -> deducted once (3 -> 2), enters discard selection
            var (_, submitAcked, replayResult) = bus.SendPlayCard(1, newGen, clientActionSeq: 1, cardCombatId: 201);
            Assert.True(submitAcked);
            Assert.False(replayResult!.WasDuplicate);
            Assert.Equal(2, combat.GetSeat(1).Energy);
            Assert.Equal(ActionExecutionStatus.AwaitingPlayerChoice, replayResult.Record!.Status);

            var choiceRes = bus.SendChoiceSelection(1, newGen, replayResult.Record.PendingChoice!.ChoiceId, new uint[] { 203 });
            Assert.True(choiceRes.Accepted);
            Assert.Equal(2, combat.GetSeat(1).Energy);
        }
    }
}
