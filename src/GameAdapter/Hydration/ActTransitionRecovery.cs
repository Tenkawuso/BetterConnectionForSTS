using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using BetterConnection.GameAdapter.Diagnostics;
using HarmonyLib;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Runs;

namespace BetterConnection.GameAdapter.Hydration;

internal sealed record ActTransitionSnapshot(int ActIndex, int LastTransitioningAct, ulong[] ReadyPlayerIds);

internal static class ActTransitionRecovery
{
    private static readonly FieldInfo ReadyPlayers = AccessTools.Field(typeof(ActChangeSynchronizer), "_readyPlayers");
    private static readonly FieldInfo LastTransitioningAct = AccessTools.Field(typeof(ActChangeSynchronizer), "_lastTransitioningActIndex");

    public static ActTransitionSnapshot Capture(RunManager manager, RunState state)
    {
        var ready = GetVotes(manager);
        return new ActTransitionSnapshot(state.CurrentActIndex,
            (int)LastTransitioningAct.GetValue(manager.ActChangeSynchronizer)!,
            state.Players.Where((_, index) => ready[index]).Select(player => player.NetId).ToArray());
    }

    public static void Restore(RunManager manager, RunState state, ActTransitionSnapshot snapshot)
    {
        var readyIds = new HashSet<ulong>(snapshot.ReadyPlayerIds);
        if (snapshot.ActIndex != state.CurrentActIndex || readyIds.Count != snapshot.ReadyPlayerIds.Length ||
            readyIds.Any(id => state.GetPlayer(id) == null))
        {
            throw new InvalidOperationException("Act transition votes do not match the rejoined run.");
        }

        var ready = GetVotes(manager);
        for (int index = 0; index < state.Players.Count; index++)
        {
            ready[index] = readyIds.Contains(state.Players[index].NetId);
        }

        LastTransitioningAct.SetValue(manager.ActChangeSynchronizer, snapshot.LastTransitioningAct);
        if (readyIds.Count > 0)
        {
            M0LiveDiagnostics.WriteLine($"ActTransition.VotesRestored act={state.CurrentActIndex} ready={string.Join(",", snapshot.ReadyPlayerIds)}");
        }
    }

    private static List<bool> GetVotes(RunManager manager) =>
        (List<bool>)ReadyPlayers.GetValue(manager.ActChangeSynchronizer)!;
}
