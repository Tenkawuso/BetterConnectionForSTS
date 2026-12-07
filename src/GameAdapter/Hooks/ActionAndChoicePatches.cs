using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using BetterConnection.GameAdapter.Diagnostics;
using BetterConnection.Session;
using HarmonyLib;
using MegaCrit.Sts2.Core.CardSelection;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Actions;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Game;
using MegaCrit.Sts2.Core.Nodes.Cards.Holders;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;
using MegaCrit.Sts2.Core.Runs;

namespace BetterConnection.GameAdapter.Hooks
{
    /// <summary>
    /// Single-owner M0 hooks for ActionQueueSynchronizer, PlayCardAction, CardModel.SpendResources,
    /// CardSelectCmd.FromHand, and PlayerChoiceSynchronizer.
    /// Enforces action ledger idempotency and captures exact pending card-choice state.
    /// </summary>
    internal static class ActionAndChoicePatches
    {
        private static readonly ConcurrentDictionary<ulong, PendingChoiceSnapshot> PendingTemplatesByNetId =
            new ConcurrentDictionary<ulong, PendingChoiceSnapshot>();

        public static PendingChoiceSnapshot? LastObservedPendingChoice { get; private set; }

        [HarmonyPatch(typeof(ActionQueueSynchronizer), nameof(ActionQueueSynchronizer.RequestEnqueue))]
        private static class RequestEnqueuePatch
        {
            private static bool Prefix(ActionQueueSynchronizer __instance, GameAction action)
            {
                if (RunManager.Instance?.NetService is NetHostGameService hostService &&
                    action.OwnerId == hostService.NetId &&
                    action.ActionType == GameActionType.CombatPlayPhaseOnly)
                {
                    if (M0LiveCoordinator.ShouldBlockHostCombatInput(out string reason))
                    {
                        M0LiveDiagnostics.WriteLine($"Host.CombatActionBlocked action={action.GetType().Name} reason={reason}");
                        return false;
                    }

                    if (__instance.CombatState == ActionSynchronizerCombatState.NotPlayPhase)
                    {
                        M0LiveDiagnostics.WriteLine(
                            $"Host.CombatActionDeferred action={action.GetType().Name} actionState={__instance.CombatState} " +
                            $"playerActionsDisabled={CombatManager.Instance?.PlayerActionsDisabled}");
                    }
                }

                return M0LiveCoordinator.TryRegisterClientActionEnvelope(__instance, action);
            }
        }

        [HarmonyPatch(typeof(CombatManager), nameof(CombatManager.Unpause))]
        private static class CombatManagerUnpauseGuardPatch
        {
            private static bool Prefix() => !M0LiveCoordinator.ShouldKeepCombatPausedForBarrier();
        }

        [HarmonyPatch(typeof(CombatManager), "OnEndedTurnLocally")]
        private static class HostEndTurnInputGuardPatch
        {
            private static bool Prefix()
            {
                if (RunManager.Instance?.NetService is NetHostGameService &&
                    M0LiveCoordinator.ShouldBlockHostCombatInput(out string reason))
                {
                    M0LiveDiagnostics.WriteLine($"Host.CombatEndTurnBlocked reason={reason}");
                    return false;
                }

                return true;
            }
        }

        [HarmonyPatch(typeof(NPlayerHand), "AreCardActionsAllowed")]
        private static class HostHandInputGuardPatch
        {
            private static void Postfix(ref bool __result)
            {
                if (__result &&
                    RunManager.Instance?.NetService is NetHostGameService &&
                    M0LiveCoordinator.ShouldBlockHostCombatInput(out _))
                {
                    __result = false;
                }
            }
        }

