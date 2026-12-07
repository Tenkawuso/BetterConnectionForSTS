using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BetterConnection.GameAdapter.Diagnostics;
using BetterConnection.GameAdapter.Wire;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Nodes.Rewards;
using MegaCrit.Sts2.Core.Nodes.Screens;
using MegaCrit.Sts2.Core.Nodes.Screens.CardSelection;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves.Runs;

namespace BetterConnection.GameAdapter.Hydration;

internal sealed record RewardOfferSnapshot(string Kind, string Data, bool Selected, string[]? Cards = null, bool CanSkip = true);
internal sealed record RewardSetSnapshot(
    ulong NetId, int Id, int NextId, int Completion, int Gold, bool DisallowSkipping,
    string PlayerDigest, RewardOfferSnapshot[] Offers);
internal sealed record PendingRewardSelection(ulong NetId, int SetId, int RewardIndex, uint ChoiceId);
internal sealed record RewardRoomSnapshot(string Location, int NextRoomId, string Room, RewardSetSnapshot[] Sets, PendingRewardSelection[] Pending);

internal static class RewardRoomRecovery
{
    private sealed class RewardState
    {
        public Dictionary<ulong, RewardsSet> Sets { get; } = new();
        public List<NativeSelection> Selections { get; } = new();
    }

    private sealed class NativeSelection(RewardsSet set, Reward reward)
    {
        public RewardsSet Set { get; } = set;
        public Reward Reward { get; } = reward;
        public M3ActionEvidence? Evidence { get; set; }
        public uint? ChoiceId { get; set; }
        public Task<bool>? Task { get; set; }
    }

    private static readonly AsyncLocal<NativeSelection?> SelectingReward = new();

    private static readonly ConditionalWeakTable<RewardsSetSynchronizer, RewardState> States = new();
    private static readonly ConditionalWeakTable<CombatRoom, object> RestoringRooms = new();
    private static readonly Type PlayerRewardState = AccessTools.Inner(typeof(RewardsSetSynchronizer), "PlayerRewardState");
    private static readonly Type RewardsSetState = AccessTools.Inner(typeof(RewardsSetSynchronizer), "RewardsSetState");
    private static readonly Type RewardSetCompleteState = AccessTools.Inner(typeof(RewardsSetSynchronizer), "RewardSetCompleteState");
    private static readonly MethodInfo GetPlayerState = AccessTools.Method(typeof(RewardsSetSynchronizer), "GetRewardStateForPlayer");
    private static readonly FieldInfo CompletedRewards = AccessTools.Field(PlayerRewardState, "completedRewards");
    private static readonly MethodInfo SetRewardSelected = AccessTools.PropertySetter(typeof(Reward), nameof(Reward.SuccessfullySelected));
    private static readonly MethodInfo GetCardOptions = AccessTools.PropertyGetter(typeof(CardReward), "Options");
    private static readonly MethodInfo SelectRewardNative = AccessTools.Method(typeof(RewardsSetSynchronizer), "SelectRewardForPlayer", new[] { RewardsSetState, typeof(Reward) });

    [HarmonyPatch(typeof(RewardsSetSynchronizer), nameof(RewardsSetSynchronizer.SelectLocalReward))]
    private static class LocalRewardInputPatch
    {
        private static bool Prefix(RewardsSetSynchronizer __instance, Reward __0, ref Task<bool> __result)
        {
            if (!IsInputPaused())
            {
                if (M0LiveDiagnostics.M3TestEnabled && FindSelection(__instance, __0) is { } set)
                    CaptureRewardEvidence(set, __0, host: false)?.Write(host: false);
                return true;
            }

            __result = Task.FromResult(false);
            return false;
        }
    }

    [HarmonyPatch(typeof(NRewardsScreen), "OnProceedButtonPressed")]
    private static class RewardProceedPatch
    {
        private static bool Prefix() => !IsInputPaused();
    }

    [HarmonyPatch(typeof(NCardRewardSelectionScreen), "SelectCard")]
    private static class RewardCardChoiceInputPatch
    {
        private static bool Prefix() => !IsInputPaused();
    }

    [HarmonyPatch(typeof(NCardRewardSelectionScreen), "OnAlternateRewardSelected")]
    private static class RewardCardAlternativeInputPatch
    {
        private static bool Prefix() => !IsInputPaused();
    }

