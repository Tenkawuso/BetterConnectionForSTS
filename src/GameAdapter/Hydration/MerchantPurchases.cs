using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using BetterConnection.GameAdapter.Diagnostics;
using BetterConnection.GameAdapter.Wire;
using BetterConnection.Session;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Merchant;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;

namespace BetterConnection.GameAdapter.Hydration;

internal static class MerchantPurchases
{
    public const string ActionKind = "MerchantPurchase";

    private sealed class ClientPurchases
    {
        public TaskCompletionSource<bool>? Pending { get; set; }
        public long PendingSeq { get; set; }
        public HashSet<(ulong Buyer, long Sequence)> Applied { get; } = new();
    }

    private sealed class HostPurchases
    {
        public bool ProcessingRequest { get; set; }
        public List<Task<bool>> NativePurchases { get; } = new();
    }

    private static readonly ConditionalWeakTable<NetClientGameService, ClientPurchases> Clients = new();
    private static readonly ConditionalWeakTable<MerchantSynchronizer, HostPurchases> Hosts = new();

    public static bool HasHostPurchaseInFlight(MerchantSynchronizer synchronizer)
    {
        if (!Hosts.TryGetValue(synchronizer, out var host)) return false;
        host.NativePurchases.RemoveAll(task => task.IsCompleted);
        return host.ProcessingRequest || host.NativePurchases.Count > 0;
    }

    [HarmonyPatch(typeof(MerchantSynchronizer), nameof(MerchantSynchronizer.PurchaseLocalEntry))]
    private static class LocalPurchasePatch
    {
        private static bool Prefix(MerchantSynchronizer __instance, MerchantEntry entry, ref Task<bool> __result)
        {
            RunManager manager = RunManager.Instance;
            if (manager.MerchantSynchronizer != __instance || manager.DebugOnlyGetState() is not { CurrentRoom: MerchantRoom } state)
            {
                return true;
            }

            if (RoomInputGate.IsPaused(manager, state) || M0LiveCoordinator.IsHydratingClientCombat || HasHostPurchaseInFlight(__instance))
            {
                __result = Task.FromResult(false);
                return false;
            }

            if (manager.NetService is not NetClientGameService client || !Supports(entry)) return true;

            __result = RequestAsync(client, state, __instance.GetLocalInventory(), entry);
            return false;
        }
    }

    [HarmonyPatch(typeof(MapSelectionSynchronizer), "PlayerVotedForMapCoord")]
    private static class PausedMapChoicePatch
    {
        private static bool Prefix()
        {
            RunManager manager = RunManager.Instance;
            return manager.DebugOnlyGetState() is not { } state || !RoomInputGate.IsPaused(manager, state);
        }
    }

    // The game broadcasts votes before executing them. Suppressing a vote only on the
    // host loses it permanently. Keep native tallying and defer only the host's move.
    [HarmonyPatch(typeof(MapSelectionSynchronizer), "MoveToMapCoord")]
    private static class ShopTravelPatch
    {
        private static bool Prefix(MapSelectionSynchronizer __instance)
        {
            var manager = RunManager.Instance;
            if (manager.NetService is not NetHostGameService host || manager.MapSelectionSynchronizer != __instance ||
                manager.DebugOnlyGetState() is not { CurrentRoom: MerchantRoom room } state ||
                !HasHostPurchaseInFlight(manager.MerchantSynchronizer)) return true;

            M0LiveDiagnostics.WriteLine("Shop.TravelDeferred pendingPurchase=True");
            _ = TaskHelper.RunSafely(ResumeAsync(host, state, room, __instance, __instance.MapGenerationCount));
            return false;
        }

        private static async Task ResumeAsync(NetHostGameService host, RunState state, MerchantRoom room,
            MapSelectionSynchronizer sync, int generation)
        {
            while (true)
            {
                await Task.Delay(50);
                var manager = RunManager.Instance;
                if (manager?.NetService != host || manager.DebugOnlyGetState() != state || state.CurrentRoom != room ||
                    manager.MapSelectionSynchronizer != sync || sync.MapGenerationCount != generation) return;
                if (RoomInputGate.IsPaused(manager, state) || HasHostPurchaseInFlight(manager.MerchantSynchronizer)) continue;

                M0LiveDiagnostics.WriteLine("Shop.TravelResumed");
                AccessTools.Method(typeof(MapSelectionSynchronizer), "MoveToMapCoord").Invoke(sync, null);
                return;
            }
        }
    }

