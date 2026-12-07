using System.Linq;
using System.Threading;
using BetterConnection.GameAdapter.Diagnostics;
using BetterConnection.GameAdapter.UI;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Lobby;
using MegaCrit.Sts2.Core.Multiplayer.Transport.Steam;
using MegaCrit.Sts2.Core.Nodes.Screens.CharacterSelect;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Saves.Managers;

namespace BetterConnection.GameAdapter.Hooks
{
    /// <summary>
    /// Single-owner M0 hooks for Steam/ENet lobby connection, rejoin response enrichment, and host pause barrier.
    /// </summary>
    internal static class LobbyRejoinPatches
    {
        public static StartRunLobby? ActiveStartRunLobby { get; private set; }
        private static readonly AsyncLocal<RoomEntryCapture?> RoomEntry = new();

        private sealed class RoomEntryCapture(MapCoord coordinates)
        {
            public MapCoord Coordinates { get; } = coordinates;
            public bool Captured { get; set; }
        }

        [HarmonyPatch(typeof(RunManager), "InitializeRunLobby")]
        private static class RunManagerInitializeRunLobbyPatch
        {
            private static void Postfix(INetGameService netService, RunState state)
            {
                if (netService is NetHostGameService hostService && state != null)
                {
                    M0LiveCoordinator.OnHostRunStarted(hostService, state.Players.Select(p => p.NetId));
                }
            }
        }

        [HarmonyPatch(typeof(RunManager), "SetUpSavedMultiplayer")]
        private static class RunManagerSetUpSavedMultiplayerPatch
        {
            private static void Postfix(LoadRunLobby __1, ref System.Threading.Tasks.Task __result)
            {
                if (__1.NetService is NetHostGameService hostService)
                {
                    __result = CompleteAsync(__result, hostService, __1);
                }
            }

            private static async System.Threading.Tasks.Task CompleteAsync(System.Threading.Tasks.Task setup, NetHostGameService hostService, LoadRunLobby lobby)
            {
                await setup;
                M0LiveCoordinator.OnHostSavedRunLoaded(hostService, lobby);
            }
        }

        [HarmonyPatch(typeof(LoadRunLobby), "HandleClientLoadJoinRequestMessage")]
        private static class CheckpointLobbyAdmissionPatch
        {
            private static bool Prefix(LoadRunLobby __instance, ulong senderId)
            {
                var checkpoint = HostCheckpointReload.GetSelectedCheckpoint(__instance);
                if (checkpoint == null) return true;
                if (!M0LiveCoordinator.TryAdmitCheckpointLobbyPeer(__instance, checkpoint, senderId)) return false;
                if (__instance.NetService is NetHostGameService host) LanPlayerIdentity.AdmitPeer(host, senderId);
                return true;
            }
        }

        [HarmonyPatch(typeof(NMultiplayerLoadGameScreen), nameof(NMultiplayerLoadGameScreen.OnSubmenuOpened))]
        private static class LoadedLobbyOpenedPatch
        {
            private static void Postfix(LoadRunLobby ____runLobby)
            {
                M0LiveDiagnostics.WriteLine($"NativeLoadLobby.Opened netId={____runLobby.NetService.NetId}");
            }
        }

        [HarmonyPatch(typeof(RunManager), "EnterMapCoordInternal")]
        private static class EnterMapCoordCheckpointScopePatch
        {
            private static void Prefix(RunManager __instance, MapCoord __0, bool __2, out RoomEntryCapture? __state)
            {
                __state = RoomEntry.Value;
                RoomEntry.Value = __2 && __instance.NetService is NetHostGameService ? new RoomEntryCapture(__0) : null;
            }

            private static void Finalizer(RoomEntryCapture? __state) => RoomEntry.Value = __state;
        }

        [HarmonyPatch(typeof(RunSaveManager), nameof(RunSaveManager.SaveRun), typeof(SerializableRun), typeof(bool))]
        private static class NativeRoomEntrySavePatch
        {
            private static void Postfix(SerializableRun save, bool isMultiplayer)
            {
                if (isMultiplayer && save.PreFinishedRoom == null &&
                    RoomEntry.Value is { Captured: false } entry && save.VisitedMapCoords.Count > 0 &&
                    save.VisitedMapCoords[^1].Equals(entry.Coordinates))
                {
                    entry.Captured = true;
                    M0LiveCoordinator.SaveHostRoomCheckpoint(RunManager.Instance, "RoomEntry", save);
                }
            }
        }

        [HarmonyPatch(typeof(RunManager), nameof(RunManager.LocalPlayerDisconnected))]
        private static class RunManagerLocalPlayerDisconnectedPatch
        {
            private static void Prefix(RunManager __instance, out NetClientGameService? __state)
            {
                __state = __instance.NetService as NetClientGameService;
            }

