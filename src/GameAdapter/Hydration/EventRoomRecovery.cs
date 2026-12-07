using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Tasks;
using BetterConnection.GameAdapter.Diagnostics;
using BetterConnection.Session;
using HarmonyLib;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Random;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Saves.Runs;

namespace BetterConnection.GameAdapter.Hydration;

internal sealed record EventPlayerEntryRng(ulong NetId, string Rng);
internal sealed record EventEntryRng(string Run, EventPlayerEntryRng[] Players);
internal sealed record EventRoomSnapshot(
    string Location, int NextRoomId, string EventId, EventEntryRng EntryRng, uint?[] Votes,
    RngCounterSnapshot VoteRng, string StateDigest);

internal static class EventRoomRecovery
{
    private sealed class EventEntry
    {
        public EventEntry(EventRoom room, EventEntryRng rng) { Room = room; Rng = rng; }
        public EventRoom Room { get; }
        public EventEntryRng Rng { get; }
        public bool ChoiceStarted { get; set; }
    }

    private static readonly ConditionalWeakTable<EventSynchronizer, EventEntry> Entries = new();
    private static readonly FieldInfo EventsField = AccessTools.Field(typeof(EventSynchronizer), "_events");
    private static readonly FieldInfo VotesField = AccessTools.Field(typeof(EventSynchronizer), "_playerVotes");
    private static readonly FieldInfo PageField = AccessTools.Field(typeof(EventSynchronizer), "_pageIndex");
    private static readonly FieldInfo PendingTasksField = AccessTools.Field(typeof(EventSynchronizer), "_pendingOptionTasks");
    private static readonly FieldInfo VoteRngField = AccessTools.Field(typeof(EventSynchronizer), "_multiplayerOptionSelectionRng");

    [HarmonyPatch(typeof(EventSynchronizer), nameof(EventSynchronizer.ChooseLocalOption))]
    private static class LocalEventChoicePatch
    {
        private static bool Prefix()
        {
            var manager = RunManager.Instance;
            return manager.DebugOnlyGetState() is not { CurrentRoom: EventRoom } state || !RoomInputGate.IsPaused(manager, state);
        }
    }

    [HarmonyPatch(typeof(EventSynchronizer), nameof(EventSynchronizer.BeginEvent))]
    private static class BeginEventPatch
    {
        private static void Prefix(EventSynchronizer __instance)
        {
            Entries.Remove(__instance);
            if (RunManager.Instance?.DebugOnlyGetState() is { CurrentRoom: EventRoom room } state)
            {
                var entry = new EventEntryRng(RecoveryPacket.Write(state.Rng.ToSerializable().Serialize), state.Players.Select(player =>
                    new EventPlayerEntryRng(player.NetId, RecoveryPacket.Write(player.PlayerRng.ToSerializable().Serialize))).ToArray());
                Entries.Add(__instance, new EventEntry(room, entry));
            }
        }
    }

    [HarmonyPatch(typeof(EventSynchronizer), "ChooseOrFinish")]
    private static class NativeEventChoicePatch
    {
        private static void Prefix()
        {
            if (RunManager.Instance?.EventSynchronizer is { } synchronizer && Entries.TryGetValue(synchronizer, out var entry))
            {
                entry.ChoiceStarted = true;
            }
        }
    }

    public static EventRoomSnapshot? Capture(RunManager manager, RunState state)
    {
        if (state.CurrentRoom is not EventRoom room || room.IsPreFinished || state.CurrentRoomCount != 1) return null;

        EventSynchronizer synchronizer = manager.EventSynchronizer;
        if (!Entries.TryGetValue(synchronizer, out var entry) || entry.Room != room || entry.ChoiceStarted ||
            PageField.GetValue(synchronizer) is not 0U ||
            ((List<Task>)PendingTasksField.GetValue(synchronizer)!).Any(task => !task.IsCompletedSuccessfully))
        {
            return null;
        }

        var events = (List<EventModel>)EventsField.GetValue(synchronizer)!;
        if (events.Count == 0 || events.Any(model => model.Owner == null || model.Description == null || model.IsFinished ||
            model.CurrentOptions.Count == 0 || model.CurrentOptions.Any(option => option.WasChosen)))
        {
            return null;
        }

        var voteRng = ((Rng)VoteRngField.GetValue(synchronizer)!).ToSerializable();
        string stateDigest = RecoveryPacket.Hash(JsonSerializer.SerializeToUtf8Bytes(new
        {
            Rng = RecoveryPacket.Write(state.Rng.ToSerializable().Serialize),
            Models = events.Select(model => new
            {
                Owner = model.Owner!.NetId,
                Description = model.Description!.LocEntryKey,
                Options = model.CurrentOptions.Select(option => option.TextKey).ToArray(),
                Rng = SnapshotRng("Event", model.Rng)
            }).ToArray(),
            Players = state.Players.Select(player => new
            {
                player.NetId, player.Gold, player.Creature.CurrentHp,
                Deck = player.Deck.Cards.Select(card => RecoveryPacket.Write(card.ToSerializable().Serialize)).ToArray(),
                Relics = player.Relics.Select(relic => RecoveryPacket.Write(relic.ToSerializable().Serialize)).ToArray(),
                Potions = player.PotionSlots.Select((potion, slot) => potion == null ? null : RecoveryPacket.Write(potion.ToSerializable(slot).Serialize)).ToArray(),
                Rng = RecoveryPacket.Write(player.PlayerRng.ToSerializable().Serialize)
            }).ToArray()
        }));
        return new EventRoomSnapshot(RecoveryPacket.Write(state.RunLocation.Serialize), state.NextRoomId, room.CanonicalEvent.Id.ToString(),
            entry.Rng, GetVotes(synchronizer).ToArray(),
            new RngCounterSnapshot("EventVote", voteRng.counter, voteRng.state0, voteRng.state1, voteRng.state2, voteRng.state3), stateDigest);
    }