    internal static void TrackNativePurchase(MerchantSynchronizer synchronizer, Task<bool> task) =>
        Hosts.GetValue(synchronizer, _ => new HostPurchases()).NativePurchases.Add(task);

    // A native transaction can still be active for an item that opens a selection window.
    [HarmonyPatch(typeof(MerchantSynchronizer), "PurchaseEntry")]
    private static class NativePurchaseTrackingPatch
    {
        private static void Postfix(MerchantSynchronizer __instance, Task<bool> __result)
        {
            if (RunManager.Instance.NetService is NetHostGameService && !__result.IsCompleted)
            {
                TrackNativePurchase(__instance, __result);
            }
        }
    }

    private static bool Supports(MerchantEntry? entry) => entry is MerchantCardEntry or MerchantRelicEntry or MerchantPotionEntry;

    private static async Task<bool> RequestAsync(NetClientGameService client, RunState state, MerchantInventory inventory, MerchantEntry entry)
    {
        if (entry.Id is not uint id || entry.Player.NetId != client.NetId || !inventory.TryBeginPurchase()) return false;

        ClientPurchases purchases = Clients.GetValue(client, _ => new ClientPurchases());
        try
        {
            var request = M0LiveCoordinator.PrepareMerchantPurchase(client, id, MerchantRoomRecovery.LocationKey(state), MerchantRoomRecovery.OfferKey(entry));
            if (request == null) return false;

            if (M0LiveDiagnostics.ArmDropBeforeAcceptOnce)
            {
                M0LiveDiagnostics.ArmDropBeforeAcceptOnce = false;
                M0LiveDiagnostics.WriteLine($"FaultInjection.ShopDropBeforeAccept seq={request.ClientActionSeq} offer={id}");
                client.NetClient?.DisconnectFromHost(NetError.Timeout, false);
                return false;
            }

            purchases.Pending = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            purchases.PendingSeq = request.ClientActionSeq;
            if (!M0SidebandChannel.SendToHost(client, M0SidebandKind.ActionEnvelope, request)) return false;

            return await purchases.Pending.Task.WaitAsync(TimeSpan.FromSeconds(15));
        }
        catch (TimeoutException)
        {
            if (client.IsConnected && RunManager.Instance.NetService == client)
            {
                M0LiveDiagnostics.WriteLine($"Shop.ClientPurchaseResultTimeout seq={purchases.PendingSeq}");
                client.NetClient?.DisconnectFromHost(NetError.Timeout, false);
            }
            return false;
        }
        finally
        {
            purchases.Pending = null;
            inventory.EndPurchase();
        }
    }

    public static async Task HandleRequestAsync(NetHostGameService host, ulong senderId, M0ActionEnvelopePayload request)
    {
        RunManager manager = RunManager.Instance;
        if (request.MerchantOfferId is not uint offerId || request.MerchantOfferKey is not { } offerKey ||
            manager.DebugOnlyGetState() is not { CurrentRoom: MerchantRoom } state ||
            request.MerchantLocation != MerchantRoomRecovery.LocationKey(state) || state.GetPlayer(senderId) is not { } player)
        {
            return;
        }

        var synchronizer = manager.MerchantSynchronizer;
        var inventory = synchronizer.GetInventoryFor(player);
        MerchantEntry? entry = inventory.AllEntries.FirstOrDefault(offer => offer.Id == offerId);
        bool canStart = Supports(entry) && MerchantRoomRecovery.OfferKey(entry!) == offerKey && !HasHostPurchaseInFlight(synchronizer);
        var submission = M0LiveCoordinator.ReserveMerchantPurchase(senderId, request, canStart);
        if (submission?.Record is not { } record)
        {
            SendToBuyer(host, senderId, request, false, false, player.Gold);
            return;
        }

        if (submission.WasDuplicate)
        {
            M0LiveDiagnostics.WriteLine($"Shop.DuplicateBlocked sender={senderId} seq={request.ClientActionSeq} status={record.Status}");
            SendToBuyer(host, senderId, request, record.Status == ActionExecutionStatus.Completed, false, player.Gold);
            return;
        }

        HostPurchases purchases = Hosts.GetValue(synchronizer, _ => new HostPurchases());
        purchases.ProcessingRequest = true;
        int goldBefore = player.Gold;
        bool purchased = false;
        try
        {
            purchased = await inventory.TryPurchaseEntryWithIdUnsynchronized(offerId);
        }
        finally
        {
            purchases.ProcessingRequest = false;
            M0LiveCoordinator.CompleteMerchantPurchase(senderId, record, purchased);
        }

        M0LiveDiagnostics.WriteLine($"Shop.HostSettled sender={senderId} seq={request.ClientActionSeq} offer={offerId} purchased={purchased} goldBefore={goldBefore} goldAfter={player.Gold}");
        if (purchased && M0LiveDiagnostics.ArmDropAfterAcceptOnce)
        {
            M0LiveDiagnostics.ArmDropAfterAcceptOnce = false;
            M0LiveDiagnostics.WriteLine($"FaultInjection.ShopDropAfterAccept sender={senderId} seq={request.ClientActionSeq} offer={offerId}");
            host.DisconnectClient(senderId, NetError.Timeout, false);
        }
        else
        {
            SendToBuyer(host, senderId, request, purchased, true, player.Gold);
        }

        foreach (ulong peerId in state.Players.Select(other => other.NetId))
        {
            if (peerId == senderId || peerId == host.NetId || !M0LiveCoordinator.IsVerifiedHostPeer(peerId)) continue;
            M0SidebandChannel.SendToClient(host, peerId, M0SidebandKind.MerchantPurchaseResult,
                ToResult(senderId, request, purchased, true, player.Gold));
        }
    }