            private static void Postfix(NetErrorInfo info, NetClientGameService? __state)
            {
                if (__state != null) M0LiveCoordinator.OnClientLocalDisconnected(info.GetReason(), __state);
            }
        }

        [HarmonyPatch(typeof(NCharacterSelectScreen), nameof(NCharacterSelectScreen.OnSubmenuOpened))]
        private static class CharacterSelectOpenedPatch
        {
            private static void Postfix(NCharacterSelectScreen __instance)
            {
                if (__instance.Lobby != null)
                {
                    ActiveStartRunLobby = __instance.Lobby;
                    int maxPlayers = (int?)AccessTools.Field(typeof(StartRunLobby), "_maxPlayers")?.GetValue(__instance.Lobby) ?? -1;
                    string seats = string.Join(",", __instance.Lobby.Players.Select(p => $"{p.id}:{p.slotId}"));
                    M0LiveDiagnostics.WriteLine($"NCharacterSelectScreen.Opened lobbyNetId={__instance.Lobby.NetService.NetId} maxPlayers={maxPlayers} players={__instance.Lobby.Players.Count} seats=[{seats}]");
                    __instance.Lobby.PlayerConnected += _ => LogLobbyRoster(__instance.Lobby, "PlayerConnected");
                    __instance.Lobby.PlayerDisconnected += _ => LogLobbyRoster(__instance.Lobby, "PlayerDisconnected");
                }
            }
        }

        [HarmonyPatch(typeof(StartRunLobby), "TryAddPlayerInFirstAvailableSlot")]
        private static class StartRunLobbyAdmittedNamePatch
        {
            private static void Postfix(StartRunLobby __instance, StartRunLobbyPlayer? __result)
            {
                if (__result is { } player && __instance.NetService is NetHostGameService host)
                    LanPlayerIdentity.AdmitPeer(host, player.id);
            }
        }

        internal static void LogLobbyRoster(StartRunLobby lobby, string source)
        {
            int maxPlayers = (int?)AccessTools.Field(typeof(StartRunLobby), "_maxPlayers")?.GetValue(lobby) ?? -1;
            string seats = string.Join(",", lobby.Players.Select(p => $"{p.id}:{p.slotId}:{p.isReady}"));
            M0LiveDiagnostics.WriteLine($"Lobby.Roster source={source} maxPlayers={maxPlayers} count={lobby.Players.Count} seats=[{seats}]");
        }
        [HarmonyPatch(typeof(RunLobby), "OnConnectedToClientAsHost")]
        private static class RunLobbyClientConnectedPatch
        {
            private static void Postfix(ulong playerId)
            {
                M0LiveDiagnostics.WriteLine($"RunLobby.OnConnectedToClientAsHost playerId={playerId}");
                M0LiveCoordinator.OnHostClientConnected(playerId);
            }
        }

        [HarmonyPatch(typeof(RunLobby), "HandleClientRejoinRequestMessage")]
        private static class RunLobbyRejoinRequestPatch
        {
            private static bool Prefix(ClientRejoinRequestMessage message, ulong senderId, out bool __state)
            {
                M0LiveDiagnostics.WriteLine($"RunLobby.HandleClientRejoinRequestMessage.Begin senderId={senderId}");
                if (RunManager.Instance?.NetService is NetHostGameService hostService)
                {
                    __state = M0LiveCoordinator.TryAuthenticateRejoinRequest(senderId, hostService);
                    if (__state) LanPlayerIdentity.AdmitPeer(hostService, senderId);
                    return __state;
                }

                __state = true;
                return true;
            }

            private static void Postfix(ulong senderId, bool __state)
            {
                if (!__state)
                {
                    return;
                }

                if (RunManager.Instance?.NetService is NetHostGameService hostService)
                {
                    M0LiveCoordinator.SendHostRejoinSync(senderId, hostService);
                }
            }
        }

        [HarmonyPatch(typeof(RunLobby), "OnDisconnectedFromClientAsHost")]
        private static class RunLobbyClientDisconnectedPatch
        {
            private static void Postfix(ulong playerId, NetErrorInfo info)
            {
                M0LiveDiagnostics.WriteLine(
                    $"RunLobby.OnDisconnectedFromClientAsHost playerId={playerId} reason={info.GetReason()}");
                M0LiveCoordinator.OnHostClientDisconnected(playerId, info);
            }
        }

        [HarmonyPatch(typeof(SteamHost), nameof(SteamHost.SetHostIsClosed))]
        private static class SteamLobbyPrivacyPatch
        {
            private static void Postfix(bool isClosed)
            {
                M0LiveDiagnostics.WriteLine($"SteamHost.SetHostIsClosed isClosed={isClosed}");
            }
        }
    }
}
