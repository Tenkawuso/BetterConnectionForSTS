using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using System.Threading.Tasks;
using BetterConnection.GameAdapter.Diagnostics;
using HarmonyLib;
using MegaCrit.Sts2.Core.Assets;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Merchant;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves.Runs;

namespace BetterConnection.GameAdapter.Hydration;

internal sealed record MerchantOfferSnapshot(uint Id, int Cost, string? Item, bool OnSale);

internal sealed record MerchantSeatSnapshot(
    ulong NetId, int Gold, string Rng, string[] Deck, string[] Relics, string?[] Potions,
    MerchantOfferSnapshot[] Cards, MerchantOfferSnapshot[] RelicOffers,
    MerchantOfferSnapshot[] PotionOffers, MerchantOfferSnapshot? Removal);

internal sealed record MerchantRoomSnapshot(string Location, int NextRoomId, string Rng, MerchantSeatSnapshot[] Seats,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string?[]? Votes = null);

internal static class MerchantRoomRecovery
{
    private static readonly FieldInfo EntryPlayer = AccessTools.Field(typeof(MerchantEntry), "_player");
    private static readonly FieldInfo EntryCost = AccessTools.Field(typeof(MerchantEntry), "_cost");
    private static readonly MethodInfo DefaultCharacterCards = AccessTools.Method(typeof(MerchantInventory), "GetDefaultCharacterCardEntries");
    private static readonly MethodInfo DefaultColorlessCards = AccessTools.Method(typeof(MerchantInventory), "GetDefaultColorlessCardEntries");
    private static readonly MethodInfo SetCard = AccessTools.PropertySetter(typeof(MerchantCardEntry), nameof(MerchantCardEntry.CreationResult));
    private static readonly MethodInfo SetSale = AccessTools.PropertySetter(typeof(MerchantCardEntry), nameof(MerchantCardEntry.IsOnSale));
    private static readonly MethodInfo SetRelic = AccessTools.PropertySetter(typeof(MerchantRelicEntry), nameof(MerchantRelicEntry.Model));
    private static readonly MethodInfo SetPotion = AccessTools.PropertySetter(typeof(MerchantPotionEntry), nameof(MerchantPotionEntry.Model));
    private static readonly MethodInfo UpdateEntries = AccessTools.Method(typeof(MerchantInventory), "UpdateEntries");

    public static MerchantRoomSnapshot? Capture(RunManager manager, RunState state)
    {
        if (state.CurrentRoom is not MerchantRoom || state.RunLocation.roomId == null ||
            MerchantPurchases.HasHostPurchaseInFlight(manager.MerchantSynchronizer))
        {
            return null;
        }

        var seats = new List<MerchantSeatSnapshot>();
        foreach (Player player in state.Players)
        {
            MerchantInventory? inventory = manager.MerchantSynchronizer.GetInventoryFor(player);
            if (inventory == null || inventory.IsBlitzShop)
            {
                return null;
            }

            seats.Add(new MerchantSeatSnapshot(
                player.NetId, player.Gold, RecoveryPacket.Write(player.PlayerRng.ToSerializable().Serialize),
                player.Deck.Cards.Select(card => RecoveryPacket.Write(card.ToSerializable().Serialize)).ToArray(),
                player.Relics.Select(relic => RecoveryPacket.Write(relic.ToSerializable().Serialize)).ToArray(),
                player.PotionSlots.Select((potion, index) => potion == null ? null : RecoveryPacket.Write(potion.ToSerializable(index).Serialize)).ToArray(),
                inventory.CharacterCardEntries.Concat(inventory.ColorlessCardEntries).Select(card =>
                    CaptureOffer(card, card.CreationResult is { } result ? RecoveryPacket.Write(result.Card.ToSerializable().Serialize) : null, card.IsOnSale)).ToArray(),
                inventory.RelicEntries.Select(relic => CaptureOffer(relic, relic.Model?.Id.ToString())).ToArray(),
                inventory.PotionEntries.Select(potion => CaptureOffer(potion, potion.Model?.Id.ToString())).ToArray(),
                inventory.CardRemovalEntry is { } removal ? CaptureOffer(removal, removal.Used ? null : "available") : null));
        }

        // A shop remains the current room while some players have already voted on the map.
        var votes = MapRoomRecovery.CaptureVotes(manager.MapSelectionSynchronizer);
        return new MerchantRoomSnapshot(LocationKey(state), state.NextRoomId,
            RecoveryPacket.Write(state.Rng.ToSerializable().Serialize), seats.ToArray(),
            votes.Any(vote => vote != null) ? votes : null);
    }

    public static string LocationKey(RunState state) => RecoveryPacket.Write(state.RunLocation.Serialize);

    public static string OfferKey(MerchantEntry entry) => JsonSerializer.Serialize(entry switch
    {
        MerchantCardEntry card => CaptureOffer(card, card.CreationResult is { } result ? RecoveryPacket.Write(result.Card.ToSerializable().Serialize) : null, card.IsOnSale),
        MerchantRelicEntry relic => CaptureOffer(relic, relic.Model?.Id.ToString()),
        MerchantPotionEntry potion => CaptureOffer(potion, potion.Model?.Id.ToString()),
        _ => throw new InvalidOperationException("This shop purchase needs a separate choice or selection protocol.")
    });

