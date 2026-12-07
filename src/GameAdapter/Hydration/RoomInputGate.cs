using System.Runtime.CompilerServices;
using BetterConnection.GameAdapter.Diagnostics;
using BetterConnection.GameAdapter.Wire;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Runs;

namespace BetterConnection.GameAdapter.Hydration;

internal static class RoomInputGate
{
    private static readonly ConditionalWeakTable<NetClientGameService, RoomInput> ClientGates = new();

    public static bool IsPaused(RunManager manager, RunState state) => M0LiveCoordinator.IsHostInputPaused ||
        manager.NetService is NetClientGameService client && ClientGates.TryGetValue(client, out var gate) &&
        gate.Location == RecoveryPacket.Write(state.RunLocation.Serialize);

    public static void ApplyClientState(NetClientGameService client, RoomInput gate)
    {
        RunManager manager = RunManager.Instance;
        if (manager.NetService != client || manager.DebugOnlyGetState() is not { } state ||
            gate.Location != RecoveryPacket.Write(state.RunLocation.Serialize)) return;

        ClientGates.Remove(client);
        if (gate.Paused)
        {
            ClientGates.Add(client, gate);
            manager.ActionExecutor.Pause();
        }
        else
        {
            manager.ActionExecutor.Unpause();
        }

        M0LiveDiagnostics.WriteLine($"{gate.Room}.ClientInput generation={gate.ConnectionGeneration} paused={gate.Paused}");
    }
}