    [HarmonyPatch(typeof(PlayerChoiceSynchronizer), nameof(PlayerChoiceSynchronizer.ReserveChoiceId))]
    private static class RewardChoiceIdPatch
    {
        private static void Postfix(Player __0, uint __result)
        {
            if (SelectingReward.Value is { Reward: CardReward } selection && selection.Reward.Player == __0)
            {
                selection.ChoiceId ??= __result;
            }
        }
    }

    [HarmonyPatch(typeof(RewardsSetSynchronizer), nameof(RewardsSetSynchronizer.BeginRewardsSet))]
    private static class BeginRewardsSetPatch
    {
        private static void Postfix(RewardsSetSynchronizer __instance, RewardsSet __0)
        {
            if (__0.Room is CombatRoom room && RunManager.Instance?.DebugOnlyGetState()?.CurrentRoom == room)
            {
                States.GetValue(__instance, _ => new RewardState()).Sets[__0.Player.NetId] = __0;
            }

            RewardFixtureDiagnostics.TraceSet(__instance, __0);
        }
    }

    [HarmonyPatch]
    private static class RewardSelectionPatch
    {
        private static MethodBase TargetMethod() => SelectRewardNative;

        private static void Prefix(RewardsSetSynchronizer __instance, Reward __1, out NativeSelection? __state)
        {
            __state = SelectingReward.Value;
            SelectingReward.Value = FindSelection(__instance, __1) is { } set ? new NativeSelection(set, __1) : null;
            if (M0LiveDiagnostics.M3TestEnabled && SelectingReward.Value is { } selection)
                selection.Evidence = CaptureRewardEvidence(selection.Set, __1, host: true);
        }

        private static void Postfix(RewardsSetSynchronizer __instance, ref Task<bool> __result, NativeSelection? __state)
        {
            var selection = SelectingReward.Value;
            SelectingReward.Value = __state;
            if (selection != null && !__result.IsCompleted && States.TryGetValue(__instance, out var rewards))
            {
                selection.Task = __result;
                rewards.Selections.Add(selection);
                if (selection.ChoiceId is uint choiceId)
                {
                    M0LiveDiagnostics.WriteLine($"Rewards.PendingSelectionObserved player={selection.Set.Player.NetId} set={selection.Set.Id} choice={choiceId}");
                }
            }
            if (selection?.Evidence is { } evidence) __result = ReportRewardSettlement(__result, evidence);
        }

        private static void Finalizer(NativeSelection? __state) => SelectingReward.Value = __state;
    }

    private static RewardsSet? FindSelection(RewardsSetSynchronizer synchronizer, Reward reward) =>
        States.TryGetValue(synchronizer, out var rewards) && rewards.Sets.TryGetValue(reward.Player.NetId, out var set) &&
        set.Rewards.Contains(reward) ? set : null;

    private static M3ActionEvidence? CaptureRewardEvidence(RewardsSet set, Reward reward, bool host) =>
        M3ActionEvidence.Capture(set.Player.NetId, "Reward", $"{set.Id}/{set.Rewards.IndexOf(reward)}/{reward.GetType().Name}", host);

    private static async Task<bool> ReportRewardSettlement(Task<bool> result, M3ActionEvidence evidence)
    {
        bool selected = await result;
        if (selected) evidence.Write(host: true);
        return selected;
    }

    [HarmonyPatch(typeof(CombatRoom), nameof(CombatRoom.OfferRoomEndRewards))]
    private static class RoomRewardGenerationPatch
    {
        private static bool Prefix(CombatRoom __instance, ref Task __result)
        {
            if (!RestoringRooms.TryGetValue(__instance, out _)) return true;

            __result = Task.CompletedTask;
            return false;
        }
    }

    public static bool IsRewardBoundary(RunManager manager, RunState state) =>
        state.CurrentRoom is CombatRoom room && States.TryGetValue(manager.RewardsSetSynchronizer, out var rewards) &&
        rewards.Sets.Values.Any(set => set.Room == room);

    public static bool CanLeaveAfterLocalRewards(RunManager manager, RunState state, bool requestedProceed) =>
        state.CurrentRoom is not CombatRoom room ||
        (States.TryGetValue(manager.RewardsSetSynchronizer, out var rewards) &&
         rewards.Sets.TryGetValue(manager.NetService.NetId, out var set) && set.Room == room &&
         state.Players.All(player => rewards.Sets.TryGetValue(player.NetId, out var pendingSet) && pendingSet.Room == room) &&
         (requestedProceed || manager.RewardsSetSynchronizer.IsRewardsSetCompleted(set)));