        [HarmonyPatch(typeof(NPlayerHand), "OnHolderPressed")]
        private static class HostCardClickDiagnosticsPatch
        {
            private static void Prefix(NPlayerHand __instance, NCardHolder holder)
            {
                if (RunManager.Instance?.NetService is not NetHostGameService hostService ||
                    holder.CardNode == null ||
                    __instance.CurrentMode != NPlayerHand.Mode.Play ||
                    CombatManager.Instance is not { IsInProgress: true } combatManager)
                {
                    return;
                }

                if (M0LiveCoordinator.ShouldBlockHostCombatInput(out string reason))
                {
                    M0LiveDiagnostics.WriteLine($"Host.CardClickBlocked reason={reason}");
                    return;
                }

                bool peeking = __instance.PeekButton?.IsPeeking ?? false;
                int screenCount = NOverlayStack.Instance?.ScreenCount ?? 0;
                bool extraTurnBlocked = combatManager.PlayersTakingExtraTurn.Count > 0 &&
                    RunManager.Instance.DebugOnlyGetState()?.GetPlayer(hostService.NetId) is { } me &&
                    !Enumerable.Contains(combatManager.PlayersTakingExtraTurn, me);
                if (peeking || screenCount > 0 || __instance.InCardPlay || combatManager.PlayerActionsDisabled || extraTurnBlocked)
                {
                    M0LiveDiagnostics.WriteLine(
                        $"Host.CardClickBlocked peeking={peeking} overlays={screenCount} inCardPlay={__instance.InCardPlay} " +
                        $"actionsDisabled={combatManager.PlayerActionsDisabled} extraTurnBlocked={extraTurnBlocked} " +
                        $"combatPaused={combatManager.IsPaused} execPaused={RunManager.Instance.ActionExecutor?.IsPaused}");
                }
            }
        }

        [HarmonyPatch(typeof(ActionQueueSet), nameof(ActionQueueSet.EnqueueWithoutSynchronizing))]
        private static class HostEnqueueOutcomeDiagnosticsPatch
        {
            private static void Postfix(ActionQueueSet __instance, GameAction gameAction)
            {
                if (gameAction is PlayCardAction &&
                    gameAction.State == GameActionState.Canceled &&
                    RunManager.Instance?.NetService is NetHostGameService hostService &&
                    gameAction.OwnerId == hostService.NetId)
                {
                    M0LiveDiagnostics.WriteLine(
                        $"Host.PlayCardCanceledOnEnqueue card={gameAction.GetType().Name} " +
                        $"{M0LiveCoordinator.DescribeHostQueueState(__instance, hostService.NetId)}");
                }
            }
        }

        [HarmonyPatch(typeof(ActionQueueSynchronizer), "HandleRequestEnqueueActionMessage")]
        private static class HandleRequestEnqueuePatch
        {
            private static bool Prefix(RequestEnqueueActionMessage message, ulong senderId)
            {
                if (RunManager.Instance?.NetService is not NetHostGameService hostService)
                {
                    return true;
                }

                return M0LiveCoordinator.ShouldAcceptHostRemoteAction(senderId, message.action, hostService);
            }

            private static void Finalizer() => M0LiveCoordinator.ClearM3CombatRequest();
        }

        [HarmonyPatch(typeof(ActionQueueSynchronizer), "EnqueueAction")]
        private static class EnqueueActionPatch
        {
            private static void Postfix(GameAction action, ulong actionOwnerId)
            {
                if (RunManager.Instance?.NetService is NetHostGameService hostService && actionOwnerId != hostService.NetId)
                {
                    M0LiveCoordinator.OnHostRemoteActionEnqueued(actionOwnerId, action);
                }
            }
        }

        [HarmonyPatch(typeof(PlayCardAction), "ExecuteAction")]
        private static class PlayCardExecutePatch
        {
            private static void Prefix(PlayCardAction __instance, out int __state)
            {
                __state = __instance.Player.PlayerCombatState?.Energy ?? -1;
                uint combatCardId = __instance.NetCombatCard.CombatCardIndex;
                M0LiveDiagnostics.WriteLine(
                    $"PlayCardAction.Start actionId={__instance.Id} netId={__instance.OwnerId} " +
                    $"card={__instance.CardModelId} combatCardId={combatCardId} energyBefore={__state}");
                M0LiveDiagnostics.LogCombatSnapshot($"PlayCard.Start.{__instance.CardModelId.Entry}", __instance.OwnerId);
            }

            private static void Postfix(PlayCardAction __instance, int __state, ref Task __result)
            {
                __result = ObserveCompletion(__instance, __state, __result);
            }

