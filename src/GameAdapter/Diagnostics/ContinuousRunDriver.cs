using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using BetterConnection.GameAdapter.Hydration;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Cards.Holders;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.Events;
using MegaCrit.Sts2.Core.Nodes.GodotExtensions;
using MegaCrit.Sts2.Core.Nodes.Rewards;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Nodes.Relics;
using MegaCrit.Sts2.Core.Nodes.Screens;
using MegaCrit.Sts2.Core.Nodes.Screens.CardSelection;
using MegaCrit.Sts2.Core.Nodes.Screens.GameOverScreen;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;
using MegaCrit.Sts2.Core.Nodes.Screens.TreasureRoomRelic;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;

namespace BetterConnection.GameAdapter.Diagnostics;

/// <summary>
/// Drives one real local multiplayer step (combat card play / end turn, rewards, card/relic selection,
/// events, rest site, treasure chest, shop, victory, and reachable map-edge voting) without debug room jumps.
/// Used by M3 B2 endurance tests and B3 continuous full-run verification.
/// </summary>
internal static class ContinuousRunDriver
{
    private static readonly FieldInfo? RewardButtonsField =
        AccessTools.Field(typeof(NRewardsScreen), "_rewardButtons");

    private static readonly FieldInfo? RewardsProceedButtonField =
        AccessTools.Field(typeof(NRewardsScreen), "_proceedButton");

    private static readonly FieldInfo? CardRewardOptionsField =
        AccessTools.Field(typeof(NCardRewardSelectionScreen), "_options");

    private static readonly FieldInfo? RelicRowField =
        AccessTools.Field(typeof(NChooseARelicSelection), "_relicRow");

    private static readonly FieldInfo? TreasureChestButtonField =
        AccessTools.Field(typeof(NTreasureRoom), "_chestButton");

    private static readonly FieldInfo? TreasureRelicsOpenField =
        AccessTools.Field(typeof(NTreasureRoom), "_isRelicCollectionOpen");

    private static readonly FieldInfo? TreasureRelicCollectionField =
        AccessTools.Field(typeof(NTreasureRoom), "_relicCollection");

    private static readonly FieldInfo? CardRewardNoSelectTimeField =
        AccessTools.Field(typeof(NCardRewardSelectionScreen), "_noSelectionTimeMsec");

    private static readonly PropertyInfo? PlayersReadyToEndTurnProp =
        AccessTools.Property(typeof(CombatManager).Assembly.GetType("MegaCrit.Sts2.Core.Combat.CombatTurnState")!, "PlayersReadyToEndTurn");

    private static readonly FieldInfo? CombatTurnStateField =
        AccessTools.Field(typeof(CombatManager), "_turnState");

    private static ulong _lastStepTicksMsec;
    private static CombatRoom? _rewardsProceedRoom;

    public static void DumpProgress()
    {
        var rm = RunManager.Instance;
        var runState = rm?.DebugOnlyGetState();
        var cm = CombatManager.Instance;
        var combatState = cm?.DebugOnlyGetState();
        var me = LocalContext.GetMe(runState);

        string coord = runState?.CurrentMapCoord is { } c ? $"({c.col},{c.row})" : "none";
        string roomType = runState?.CurrentRoom?.GetType().Name ?? "none";
        IOverlayScreen? overlay = NOverlayStack.Instance?.Peek();
        string overlayType = overlay?.GetType().Name ?? "none";
        bool inCombat = cm?.IsInProgress ?? false;
        string side = combatState?.CurrentSide.ToString() ?? "none";
        int round = combatState?.RoundNumber ?? 0;
        int hp = me?.Creature?.CurrentHp ?? -1;
        int energy = me?.PlayerCombatState?.Energy ?? -1;
        bool endedTurn = IsPlayerReadyToEndTurn(cm, me);
        var mapScreen = NMapScreen.Instance;
        bool mapOpen = mapScreen?.IsOpen ?? false;
        bool mapTravel = mapScreen?.IsTravelEnabled ?? false;
        bool gameOver = rm?.IsGameOver ?? false;

        M0LiveDiagnostics.WriteLine(
            $"Run.Progress act={runState?.CurrentActIndex ?? -1} totalFloor={runState?.TotalFloor ?? -1} " +
            $"actFloor={runState?.ActFloor ?? -1} coord={coord} room={roomType} overlay={overlayType} " +
            $"inCombat={inCombat} side={side} round={round} hp={hp} e={energy} endTurn={endedTurn} " +
            $"mapOpen={mapOpen} mapTravel={mapTravel} gameOver={gameOver} actionState={rm?.ActionQueueSynchronizer?.CombatState}");
    }

