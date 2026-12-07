using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Tasks;
using BetterConnection.GameAdapter.Diagnostics;
using HarmonyLib;
using MegaCrit.Sts2.Core.Assets;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;

namespace BetterConnection.GameAdapter.Hydration;

internal sealed record RestSiteSeatSnapshot(ulong NetId, string[] Options, uint? Chosen, bool Complete, int CurrentHp, string[] Deck);
internal sealed record RestSiteSnapshot(string Location, int NextRoomId, RestSiteSeatSnapshot[] Seats);

internal static class RestSiteRecovery
{
    private static readonly ConditionalWeakTable<RestSiteSynchronizer, List<Task<bool>>> Choices = new();
    private static readonly FieldInfo SitesField = AccessTools.Field(typeof(RestSiteSynchronizer), "_restSites");
    private static readonly Type PlayerSite = AccessTools.Inner(typeof(RestSiteSynchronizer), "PlayerRestSite");
    private static readonly FieldInfo ChosenField = AccessTools.Field(PlayerSite, "lastChosenOptionIndex");
    private static readonly FieldInfo CompletionField = AccessTools.Field(PlayerSite, "completionTaskSource");
    private static readonly FieldInfo OptionsField = AccessTools.Field(PlayerSite, "options");

    [HarmonyPatch(typeof(RestSiteSynchronizer), "ChooseOption")]
    private static class NativeRestChoicePatch
    {
        private static bool Prefix(RestSiteSynchronizer __instance, Player __0, int __1, ref Task<bool> __result)
        {
            if (RunManager.Instance?.DebugOnlyGetState() is not { CurrentRoom: RestSiteRoom } run ||
                CanChoose(__instance, run, __0, __1))
            {
                return true;
            }

            __result = Task.FromResult(false);
            return false;
        }

        private static void Postfix(RestSiteSynchronizer __instance, Task<bool> __result)
        {
            if (RunManager.Instance?.NetService is NetHostGameService && !__result.IsCompleted)
            {
                Choices.GetValue(__instance, _ => new List<Task<bool>>()).Add(__result);
            }
        }
    }

    [HarmonyPatch(typeof(RestSiteSynchronizer), nameof(RestSiteSynchronizer.ChooseLocalOption))]
    private static class LocalRestChoicePatch
    {
        private static bool Prefix(RestSiteSynchronizer __instance, int __0, ref Task<bool> __result)
        {
            var manager = RunManager.Instance;
            if (manager.DebugOnlyGetState() is not { CurrentRoom: RestSiteRoom } run ||
                run.GetPlayer(manager.NetService.NetId) is not { } player || CanChoose(__instance, run, player, __0))
            {
                return true;
            }

            M0LiveDiagnostics.WriteLine($"RestSite.LocalChoiceBlocked player={player.NetId}");
            __result = Task.FromResult(false);
            return false;
        }
    }

    [HarmonyPatch(typeof(RestSiteSynchronizer), "OnPeerDisconnected")]
    private static class PreserveRestSitePeerOnDisconnectPatch
    {
        private static bool Prefix(ulong __0)
        {
            if (!M0LiveCoordinator.ShouldPreserveDisconnectedPeer(__0))
            {
                return true;
            }

            M0LiveDiagnostics.WriteLine($"RestSite.PeerDisconnectPreserved peer={__0}");
            return false;
        }
    }

    [HarmonyPatch(typeof(NRestSiteRoom), "ShowProceedButton")]
    private static class RestSiteProceedMapTravelPatch
    {
        private static void Postfix(NRestSiteRoom __instance)
        {
            if (ReferenceEquals(NRestSiteRoom.Instance, __instance) && __instance.Options.Count == 0)
            {
                EnsureMapTravelEnabledIfRestComplete();
            }
        }
    }

    [HarmonyPatch(typeof(NMapScreen), nameof(NMapScreen.Open))]
    private static class MapScreenOpenInRestSitePatch
    {
        private static void Postfix() => EnsureMapTravelEnabledIfRestComplete();
    }

    public static RestSiteSnapshot? Capture(RunManager manager, RunState state)
    {
        if (state.CurrentRoom is not RestSiteRoom || state.RunLocation.roomId == null) return null;

        RestSiteSynchronizer synchronizer = manager.RestSiteSynchronizer;
        if (Choices.TryGetValue(synchronizer, out var choices))
        {
            choices.RemoveAll(task => task.IsCompleted);
            if (choices.Count > 0) return null;
        }

        var sites = (IList)SitesField.GetValue(synchronizer)!;
        if (sites.Count != state.Players.Count) return null;

        RestSiteSeatSnapshot[] seats = state.Players.Select((player, index) => new RestSiteSeatSnapshot(player.NetId,
            GetOptionIds(synchronizer, player), (uint?)ChosenField.GetValue(sites[index]),
            GetCompletion(sites[index]!).Task.IsCompletedSuccessfully, player.Creature.CurrentHp,
            player.Deck.Cards.Select(card => RecoveryPacket.Write(card.ToSerializable().Serialize)).ToArray())).ToArray();
        return new RestSiteSnapshot(RecoveryPacket.Write(state.RunLocation.Serialize), state.NextRoomId, seats);
    }