    private static bool IsInputPaused()
    {
        RunManager manager = RunManager.Instance;
        return manager.DebugOnlyGetState() is { } state && IsRewardBoundary(manager, state) && RoomInputGate.IsPaused(manager, state);
    }

    public static RewardRoomSnapshot? Capture(RunManager manager, RunState state)
    {
        if (state.CurrentRoom is not CombatRoom room || state.CurrentRoomCount != 1 || state.RunLocation.roomId == null ||
            !States.TryGetValue(manager.RewardsSetSynchronizer, out var rewards))
        {
            return null;
        }

        rewards.Selections.RemoveAll(selection => selection.Task?.IsCompleted != false || selection.Set.Room != room);
        var pending = new List<PendingRewardSelection>();
        foreach (NativeSelection selection in rewards.Selections)
        {
            if (selection.Reward is not CardReward { CanReroll: false } || selection.ChoiceId is not uint choiceId ||
                pending.Any(item => item.NetId == selection.Set.Player.NetId)) return null;

            pending.Add(new PendingRewardSelection(selection.Set.Player.NetId, selection.Set.Id, selection.Set.Rewards.IndexOf(selection.Reward), choiceId));
        }

        SerializableRoom serialRoom = room.ToSerializable();
        serialRoom.IsPreFinished = true;
        int[] nextIds = manager.RewardsSetSynchronizer.GetNextRewardIds().ToArray();
        var sets = new List<RewardSetSnapshot>();
        for (int index = 0; index < state.Players.Count; index++)
        {
            Player player = state.Players[index];
            if (!rewards.Sets.TryGetValue(player.NetId, out var set) || set.Room != room) return null;

            var offers = new List<RewardOfferSnapshot>();
            foreach (Reward reward in set.Rewards)
            {
                if (CaptureOffer(reward) is not { } offer) return null;
                offers.Add(offer);
            }

            IDictionary completed = GetCompleted(manager.RewardsSetSynchronizer, player);
            int completion = completed.Contains(set.Id) ? Convert.ToInt32(completed[set.Id]) : 0;
            string playerDigest = RecoveryPacket.Hash(JsonSerializer.SerializeToUtf8Bytes(new
            {
                Deck = player.Deck.Cards.Select(card => RecoveryPacket.Write(card.ToSerializable().Serialize)).ToArray(),
                Relics = player.Relics.Select(relic => RecoveryPacket.Write(relic.ToSerializable().Serialize)).ToArray(),
                Potions = player.PotionSlots.Select((potion, slot) => potion == null ? null : RecoveryPacket.Write(potion.ToSerializable(slot).Serialize)).ToArray(),
                Rng = RecoveryPacket.Write(player.PlayerRng.ToSerializable().Serialize)
            }));
            sets.Add(new RewardSetSnapshot(player.NetId, set.Id, nextIds[index], completion, player.Gold, set.DisallowSkipping, playerDigest, offers.ToArray()));
        }

        return new RewardRoomSnapshot(RecoveryPacket.Write(state.RunLocation.Serialize), state.NextRoomId,
            RecoveryPacket.Write(serialRoom.Serialize), sets.ToArray(), pending.OrderBy(item => item.NetId).ToArray());
    }