    public static async Task<string> RestoreAsync(RunManager manager, RunState state, EventRoomSnapshot snapshot)
    {
        var location = new RunLocation();
        location.Deserialize(RecoveryPacket.Read(snapshot.Location));
        if (location.mapLocation != state.MapLocation || snapshot.Votes.Length != state.Players.Count ||
            !state.Players.Select(player => player.NetId).SequenceEqual(snapshot.EntryRng.Players.Select(player => player.NetId)))
        {
            throw new InvalidOperationException("The host event location or roster does not match the rejoined run.");
        }

        var runRng = new SerializableRunRngSet();
        runRng.Deserialize(RecoveryPacket.Read(snapshot.EntryRng.Run));
        state.Rng.LoadFromSerializable(runRng);
        for (int index = 0; index < state.Players.Count; index++)
        {
            var playerRng = new SerializablePlayerRngSet();
            playerRng.Deserialize(RecoveryPacket.Read(snapshot.EntryRng.Players[index].Rng));
            state.Players[index].PlayerRng.LoadFromSerializable(playerRng);
        }

        var room = new EventRoom(ModelDb.GetById<EventModel>(ModelId.Deserialize(snapshot.EventId)));
        RecoveryPacket.PushRoom(manager, state, room, location.roomId, snapshot.NextRoomId);
        await room.EnterInternal(state, false);

        EventSynchronizer synchronizer = manager.EventSynchronizer;
        List<uint?> votes = GetVotes(synchronizer);
        for (int index = 0; index < snapshot.Votes.Length; index++) votes[index] = snapshot.Votes[index];
        RngCounterSnapshot hostRng = snapshot.VoteRng;
        VoteRngField.SetValue(synchronizer, new Rng(new SerializableRng
        {
            counter = hostRng.Counter, state0 = hostRng.State0, state1 = hostRng.State1, state2 = hostRng.State2, state3 = hostRng.State3
        }));

        var restored = Capture(manager, state) ?? throw new InvalidOperationException("The restored event is not at the initial choice boundary.");
        string digest = Digest(restored);
        if (digest != Digest(snapshot)) throw new InvalidOperationException("The restored event choices or player state differ from the host snapshot.");

        M0LiveDiagnostics.WriteLine($"Event.Hydrated event={restored.EventId} act={state.CurrentActIndex} digest={digest}");
        return digest;
    }

    public static string Digest(EventRoomSnapshot snapshot) => RecoveryPacket.Hash(JsonSerializer.SerializeToUtf8Bytes(snapshot));

    public static void TraceCurrentEvent(RunManager manager)
    {
        if (manager.DebugOnlyGetState()?.CurrentRoom is not EventRoom room) return;

        foreach (EventModel model in (List<EventModel>)EventsField.GetValue(manager.EventSynchronizer)!)
        {
            M0LiveDiagnostics.WriteLine($"Event.FixtureState event={room.CanonicalEvent.Id} owner={model.Owner?.NetId} " +
                $"finished={model.IsFinished} description={model.Description?.LocEntryKey} options={string.Join(",", model.CurrentOptions.Select(option => option.TextKey))}");
        }
    }

    private static List<uint?> GetVotes(EventSynchronizer synchronizer) => (List<uint?>)VotesField.GetValue(synchronizer)!;

    private static RngCounterSnapshot SnapshotRng(string name, Rng rng)
    {
        var value = rng.ToSerializable();
        return new RngCounterSnapshot(name, value.counter, value.state0, value.state1, value.state2, value.state3);
    }
}
