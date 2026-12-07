using System.Diagnostics;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Runs;

namespace BetterConnection.GameAdapter.Diagnostics;

internal readonly record struct M3ActionEvidence(ulong PlayerId, int SeatId, long Generation, string Kind, string Operation)
{
    public static M3ActionEvidence? Capture(ulong playerId, string kind, string operation, bool host)
    {
        if (!M0LiveDiagnostics.M3TestEnabled || M0LiveCoordinator.GetM3ActionSeat(playerId, host) is not { } seat)
            return null;

        return new M3ActionEvidence(playerId, seat.SeatId, seat.Generation, kind, operation);
    }

    public static string MapOperation(MapLocation source, int mapGeneration, MapCoord destination) =>
        $"{mapGeneration}/{source.actIndex}/{(source.coord is { } coord ? $"{coord.col},{coord.row}" : "none")}/{destination.col},{destination.row}";

    public void Write(bool host, uint? hostActionId = null)
    {
        if (M0LiveCoordinator.GetM3ActionSeat(PlayerId, host) != (SeatId, Generation)) return;

        string stage = host ? "HostAccepted" : "ClientSubmitted";
        M0LiveDiagnostics.WriteLine($"M3Action.{stage} player={PlayerId} seat={SeatId} gen={Generation} " +
            $"kind={Kind} op={Operation} tick={Stopwatch.GetTimestamp()} hostActionId={hostActionId?.ToString() ?? "none"}");
    }

    [HarmonyPatch(typeof(MapSelectionSynchronizer), MethodType.Constructor,
        new[] { typeof(INetGameService), typeof(ActionQueueSynchronizer), typeof(IRunState) })]
    private static class MapVoteEvidencePatch
    {
        private static void Postfix(MapSelectionSynchronizer __instance)
        {
            if (M0LiveDiagnostics.M3TestEnabled) __instance.PlayerVoteChanged += OnVoteChanged;
        }

        private static void OnVoteChanged(Player player, MapVote? previous, MapVote? next)
        {
            if (next is not { } vote || previous == next || RunManager.Instance.DebugOnlyGetState() is not { } state)
                return;

            Capture(player.NetId, "MapVote", MapOperation(state.MapLocation, vote.mapGenerationCount, vote.coord), host: true)
                ?.Write(host: true);
        }
    }
}