    public static async Task<string> RestoreAsync(RunManager manager, RunState state, RestSiteSnapshot snapshot, ulong localNetId)
    {
        var location = new RunLocation();
        location.Deserialize(RecoveryPacket.Read(snapshot.Location));
        if (location.roomId == null || location.mapLocation != state.MapLocation ||
            !state.Players.Select(player => player.NetId).SequenceEqual(snapshot.Seats.Select(seat => seat.NetId)))
        {
            throw new InvalidOperationException("The host rest site location or roster does not match the rejoined run.");
        }

        var room = new RestSiteRoom();
        RecoveryPacket.PushRoom(manager, state, room, location.roomId, snapshot.NextRoomId);
        var synchronizer = manager.RestSiteSynchronizer;
        synchronizer.BeginRestSite();
        var sites = (IList)SitesField.GetValue(synchronizer)!;
        for (int index = 0; index < state.Players.Count; index++)
        {
            RestSiteSeatSnapshot saved = snapshot.Seats[index];
            object site = sites[index]!;
            if (saved.Complete && saved.Options.Length == 0)
            {
                ((IList)OptionsField.GetValue(site)!).Clear();
            }
            else if (!GetOptionIds(synchronizer, state.Players[index]).SequenceEqual(saved.Options))
            {
                throw new InvalidOperationException($"The regenerated rest options differ for player {saved.NetId}.");
            }

            ChosenField.SetValue(site, saved.Chosen);
            if (saved.Complete) GetCompletion(site).TrySetResult();
        }

        await PreloadManager.LoadRoomRestSite(state.Act, room.Options);
        AccessTools.Method(typeof(RestSiteRoom), "ShowRoomNode").Invoke(room, new object[] { state });

        var localSeat = snapshot.Seats.Single(seat => seat.NetId == localNetId);
        if (localSeat.Complete && NRestSiteRoom.Instance is { } view)
        {
            AccessTools.Method(typeof(NRestSiteRoom), "DisableOptions").Invoke(view, null);
            AccessTools.Method(typeof(NRestSiteRoom), "ShowProceedButton").Invoke(view, null);
        }

        var restored = Capture(manager, state) ?? throw new InvalidOperationException("The restored rest site could not be verified.");
        string digest = Digest(restored);
        if (digest != Digest(snapshot)) throw new InvalidOperationException("The restored rest site differs from the host snapshot.");

        M0LiveDiagnostics.WriteLine($"RestSite.Hydrated seats={restored.Seats.Length} completed={localSeat.Complete} digest={digest}");
        return digest;
    }

    public static string Digest(RestSiteSnapshot snapshot) => RecoveryPacket.Hash(JsonSerializer.SerializeToUtf8Bytes(snapshot));

    private static string[] GetOptionIds(RestSiteSynchronizer synchronizer, Player player) =>
        synchronizer.GetOptionsForPlayer(player).Select(option => option.OptionId).ToArray();

    private static void EnsureMapTravelEnabledIfRestComplete()
    {
        RunManager? manager = RunManager.Instance;
        if (manager?.DebugOnlyGetState() is not { CurrentRoom: RestSiteRoom } run ||
            RoomInputGate.IsPaused(manager, run) ||
            manager.RestSiteSynchronizer == null ||
            manager.RestSiteSynchronizer.GetLocalOptions().Count > 0 ||
            NMapScreen.Instance is not { IsTravelEnabled: false } mapScreen)
        {
            return;
        }

        mapScreen.SetTravelEnabled(true);
        M0LiveDiagnostics.WriteLine($"RestSite.MapTravelEnabled travelEnabled={mapScreen.IsTravelEnabled}");
    }

    private static bool CanChoose(RestSiteSynchronizer synchronizer, RunState run, Player player, int? optionIndex = null)
    {
        if (RoomInputGate.IsPaused(RunManager.Instance, run))
        {
            return false;
        }

        // Vanilla ChooseOption sets lastChosenOptionIndex before awaiting OnSelect(); cancelling Smith
        // leaves it non-null, and multi-use relics leave additional options after the first pick.
        var sites = (IList)SitesField.GetValue(synchronizer)!;
        int slotIndex = run.GetPlayerSlotIndex(player);
        if (slotIndex < 0 || slotIndex >= sites.Count)
        {
            return false;
        }

        object site = sites[slotIndex]!;
        if (GetCompletion(site).Task.IsCompleted)
        {
            return false;
        }

        var options = (IList)OptionsField.GetValue(site)!;
        return optionIndex is not int index || (index >= 0 && index < options.Count);
    }

    private static TaskCompletionSource GetCompletion(object site) => (TaskCompletionSource)CompletionField.GetValue(site)!;
}