    public static async Task<string> RestoreAsync(RunManager manager, RunState state, RewardRoomSnapshot snapshot, NetClientGameService client, long generation)
    {
        var location = new RunLocation();
        location.Deserialize(RecoveryPacket.Read(snapshot.Location));
        if (location.roomId == null || location.mapLocation != state.MapLocation || snapshot.Sets.Length != state.Players.Count ||
            !state.Players.Select(player => player.NetId).SequenceEqual(snapshot.Sets.Select(set => set.NetId)))
        {
            throw new InvalidOperationException("The host rewards location or roster does not match the rejoined run.");
        }

        var serializedRoom = new SerializableRoom();
        serializedRoom.Deserialize(RecoveryPacket.Read(snapshot.Room));
        if (AbstractRoom.FromSerializable(serializedRoom, state) is not CombatRoom room || !room.IsPreFinished)
        {
            throw new InvalidOperationException("The host reward room is not a finished combat room.");
        }

        RecoveryPacket.PushRoom(manager, state, room, location.roomId, snapshot.NextRoomId);
        RestoringRooms.Add(room, new object());
        try
        {
            await room.EnterInternal(state, false);
        }
        finally
        {
            RestoringRooms.Remove(room);
        }

        RewardsSetSynchronizer synchronizer = manager.RewardsSetSynchronizer;
        synchronizer.FastForwardRewardIds(snapshot.Sets.Select(set => set.Id).ToList());
        RewardsSet? localSet = null;
        for (int index = 0; index < state.Players.Count; index++)
        {
            Player player = state.Players[index];
            RewardSetSnapshot saved = snapshot.Sets[index];
            var set = new RewardsSet(player, synchronizer).EmptyForRoom(room)
                .WithCustomRewards(saved.Offers.Select(offer => RestoreOffer(manager, state, player, offer)).ToList());
            if (saved.DisallowSkipping) set.WithSkippingDisallowed();

            _ = synchronizer.BeginRewardsSet(set);
            RestoreCompletion(synchronizer, player, saved);
            if (player.NetId == client.NetId) localSet = set;
        }

        synchronizer.FastForwardRewardIds(snapshot.Sets.Select(set => set.NextId).ToList());
        // The synchronizer retains the full list for native reward indexes. The view omits rewards already granted.
        if (localSet == null) throw new InvalidOperationException("There is no restored reward set for the local player.");
        bool localCompleted = synchronizer.IsRewardsSetCompleted(localSet);
        var remaining = localCompleted ? new List<Reward>() : localSet.Rewards.Where(reward => !reward.SuccessfullySelected).ToList();
        var view = new RewardsSet(localSet.Player, synchronizer).EmptyForRoom(room)
            .WithCustomRewards(remaining);
        AccessTools.PropertySetter(typeof(RewardsSet), nameof(RewardsSet.Id)).Invoke(view, new object[] { localSet.Id });
        if (localSet.DisallowSkipping) view.WithSkippingDisallowed();
        var screen = NRewardsScreen.ShowScreen(view, true, state);
        if (snapshot.Pending.Length > 0)
        {
            RoomInputGate.ApplyClientState(client, new RoomInput("Rewards", snapshot.Location, generation, true));
            ResumePendingSelections(manager, state, snapshot.Pending, screen, client.NetId);
        }

        var restored = Capture(manager, state) ?? throw new InvalidOperationException("The restored reward sets could not be verified.");
        string digest = Digest(restored);
        if (digest != Digest(snapshot)) throw new InvalidOperationException("The restored reward sets differ from the host snapshot.");

        M0LiveDiagnostics.WriteLine($"Rewards.Hydrated sets={restored.Sets.Length} localOffers={view.Rewards.Count} digest={digest}");
        return digest;
    }

    private static void ResumePendingSelections(RunManager manager, RunState state, PendingRewardSelection[] pending, NRewardsScreen screen, ulong localNetId)
    {
        var rewardSynchronizer = manager.RewardsSetSynchronizer;
        var choiceSynchronizer = manager.PlayerChoiceSynchronizer;
        var rewoundChoices = choiceSynchronizer.ChoiceIds.ToList();
        var seats = States.GetValue(rewardSynchronizer, _ => new RewardState());
        foreach (var item in pending)
        {
            Player player = state.GetPlayer(item.NetId) ?? throw new InvalidOperationException("Pending reward owner is missing.");
            int slot = state.GetPlayerSlotIndex(player);
            if (slot >= rewoundChoices.Count || rewoundChoices[slot] != item.ChoiceId + 1 ||
                !seats.Sets.TryGetValue(item.NetId, out var set) || set.Id != item.SetId || item.RewardIndex < 0 ||
                item.RewardIndex >= set.Rewards.Count || set.Rewards[item.RewardIndex] is not CardReward { SuccessfullySelected: false })
            {
                throw new InvalidOperationException("Pending reward choice does not match the reconstructed room.");
            }

            rewoundChoices[slot] = item.ChoiceId;
        }

        choiceSynchronizer.FastForwardChoiceIds(rewoundChoices);
        foreach (var item in pending)
        {
            RewardsSet set = seats.Sets[item.NetId];
            Reward reward = set.Rewards[item.RewardIndex];
            object stateForPlayer = GetPlayerState.Invoke(rewardSynchronizer, new object[] { set.Player })!;
            var stack = (IList)AccessTools.Field(PlayerRewardState, "rewardsStack").GetValue(stateForPlayer)!;
            var task = (Task<bool>)SelectRewardNative.Invoke(rewardSynchronizer, new[] { stack[stack.Count - 1], reward })!;
            if (item.NetId == localNetId)
            {
                if (NOverlayStack.Instance?.Peek() is not NCardRewardSelectionScreen || task.IsCompleted)
                    throw new InvalidOperationException("The pending native card reward screen did not reopen.");

                _ = TaskHelper.RunSafely(RefreshRewardButtonAfterChoiceAsync(screen, reward, task));
            }

            M0LiveDiagnostics.WriteLine($"Rewards.PendingChoiceRestored player={item.NetId} set={item.SetId} index={item.RewardIndex} choice={item.ChoiceId}");
        }
    }