    public static async Task HandleResultAsync(NetClientGameService client, MerchantPurchaseResult result)
    {
        RunManager manager = RunManager.Instance;
        if (manager.DebugOnlyGetState() is not { CurrentRoom: MerchantRoom } state ||
            result.Location != MerchantRoomRecovery.LocationKey(state) || state.GetPlayer(result.BuyerNetId) is not { } player ||
            (result.BuyerNetId == client.NetId && !M0LiveCoordinator.IsCurrentClientGeneration(client, result.ConnectionGeneration)))
        {
            return;
        }

        ClientPurchases purchases = Clients.GetValue(client, _ => new ClientPurchases());
        var key = (result.BuyerNetId, result.ClientActionSeq);
        if (result.Apply && purchases.Applied.Add(key))
        {
            var inventory = manager.MerchantSynchronizer.GetInventoryFor(player);
            MerchantEntry? entry = inventory.AllEntries.FirstOrDefault(offer => offer.Id == result.OfferId);
            if (!Supports(entry) || MerchantRoomRecovery.OfferKey(entry!) != result.OfferKey)
            {
                M0LiveDiagnostics.WriteLine($"Shop.ClientPurchaseDiverged buyer={result.BuyerNetId} seq={result.ClientActionSeq} reason=offer");
                client.NetClient?.DisconnectFromHost(NetError.Timeout, false);
                return;
            }

            bool purchased = await inventory.TryPurchaseEntryWithIdUnsynchronized(result.OfferId);
            if (purchased != result.Purchased || player.Gold != result.GoldAfter)
            {
                M0LiveDiagnostics.WriteLine($"Shop.ClientPurchaseDiverged buyer={result.BuyerNetId} seq={result.ClientActionSeq} gold={player.Gold} hostGold={result.GoldAfter}");
                client.NetClient?.DisconnectFromHost(NetError.Timeout, false);
                return;
            }

            M0LiveDiagnostics.WriteLine($"Shop.ClientSettled buyer={result.BuyerNetId} seq={result.ClientActionSeq} offer={result.OfferId} purchased={purchased} goldAfter={player.Gold}");
        }

        if (result.BuyerNetId == client.NetId)
        {
            M0LiveCoordinator.ConfirmMerchantPurchase(result.BuyerNetId, result.ClientActionSeq);
            if (purchases.PendingSeq == result.ClientActionSeq)
            {
                purchases.Pending?.TrySetResult(result.Purchased);
            }
        }
    }

    private static void SendToBuyer(NetHostGameService host, ulong buyer, M0ActionEnvelopePayload request, bool purchased, bool apply, int goldAfter) =>
        M0SidebandChannel.SendToClient(host, buyer, M0SidebandKind.MerchantPurchaseResult, ToResult(buyer, request, purchased, apply, goldAfter));

    private static MerchantPurchaseResult ToResult(ulong buyer, M0ActionEnvelopePayload request, bool purchased, bool apply, int goldAfter) =>
        new MerchantPurchaseResult(buyer, request.ClientActionSeq, request.ConnectionGeneration, request.MerchantOfferId!.Value,
            request.MerchantLocation!, request.MerchantOfferKey!, purchased, apply, goldAfter);
}