    public static void VoteNextReachableMapPoint()
    {
        var rm = RunManager.Instance;
        var runState = rm?.DebugOnlyGetState();
        if (runState?.Map == null || rm?.MapSelectionSynchronizer == null)
        {
            M0LiveDiagnostics.WriteLine("Control.MapNextSkipped noMap");
            return;
        }

        if (NMapScreen.Instance is { IsTravelEnabled: false })
        {
            M0LiveDiagnostics.WriteLine("Control.MapNextSkipped travelDisabled");
            return;
        }

        if (!CanLeaveAfterRewards(rm, runState))
        {
            M0LiveDiagnostics.WriteLine("Control.MapNextSkipped rewardsPending");
            return;
        }

        var me = LocalContext.GetMe(runState);
        if (me != null && rm.MapSelectionSynchronizer.GetVote(me) != null)
        {
            return;
        }

        MapPoint? chosen = PickNextMapPoint(runState);
        if (chosen == null)
        {
            M0LiveDiagnostics.WriteLine("Control.MapNextSkipped noReachablePoint");
            return;
        }

        if (M0LiveDiagnostics.M3TestEnabled && me != null)
        {
            var synchronizer = rm.MapSelectionSynchronizer;
            string operation = M3ActionEvidence.MapOperation(runState.MapLocation, synchronizer.MapGenerationCount, chosen.coord);
            M3ActionEvidence.Capture(me.NetId, "MapVote", operation, host: false)?.Write(host: false);
        }
        rm.MapSelectionSynchronizer.OnLocalPlayerVotedFor(chosen.coord);
        M0LiveDiagnostics.WriteLine($"Control.MapNextVoted act={runState.CurrentActIndex} coord=({chosen.coord.col},{chosen.coord.row}) type={chosen.PointType}");
    }

    public static void AdvanceStep(bool preferCombatPlay = true)
    {
        ulong now = Godot.Time.GetTicksMsec();
        if (now - _lastStepTicksMsec < 250)
        {
            return;
        }
        _lastStepTicksMsec = now;

        var rm = RunManager.Instance;
        var runState = rm?.DebugOnlyGetState();
        if (rm == null || runState == null)
        {
            return;
        }

        IOverlayScreen? overlay = NOverlayStack.Instance?.Peek();
        if (overlay != null && TryStepOverlay(overlay))
        {
            return;
        }

        if (NRun.Instance == null)
        {
            return;
        }

        var cm = CombatManager.Instance;
        if (cm != null && cm.IsInProgress)
        {
            TryStepCombat(rm, cm, runState, preferCombatPlay);
            return;
        }

        if (!CanLeaveAfterRewards(rm, runState)) return;

        if (NMapScreen.Instance is { IsOpen: true, IsTravelEnabled: true })
        {
            VoteNextReachableMapPoint();
            return;
        }

        if (NRun.Instance.EventRoom is { } eventRoom && TryStepEventRoom(rm, eventRoom))
        {
            return;
        }

        if (NRun.Instance.RestSiteRoom is { } restRoom && TryStepRestSiteRoom(rm, restRoom))
        {
            return;
        }

        if (NRun.Instance.TreasureRoom is { } treasureRoom && TryStepTreasureRoom(rm, runState, treasureRoom))
        {
            return;
        }

        if (NRun.Instance.MerchantRoom is { } merchantRoom)
        {
            if (merchantRoom.ProceedButton is { IsEnabled: true } btn)
            {
                btn.ForceClick();
                M0LiveDiagnostics.WriteLine("Run.Step shopProceed");
            }
            else
            {
                rm.Proceed();
                M0LiveDiagnostics.WriteLine("Run.Step shopProceedDirect");
            }
            return;
        }

        NProceedButton? proceed = FindFirstEnabledProceedButton(NRun.Instance);
        if (proceed != null)
        {
            proceed.ForceClick();
            M0LiveDiagnostics.WriteLine($"Run.Step roomProceed room={runState.CurrentRoom?.GetType().Name}");
            return;
        }
    }