    private static async Task RefreshRewardButtonAfterChoiceAsync(NRewardsScreen screen, Reward reward, Task<bool> choice)
    {
        if (!await choice || !GodotObject.IsInstanceValid(screen)) return;

        var buttons = (List<Control>)AccessTools.Field(typeof(NRewardsScreen), "_rewardButtons").GetValue(screen)!;
        var button = buttons.OfType<NRewardButton>().FirstOrDefault(candidate => ReferenceEquals(candidate.Reward, reward));
        if (button != null) AccessTools.Method(typeof(NRewardsScreen), "RewardCollectedFrom").Invoke(screen, new object[] { button });
    }

    public static string Digest(RewardRoomSnapshot snapshot) => RecoveryPacket.Hash(JsonSerializer.SerializeToUtf8Bytes(snapshot));

    private static RewardOfferSnapshot? CaptureOffer(Reward reward)
    {
        if (!reward.IsPopulated || reward.ParentRewardSet != null) return null;

        return reward switch
        {
            PotionReward potion when potion.Potion is { } model => new("Potion", model.Id.ToString(), reward.SuccessfullySelected),
            RelicReward relic when relic.Relic is { } model => new("Relic", model.Id.ToString(), reward.SuccessfullySelected),
            CardReward card when !card.CanReroll => new("Card", ((CardCreationOptions)GetCardOptions.Invoke(card, null)!).Source.ToString(), reward.SuccessfullySelected,
                card.Cards.Select(offer => RecoveryPacket.Write(offer.ToSerializable().Serialize)).ToArray(), card.CanSkip),
            GoldReward or SpecialCardReward => new("Native", RecoveryPacket.Write(reward.ToSerializable().Serialize), reward.SuccessfullySelected),
            _ => null
        };
    }

    private static Reward RestoreOffer(RunManager manager, RunState state, Player player, RewardOfferSnapshot offer)
    {
        Reward reward;
        if (offer.Kind == "Potion")
        {
            reward = new PotionReward(ModelDb.GetById<PotionModel>(ModelId.Deserialize(offer.Data)).ToMutable(), player);
        }
        else if (offer.Kind == "Relic")
        {
            reward = new RelicReward(ModelDb.GetById<RelicModel>(ModelId.Deserialize(offer.Data)).ToMutable(), player, null);
        }
        else if (offer.Kind == "Card" && offer.Cards is { } cards)
        {
            var exactCards = cards.Select(value =>
            {
                var saved = new SerializableCard();
                saved.Deserialize(RecoveryPacket.Read(value));
                return state.LoadCard(saved, player);
            }).ToList();
            reward = new CardReward(exactCards, Enum.Parse<CardCreationSource>(offer.Data), player, null!, manager.PlayerChoiceSynchronizer, manager.CardSelectorStack);
            AccessTools.PropertySetter(typeof(CardReward), nameof(CardReward.CanSkip)).Invoke(reward, new object[] { offer.CanSkip });
        }
        else
        {
            var serialized = new SerializableReward();
            serialized.Deserialize(RecoveryPacket.Read(offer.Data));
            reward = Reward.FromSerializable(serialized, player);
        }

        SetRewardSelected.Invoke(reward, new object[] { offer.Selected });
        return reward;
    }

    private static IDictionary GetCompleted(RewardsSetSynchronizer synchronizer, Player player) =>
        (IDictionary)CompletedRewards.GetValue(GetPlayerState.Invoke(synchronizer, new object[] { player }))!;

    private static void RestoreCompletion(RewardsSetSynchronizer synchronizer, Player player, RewardSetSnapshot saved)
    {
        if (saved.Completion == 0 || GetCompleted(synchronizer, player).Contains(saved.Id)) return;

        object state = GetPlayerState.Invoke(synchronizer, new object[] { player })!;
        var stack = (IList)AccessTools.Field(PlayerRewardState, "rewardsStack").GetValue(state)!;
        AccessTools.Method(typeof(RewardsSetSynchronizer), "CompleteRewardsSet").Invoke(synchronizer,
            new[] { stack[stack.Count - 1], Enum.ToObject(RewardSetCompleteState, saved.Completion) });
    }
}