    public static async Task<string> RestoreAsync(RunManager manager, RunState state, NRun runNode, MerchantRoomSnapshot snapshot)
    {
        var location = new RunLocation();
        location.Deserialize(RecoveryPacket.Read(snapshot.Location));
        if (location.roomId == null || location.mapLocation != state.MapLocation || snapshot.Seats.Length != state.Players.Count)
        {
            throw new InvalidOperationException("The host shop location or roster does not match the rejoined run.");
        }

        var inventories = state.Players.Select((player, index) => RestoreInventory(state, player, snapshot.Seats[index])).ToList();
        RecoveryPacket.PushRoom(manager, state, new MerchantRoom(), location.roomId, snapshot.NextRoomId);
        manager.MerchantSynchronizer.OnMerchantEntered(inventories);
        await PreloadManager.LoadRoomMerchantAssets();
        runNode.SetCurrentRoom(NStandardMerchantRoom.Create(state.Players));

        if (snapshot.Votes is { } votes)
        {
            MapRoomRecovery.RestoreVotes(manager.MapSelectionSynchronizer, votes);
            NMapScreen.Instance?.RefreshAllMapPointVotes();
        }

        MerchantRoomSnapshot restored = Capture(manager, state)
            ?? throw new InvalidOperationException("The reconstructed shop inventory could not be verified.");
        string digest = Digest(restored);
        if (digest != Digest(snapshot))
        {
            throw new InvalidOperationException("The reconstructed shop differs from the host snapshot.");
        }

        M0LiveDiagnostics.WriteLine($"Shop.Hydrated seats={restored.Seats.Length} location={state.RunLocation} digest={digest}");
        return digest;
    }

    public static string Digest(MerchantRoomSnapshot snapshot) => RecoveryPacket.Hash(JsonSerializer.SerializeToUtf8Bytes(snapshot));

    private static MerchantInventory RestoreInventory(RunState state, Player player, MerchantSeatSnapshot snapshot)
    {
        var characterCards = (List<MerchantCardEntry>)DefaultCharacterCards.Invoke(null, new object[] { player })!;
        var colorlessCards = (List<MerchantCardEntry>)DefaultColorlessCards.Invoke(null, new object[] { player })!;
        if (snapshot.NetId != player.NetId || snapshot.Cards.Length != characterCards.Count + colorlessCards.Count)
        {
            throw new InvalidOperationException("The host shop slots do not match the native inventory layout.");
        }

        foreach (var (entry, offer) in characterCards.Concat(colorlessCards).Zip(snapshot.Cards))
        {
            if (offer.Item != null)
            {
                var serialized = new SerializableCard();
                serialized.Deserialize(RecoveryPacket.Read(offer.Item));
                SetCard.Invoke(entry, new object[] { new CardCreationResult(state.LoadCard(serialized, player)) });
            }

            SetSale.Invoke(entry, new object[] { offer.OnSale });
            RestoreOffer(entry, offer);
        }

        var relics = snapshot.RelicOffers.Select(offer => RestoreItem<MerchantRelicEntry, RelicModel>(player, offer, SetRelic)).ToList();
        var potions = snapshot.PotionOffers.Select(offer => RestoreItem<MerchantPotionEntry, PotionModel>(player, offer, SetPotion)).ToList();
        MerchantCardRemovalEntry? removal = null;
        if (snapshot.Removal is { } removalOffer)
        {
            removal = new MerchantCardRemovalEntry(player);
            if (removalOffer.Item == null) removal.SetUsed();
            RestoreOffer(removal, removalOffer);
        }

        var inventory = new MerchantInventory(player, characterCards, colorlessCards, relics, potions, removal, new List<BlitzMerchantEntry>());
        var updateEntries = (Action<PurchaseStatus, MerchantEntry>)UpdateEntries.CreateDelegate(typeof(Action<PurchaseStatus, MerchantEntry>), inventory);
        foreach (MerchantEntry entry in inventory.AllEntries)
        {
            entry.PurchaseCompleted += updateEntries;
        }

        return inventory;
    }

    private static TEntry RestoreItem<TEntry, TModel>(Player player, MerchantOfferSnapshot offer, MethodInfo setter)
        where TEntry : MerchantEntry
        where TModel : AbstractModel
    {
        // On the pinned build these slots have only a player and a model. Their constructors roll a price
        // or draw stock from the grab bag, so restore the fields directly and preserve the saved RNG.
        var entry = (TEntry)RuntimeHelpers.GetUninitializedObject(typeof(TEntry));
        EntryPlayer.SetValue(entry, player);
        if (offer.Item != null)
        {
            TModel model = ModelDb.GetById<TModel>(ModelId.Deserialize(offer.Item));
            object mutableModel = model switch
            {
                RelicModel relic => relic.ToMutable(),
                PotionModel potion => potion.ToMutable(),
                _ => throw new InvalidOperationException("Unsupported merchant offer model.")
            };
            setter.Invoke(entry, new[] { mutableModel });
        }

        RestoreOffer(entry, offer);
        return entry;
    }

    private static MerchantOfferSnapshot CaptureOffer(MerchantEntry entry, string? item, bool onSale = false) =>
        new MerchantOfferSnapshot(entry.Id ?? throw new InvalidOperationException("Merchant offer has no native ID."), entry.Cost, item, onSale);

    private static void RestoreOffer(MerchantEntry entry, MerchantOfferSnapshot offer)
    {
        entry.Id = offer.Id;
        EntryCost.SetValue(entry, offer.Cost);
    }

}