    private static bool TryStepOverlay(IOverlayScreen overlay)
    {
        if (overlay is NGameOverScreen gameOver)
        {
            bool victory = RunManager.Instance?.DebugOnlyGetState()?.Players.Any(p => p.Creature.IsAlive) == true;
            M0LiveDiagnostics.WriteLine($"Run.GameOverReached victory={victory} node={gameOver.Name}");
            return true;
        }

        if (overlay is NCardRewardSelectionScreen cardReward)
        {
            ulong noSelectUntil = (ulong)(CardRewardNoSelectTimeField?.GetValue(cardReward) ?? 0UL);
            if (Godot.Time.GetTicksMsec() <= noSelectUntil)
            {
                return true;
            }

            if (CardRewardOptionsField?.GetValue(cardReward) is IReadOnlyList<CardCreationResult> options && options.Count > 0)
            {
                object? holder = AccessTools.Method(typeof(NCardRewardSelectionScreen), "GetCardHolder")
                    ?.Invoke(cardReward, new object[] { options[0].Card });
                if (holder != null)
                {
                    AccessTools.Method(typeof(NCardRewardSelectionScreen), "SelectCard")?.Invoke(cardReward, new[] { holder });
                    M0LiveDiagnostics.WriteLine($"Run.Step cardRewardPicked card={options[0].Card.Id}");
                    return true;
                }
            }

            NClickableControl? altBtn = FindNodesOfType<NClickableControl>(cardReward).FirstOrDefault(b => b.IsEnabled);
            altBtn?.ForceClick();
            return true;
        }

        if (overlay is NChooseARelicSelection relicSelect)
        {
            if (RelicRowField?.GetValue(relicSelect) is Control row &&
                FindNodesOfType<NRelicBasicHolder>(row).FirstOrDefault() is { } holder)
            {
                AccessTools.Method(typeof(NChooseARelicSelection), "SelectHolder")?.Invoke(relicSelect, new object[] { holder });
                M0LiveDiagnostics.WriteLine($"Run.Step bossRelicPicked relic={holder.Relic?.Model?.Id}");
                return true;
            }
            return true;
        }

        if (overlay is NRewardsScreen rewardsScreen)
        {
            var manager = RunManager.Instance;
            var run = manager.DebugOnlyGetState();
            if (NMapScreen.Instance is { IsOpen: true, IsTravelEnabled: true } && run != null &&
                CanLeaveAfterRewards(manager, run))
            {
                return false;
            }

            var me = LocalContext.GetMe(run);
            bool hasPotionSlot = me?.HasOpenPotionSlots ?? false;
            if (RewardButtonsField?.GetValue(rewardsScreen) is List<Control> buttons)
            {
                var nextBtn = buttons.OfType<NRewardButton>()
                    .FirstOrDefault(b => b.IsEnabled && b.Reward != null && (b.Reward is not PotionReward || hasPotionSlot));
                if (nextBtn != null)
                {
                    nextBtn.ForceClick();
                    M0LiveDiagnostics.WriteLine($"Run.Step rewardClick kind={nextBtn.Reward?.GetType().Name}");
                    return true;
                }
            }

            if (RewardsProceedButtonField?.GetValue(rewardsScreen) is NProceedButton proceed && proceed.IsEnabled)
            {
                proceed.ForceClick();
                if (run?.CurrentRoom is CombatRoom room) _rewardsProceedRoom = room;
                M0LiveDiagnostics.WriteLine("Run.Step rewardsProceed");
                return true;
            }

            return true;
        }

        if (overlay is Node overlayNode)
        {
            NCardHolder? cardHolder = FindNodesOfType<NCardHolder>(overlayNode).FirstOrDefault(h => h.Visible);
            if (cardHolder != null)
            {
                cardHolder.EmitSignal(NCardHolder.SignalName.Pressed, cardHolder);
                M0LiveDiagnostics.WriteLine($"Run.Step overlayCardPicked overlay={overlay.GetType().Name}");
            }

            NClickableControl? confirm = FindNodesOfType<NClickableControl>(overlayNode)
                .FirstOrDefault(c => c.IsEnabled && c.Name.ToString().Contains("Confirm", StringComparison.OrdinalIgnoreCase));
            confirm?.ForceClick();
            return true;
        }

        return false;
    }