            private static async Task ObserveCompletion(PlayCardAction action, int energyBefore, Task inner)
            {
                try
                {
                    await inner;
                }
                finally
                {
                    int energyAfter = action.Player.PlayerCombatState?.Energy ?? -1;
                    M0LiveDiagnostics.WriteLine(
                        $"PlayCardAction.Finish actionId={action.Id} state={action.State} " +
                        $"energyBefore={energyBefore} energyAfter={energyAfter}");
                    M0LiveDiagnostics.LogCombatSnapshot($"PlayCard.Finish.{action.CardModelId.Entry}", action.OwnerId);
                }
            }
        }

        [HarmonyPatch(typeof(CardModel), nameof(CardModel.SpendResources))]
        private static class SpendResourcesPatch
        {
            private static void Postfix(CardModel __instance, ref Task<(int, int)> __result)
            {
                __result = ObserveSpend(__instance, __result);
            }

            private static async Task<(int, int)> ObserveSpend(CardModel card, Task<(int, int)> inner)
            {
                var spent = await inner;
                int remaining = card.Owner?.PlayerCombatState?.Energy ?? -1;
                M0LiveCoordinator.OnHostSpendResourcesCompleted(card, spent.Item1, remaining);
                M0LiveDiagnostics.LogCombatSnapshot($"AfterSpend.{card.Id.Entry}", card.Owner?.NetId ?? 0);
                return spent;
            }
        }

        [HarmonyPatch(typeof(CardSelectCmd), nameof(CardSelectCmd.FromHand))]
        private static class CardSelectFromHandPatch
        {
            private static void Prefix(
                Player player,
                CardSelectorPrefs prefs,
                Func<CardModel, bool>? filter,
                AbstractModel? source)
            {
                var candidates = CombatStateSnapshotMapper.CaptureHandCandidates(player, filter);
                PendingChoiceSnapshot snapshot = CombatStateSnapshotMapper.CreatePendingHandChoice(
                    0,
                    0,
                    0,
                    "HandSelection",
                    source,
                    prefs,
                    candidates);

                PendingTemplatesByNetId[player.NetId] = snapshot;
                LastObservedPendingChoice = snapshot;

                M0LiveDiagnostics.WriteLine(
                    $"CardSelectCmd.FromHand.Start netId={player.NetId} source={source?.Id} " +
                    $"min={prefs.MinSelect} max={prefs.MaxSelect} candidates={candidates.Count}");
                M0LiveDiagnostics.LogCombatSnapshot($"AwaitHandChoice.{source?.Id?.Entry ?? "hand"}", player.NetId);
            }

            private static void Postfix(Player player, ref Task<IEnumerable<CardModel>> __result)
            {
                __result = ObserveSelection(player, __result);
            }

            private static async Task<IEnumerable<CardModel>> ObserveSelection(
                Player player,
                Task<IEnumerable<CardModel>> inner)
            {
                var chosen = await inner;
                M0LiveCoordinator.OnCardChoiceResolved(player);
                PendingTemplatesByNetId.TryRemove(player.NetId, out _);
                M0LiveDiagnostics.WriteLine($"CardSelectCmd.FromHand.Completed netId={player.NetId}");
                return chosen;
            }
        }

        [HarmonyPatch(typeof(PlayerChoiceSynchronizer), nameof(PlayerChoiceSynchronizer.WaitForRemoteChoice))]
        private static class WaitForRemoteChoicePatch
        {
            private static void Prefix(Player player, uint choiceId)
            {
                if (PendingTemplatesByNetId.TryGetValue(player.NetId, out var template))
                {
                    var bound = new PendingChoiceSnapshot(
                        choiceId,
                        template.ActionSeq,
                        1,
                        template.ChoiceKind,
                        template.SourceCardCombatId,
                        template.SourceModelId,
                        template.MinSelect,
                        template.MaxSelect,
                        template.RequireManualConfirmation,
                        template.Candidates);

                    LastObservedPendingChoice = bound;
                    M0LiveCoordinator.OnCardChoiceObserved(player, choiceId, bound);
                }
            }
        }
    }
}
