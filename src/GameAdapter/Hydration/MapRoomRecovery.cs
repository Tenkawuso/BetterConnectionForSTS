using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading.Tasks;
using BetterConnection.GameAdapter.Diagnostics;
using BetterConnection.Session;
using HarmonyLib;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Random;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Saves.Runs;

namespace BetterConnection.GameAdapter.Hydration;

internal sealed record MapRoomSnapshot(string Location, int NextRoomId, string Map, int MapGeneration, ulong[] Players, string?[] Votes, RngCounterSnapshot VoteRng);

internal static class MapRoomRecovery
{
    private static readonly FieldInfo VotesField = AccessTools.Field(typeof(MapSelectionSynchronizer), "_votes");
    private static readonly FieldInfo VoteRngField = AccessTools.Field(typeof(MapSelectionSynchronizer), "_multiplayerMapPointSelection");

    public static void RestoreMapGeneration(MapSelectionSynchronizer synchronizer, int generation) =>
        AccessTools.PropertySetter(typeof(MapSelectionSynchronizer), nameof(MapSelectionSynchronizer.MapGenerationCount))
            .Invoke(synchronizer, new object[] { generation });

    public static MapRoomSnapshot? Capture(RunManager manager, RunState state)
    {
        if (state.CurrentRoom is not MapRoom || state.Map == null) return null;

        MapSelectionSynchronizer synchronizer = manager.MapSelectionSynchronizer;
        var hostRng = ((Rng)VoteRngField.GetValue(synchronizer)!).ToSerializable();
        var rng = new RngCounterSnapshot("MapVote", hostRng.counter, hostRng.state0, hostRng.state1, hostRng.state2, hostRng.state3);
        return new MapRoomSnapshot(RecoveryPacket.Write(state.RunLocation.Serialize), state.NextRoomId,
            RecoveryPacket.Write(SerializableActMap.FromActMap(state.Map).Serialize), synchronizer.MapGenerationCount,
            state.Players.Select(player => player.NetId).ToArray(),
            CaptureVotes(synchronizer), rng);
    }

    public static async Task<string> RestoreAsync(RunManager manager, RunState state, MapRoomSnapshot snapshot)
    {
        var location = new RunLocation();
        location.Deserialize(RecoveryPacket.Read(snapshot.Location));
        if (location.mapLocation != state.MapLocation || snapshot.Votes.Length != state.Players.Count ||
            !state.Players.Select(player => player.NetId).SequenceEqual(snapshot.Players))
        {
            throw new InvalidOperationException("The host map location or roster does not match the rejoined run.");
        }

        var room = new MapRoom();
        RecoveryPacket.PushRoom(manager, state, room, location.roomId, snapshot.NextRoomId);
        await room.EnterInternal(state, false);

        MapSelectionSynchronizer synchronizer = manager.MapSelectionSynchronizer;
        RestoreMapGeneration(synchronizer, snapshot.MapGeneration);
        RestoreVotes(synchronizer, snapshot.Votes);
        RngCounterSnapshot rng = snapshot.VoteRng;
        VoteRngField.SetValue(synchronizer, new Rng(new SerializableRng
        {
            counter = rng.Counter,
            state0 = rng.State0,
            state1 = rng.State1,
            state2 = rng.State2,
            state3 = rng.State3
        }));

        if (NMapScreen.Instance is { } screen)
        {
            screen.InitMarker(state.MapLocation.coord ?? state.Map.StartingMapPoint.coord);
            screen.SetTravelEnabled(true);
            screen.RefreshAllMapPointVotes();
        }

        var restored = Capture(manager, state) ?? throw new InvalidOperationException("The restored map could not be verified.");
        string digest = Digest(restored);
        if (digest != Digest(snapshot)) throw new InvalidOperationException("The restored map or votes differ from the host snapshot.");

        M0LiveDiagnostics.WriteLine($"Map.Hydrated act={state.CurrentActIndex} mapGeneration={snapshot.MapGeneration} digest={digest}");
        return digest;
    }

    public static string Digest(MapRoomSnapshot snapshot) => RecoveryPacket.Hash(JsonSerializer.SerializeToUtf8Bytes(snapshot));

    internal static string?[] CaptureVotes(MapSelectionSynchronizer synchronizer) =>
        GetVotes(synchronizer).Select(vote => vote.HasValue ? RecoveryPacket.Write(vote.Value.Serialize) : null).ToArray();

    internal static void RestoreVotes(MapSelectionSynchronizer synchronizer, string?[] savedVotes)
    {
        var votes = GetVotes(synchronizer);
        if (votes.Count != savedVotes.Length)
            throw new InvalidOperationException("The vote count differs from the restored roster.");
        for (int index = 0; index < savedVotes.Length; index++)
        {
            MapVote? restoredVote = null;
            if (savedVotes[index] is { } saved)
            {
                var vote = new MapVote();
                vote.Deserialize(RecoveryPacket.Read(saved));
                restoredVote = vote;
            }
            votes[index] = restoredVote;
        }
    }

    internal static List<MapVote?> GetVotes(MapSelectionSynchronizer synchronizer) => (List<MapVote?>)VotesField.GetValue(synchronizer)!;
}