    private static bool CanLeaveAfterRewards(RunManager manager, RunState state) =>
        RewardRoomRecovery.CanLeaveAfterLocalRewards(manager, state, ReferenceEquals(state.CurrentRoom, _rewardsProceedRoom));

    private static void TryStepCombat(RunManager rm, CombatManager cm, RunState runState, bool preferCombatPlay)
    {
        if (NPlayerHand.Instance is { IsInCardSelection: true } hand)
        {
            var holders = hand.ActiveHolders.Where(h => h.Visible).ToList();
            if (holders.Count > 0)
            {
                AccessTools.Method(typeof(NPlayerHand), "OnHolderPressed")?.Invoke(hand, new object[] { holders[0] });
                if (hand.IsInCardSelection) AccessTools.Method(typeof(NPlayerHand), "CheckIfSelectionComplete")?.Invoke(hand, Array.Empty<object>());
                if (hand.IsInCardSelection) AccessTools.Method(typeof(NPlayerHand), "OnSelectModeConfirmButtonPressed")?.Invoke(hand, new object?[] { null });
                M0LiveDiagnostics.WriteLine("Run.Step handSelectionConfirmed");
            }
            return;
        }

        CombatState? combat = cm.DebugOnlyGetState();
        Player? me = LocalContext.GetMe(runState);
        if (combat == null || me?.PlayerCombatState == null || !me.Creature.IsAlive || combat.CurrentSide != CombatSide.Player)
        {
            return;
        }

        if (cm.IsPaused || rm.ActionExecutor.IsPaused || cm.PlayerActionsDisabled || cm.EndingPlayerTurnPhaseOne ||
            cm.EndingPlayerTurnPhaseTwo || rm.ActionQueueSynchronizer.CombatState != ActionSynchronizerCombatState.PlayPhase ||
            IsPlayerReadyToEndTurn(cm, me))
        {
            return;
        }

        if (!rm.ActionQueueSet.IsEmpty)
        {
            return;
        }

        if (preferCombatPlay)
        {
            var livingEnemies = combat.Enemies.Where(e => e.IsAlive).ToList();
            if (livingEnemies.Count > 0)
            {
                CardModel? playable = me.PlayerCombatState.Hand.Cards
                    .Where(c => c.CanPlay())
                    .OrderByDescending(c => c.Type == CardType.Attack ? 2 : (c.TargetType == TargetType.AllEnemies ? 1 : 0))
                    .FirstOrDefault();
                if (playable != null)
                {
                    Creature? target = playable.TargetType switch
                    {
                        TargetType.AnyEnemy => livingEnemies[0],
                        TargetType.AnyAlly => combat.Allies.FirstOrDefault(a => a.IsAlive) ?? me.Creature,
                        _ => null
                    };
                    rm.ActionQueueSynchronizer.RequestEnqueue(new PlayCardAction(playable, target));
                    M0LiveDiagnostics.WriteLine($"Run.Step playCard entry={playable.Id.Entry} round={combat.RoundNumber}");
                    return;
                }
            }
        }

        rm.ActionQueueSynchronizer.RequestEnqueue(new EndPlayerTurnAction(me, me.PlayerCombatState.TurnNumber));
        M0LiveDiagnostics.WriteLine($"Run.Step endTurn round={combat.RoundNumber}");
    }

    private static bool TryStepEventRoom(RunManager rm, NEventRoom eventRoom)
    {
        NEventOptionButton? optBtn = FindNodesOfType<NEventOptionButton>(eventRoom)
            .Where(b => b.Visible && b.IsEnabled && b.Option != null && !b.Option.IsLocked)
            .FirstOrDefault();
        if (optBtn != null)
        {
            optBtn.ForceClick();
            M0LiveDiagnostics.WriteLine("Run.Step eventOptionClicked");
            return true;
        }

        NProceedButton? proceed = FindFirstEnabledProceedButton(eventRoom);
        if (proceed != null)
        {
            proceed.ForceClick();
            M0LiveDiagnostics.WriteLine("Run.Step eventProceed");
            return true;
        }

        return false;
    }

