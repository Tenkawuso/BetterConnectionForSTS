using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using BetterConnection.GameAdapter.Hydration;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Nodes.Rewards;
using MegaCrit.Sts2.Core.Nodes.Screens;
using MegaCrit.Sts2.Core.Nodes.Screens.CardSelection;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Runs;

namespace BetterConnection.GameAdapter.Diagnostics;

internal static class RewardFixtureDiagnostics
{
    public static bool Enabled { get; set; }
    private static WeakReference<NRewardsScreen>? _screen;

    public static void TraceSet(RewardsSetSynchronizer synchronizer, RewardsSet set)
    {
        if (!Enabled) return;

        string offers = string.Join(",", set.Rewards.Select(reward =>
            $"{Describe(reward)}/{reward.IsPopulated}/{reward.SuccessfullySelected}"));
        string ids = string.Join(",", synchronizer.GetNextRewardIds());
        M0LiveDiagnostics.WriteLine($"Rewards.FixtureSet player={set.Player.NetId} setId={set.Id} offers={offers} nextIds={ids}");
    }

    private static string Describe(Reward reward) => reward switch
    {
        GoldReward gold => $"Gold({gold.Amount})",
        PotionReward potion => $"Potion({potion.Potion?.Id})",
        RelicReward relic => $"Relic({relic.Relic?.Id})",
        CardReward cards => $"Cards({string.Join("+", cards.Cards.Select(card => card.Id))})",
        _ => reward.GetType().Name
    };

    public static void DumpRoom()
    {
        RunManager manager = RunManager.Instance;
        if (manager.DebugOnlyGetState() is not { } state || RewardRoomRecovery.Capture(manager, state) is not { } room) return;

        M0LiveDiagnostics.WriteLine($"Rewards.FixtureDigest value={RewardRoomRecovery.Digest(room)}");
        M0LiveDiagnostics.WriteLine($"Rewards.FixtureRoom location={state.RunLocation} nextRoom={room.NextRoomId} room={RecoveryPacket.Hash(Convert.FromBase64String(room.Room))}");
        foreach (var set in room.Sets)
        {
            string selected = string.Join(",", set.Offers.Select(offer => offer.Selected));
            int deck = state.GetPlayer(set.NetId)?.Deck.Cards.Count ?? -1;
            M0LiveDiagnostics.WriteLine($"Rewards.FixtureSeat player={set.NetId} gold={set.Gold} set={set.Id} selected={selected} deck={deck}");
            M0LiveDiagnostics.WriteLine($"Rewards.FixtureDetails player={set.NetId} nextId={set.NextId} playerDigest={set.PlayerDigest} offers={RecoveryPacket.Hash(JsonSerializer.SerializeToUtf8Bytes(set.Offers))}");
        }
    }

    public static void ClaimReward(bool gold)
    {
        if (_screen == null || !_screen.TryGetTarget(out var screen) || !GodotObject.IsInstanceValid(screen)) return;

        var buttons = (List<Control>)AccessTools.Field(typeof(NRewardsScreen), "_rewardButtons").GetValue(screen)!;
        var first = buttons.OfType<NRewardButton>().FirstOrDefault(button => gold ? button.Reward is GoldReward : button.Reward is CardReward);
        string label = gold ? "Gold" : "Card";
        M0LiveDiagnostics.WriteLine($"Rewards.Fixture{label}Button available={first != null}");
        if (first != null)
        {
            var claim = (Task)AccessTools.Method(typeof(NRewardButton), "GetReward").Invoke(first, null)!;
            _ = TaskHelper.RunSafely(claim);
        }
    }

    public static void ChooseCard(int index)
    {
        if (NOverlayStack.Instance?.Peek() is not NCardRewardSelectionScreen screen ||
            AccessTools.Field(typeof(NCardRewardSelectionScreen), "_options").GetValue(screen) is not IReadOnlyList<CardCreationResult> cards ||
            index < 0 || index >= cards.Count)
        {
            return;
        }

        var card = cards[index].Card;
        object? holder = AccessTools.Method(typeof(NCardRewardSelectionScreen), "GetCardHolder").Invoke(screen, new object[] { card });
        if (holder != null)
        {
            AccessTools.Method(typeof(NCardRewardSelectionScreen), "SelectCard").Invoke(screen, new[] { holder });
            M0LiveDiagnostics.WriteLine($"Rewards.FixtureCardChosen card={card.Id} index={index}");
        }
    }

    [HarmonyPatch(typeof(NRewardsScreen), nameof(NRewardsScreen.ShowScreen))]
    private static class ShowRewardsScreenPatch
    {
        private static void Postfix(RewardsSet __0, NRewardsScreen __result)
        {
            if (Enabled && __result != null)
            {
                _screen = new WeakReference<NRewardsScreen>(__result);
                M0LiveDiagnostics.WriteLine($"Rewards.FixtureScreen player={__0.Player.NetId} setId={__0.Id} count={__0.Rewards.Count}");
            }
        }
    }
}