    private static bool TryStepRestSiteRoom(RunManager rm, NRestSiteRoom restRoom)
    {
        if (restRoom.ProceedButton is { IsEnabled: true } proceed)
        {
            proceed.ForceClick();
            M0LiveDiagnostics.WriteLine("Run.Step restProceed");
            return true;
        }

        var btn = FindNodesOfType<MegaCrit.Sts2.Core.Nodes.RestSite.NRestSiteButton>(restRoom)
            .FirstOrDefault(b => b.Visible && b.IsEnabled);
        if (btn != null)
        {
            btn.ForceClick();
            M0LiveDiagnostics.WriteLine("Run.Step restOption0");
            return true;
        }

        var me = LocalContext.GetMe(rm.DebugOnlyGetState());
        if (me != null && rm.RestSiteSynchronizer != null && rm.RestSiteSynchronizer.GetOptionsForPlayer(me).Count > 0)
        {
            rm.RestSiteSynchronizer.ChooseLocalOption(0);
            M0LiveDiagnostics.WriteLine("Run.Step restOption0Fallback");
            return true;
        }
        return false;
    }

    private static bool TryStepTreasureRoom(RunManager rm, RunState runState, NTreasureRoom treasureRoom)
    {
        if (treasureRoom.ProceedButton is { IsEnabled: true } proceed)
        {
            proceed.ForceClick();
            M0LiveDiagnostics.WriteLine("Run.Step treasureProceed");
            return true;
        }

        bool isOpen = (bool)(TreasureRelicsOpenField?.GetValue(treasureRoom) ?? false);
        if (!isOpen && TreasureChestButtonField?.GetValue(treasureRoom) is NClickableControl chest && chest.IsEnabled)
        {
            chest.ForceClick();
            M0LiveDiagnostics.WriteLine("Run.Step treasureOpenChest");
            return true;
        }

        var sync = rm.TreasureRoomRelicSynchronizer;
        var me = LocalContext.GetMe(runState);
        if (isOpen && sync?.CurrentRelics is { Count: > 0 } && me != null && sync.GetPlayerVote(me)?.voteReceived != true &&
            TreasureRelicCollectionField?.GetValue(treasureRoom) is NTreasureRoomRelicCollection collection &&
            collection.HoldersInUse is { Count: > 0 } holders)
        {
            int seatIdx = runState.GetPlayerSlotIndex(me);
            int pickIdx = seatIdx >= 0 ? seatIdx % holders.Count : 0;
            var holder = holders[pickIdx];
            if (!holder.IsEnabled) return false;

            holder.ForceClick();
            M0LiveDiagnostics.WriteLine($"Run.Step treasurePickRelic idx={pickIdx} count={holders.Count}");
            return true;
        }

        return false;
    }

    private static MapPoint? PickNextMapPoint(RunState runState)
    {
        ActMap map = runState.Map;
        if (runState.CurrentMapPoint == null)
        {
            return map.startMapPoints
                       .Where(p => p.PointType == MapPointType.Monster)
                       .OrderBy(p => p.coord.col)
                       .FirstOrDefault()
                   ?? map.startMapPoints.OrderBy(p => p.coord.col).FirstOrDefault();
        }

        var children = runState.CurrentMapPoint.Children;
        if (children != null && children.Count > 0)
        {
            return children.FirstOrDefault(p => p.PointType == MapPointType.Monster)
                   ?? children.FirstOrDefault(p => p.PointType == MapPointType.RestSite)
                   ?? children.FirstOrDefault(p => p.PointType == MapPointType.Treasure)
                   ?? children.OrderBy(p => p.coord.col).First();
        }

        return map.BossMapPoint;
    }

    private static bool IsPlayerReadyToEndTurn(CombatManager? cm, Player? me)
    {
        if (cm == null || me == null) return false;
        object? turnState = CombatTurnStateField?.GetValue(cm);
        if (turnState == null) return false;
        return PlayersReadyToEndTurnProp?.GetValue(turnState) is HashSet<Player> readySet && readySet.Contains(me);
    }

    private static NProceedButton? FindFirstEnabledProceedButton(Node root) =>
        FindNodesOfType<NProceedButton>(root).FirstOrDefault(b => b.Visible && b.IsEnabled);

    private static IEnumerable<T> FindNodesOfType<T>(Node root) where T : Node
    {
        if (root is T match) yield return match;
        foreach (Node child in root.GetChildren(false))
        {
            foreach (T nested in FindNodesOfType<T>(child))
            {
                yield return nested;
            }
        }
    }
}
