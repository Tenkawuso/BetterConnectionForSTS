using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using BetterConnection.GameAdapter.Hydration;
using BetterConnection.GameAdapter.Wire;
using BetterConnection.Session;
using HarmonyLib;
using MegaCrit.Sts2.Core.CardSelection;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Monsters;
using MegaCrit.Sts2.Core.Models.Orbs;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;

namespace BetterConnection.GameAdapter
{
    /// <summary>
    /// Maps live STS2 combat entities, piles, RNG streams, and pending card selections
    /// into transport-independent BetterConnection.Session contracts.
    /// </summary>
    public static class CombatStateSnapshotMapper
    {
        private static readonly FieldInfo FabricatorLastSpawned = AccessTools.Field(typeof(Fabricator), "_lastSpawned");
        private static readonly FieldInfo DarkOrbEvokeValField = AccessTools.Field(typeof(DarkOrb), "_evokeVal");
        private static readonly FieldInfo GlassOrbPassiveValField = AccessTools.Field(typeof(GlassOrb), "_passiveVal");

        internal static M0OrbQueueDto CaptureOrbQueueDto(Player player)
        {
            var pcs = player.PlayerCombatState;
            var dto = new M0OrbQueueDto { Capacity = pcs?.OrbQueue.Capacity ?? 0 };
            if (pcs == null) return dto;

            foreach (OrbModel orb in pcs.OrbQueue.Orbs)
            {
                dto.Orbs.Add(new M0OrbDto
                {
                    ModelId = orb.Id.ToString(),
                    DarkEvokeVal = orb is DarkOrb dark ? (decimal?)DarkOrbEvokeValField?.GetValue(dark) : null,
                    GlassPassiveVal = orb is GlassOrb glass ? (decimal?)GlassOrbPassiveValField?.GetValue(glass) : null
                });
            }
            return dto;
        }

        internal static Dictionary<ulong, M0OrbQueueDto> CaptureOrbQueues(IEnumerable<Player> players)
        {
            var map = new Dictionary<ulong, M0OrbQueueDto>();
            foreach (Player player in players)
            {
                if (player.PlayerCombatState != null)
                {
                    map[player.NetId] = CaptureOrbQueueDto(player);
                }
            }
            return map;
        }

        internal static List<M0PowerDto> CaptureCombatPowers(Creature creature) =>
            creature.Powers.Select(power => new M0PowerDto
            {
                ModelId = power.Id.ToString(), Amount = power.Amount, AmountOnTurnStart = power.AmountOnTurnStart,
                ApplierId = power.Applier?.CombatId, TargetId = power.Target?.CombatId
            }).ToList();

        internal static string? CaptureLastFabricatedMonster(MonsterModel? monster) => monster is Fabricator
            ? (FabricatorLastSpawned.GetValue(monster) as MonsterModel)?.Id.ToString()
            : null;

        internal static void RestoreLastFabricatedMonster(MonsterModel monster, string? lastId)
        {
            if (monster is Fabricator && lastId != null)
            {
                FabricatorLastSpawned.SetValue(monster, ModelDb.GetById<MonsterModel>(ModelId.Deserialize(lastId)));
            }
        }

        internal static string CaptureCreatureIdentityDigest(CombatState state) => RecoveryPacket.Hash(JsonSerializer.SerializeToUtf8Bytes(new
        {
            Next = (uint)AccessTools.Field(typeof(CombatState), "_nextCreatureId").GetValue(state)!,
            Players = state.Players.Select(player => new { player.NetId, player.Creature.CombatId }).ToArray(),
            OrbQueues = state.Players.Select(player => new { player.NetId, Queue = CaptureOrbQueueDto(player) }).ToArray(),
            Creatures = state.Creatures.OrderBy(creature => creature.CombatId).Select(creature => new
            {
                creature.CombatId, creature.Side, creature.SlotName, ModelId = creature.ModelId.ToString(),
                Powers = CaptureCombatPowers(creature), LastFabricatedMonster = CaptureLastFabricatedMonster(creature.Monster)
            }).ToArray()
        }));

        public static CombatSeatStateSnapshot CaptureSeatState(Player player, int seatId)
        {
            if (player == null) throw new ArgumentNullException(nameof(player));
            var pcs = player.PlayerCombatState;
            if (pcs == null)
            {
                return new CombatSeatStateSnapshot(
                    seatId,
                    0,
                    0,
                    player.Creature?.Block ?? 0,
                    Array.Empty<CardCandidateDescriptor>(),
                    Array.Empty<CardCandidateDescriptor>(),
                    Array.Empty<CardCandidateDescriptor>(),
                    Array.Empty<CardCandidateDescriptor>());
            }

            return new CombatSeatStateSnapshot(
                seatId,
                pcs.Energy,
                pcs.MaxEnergy,
                player.Creature?.Block ?? 0,
                MapPile(pcs.Hand),
                MapPile(pcs.PlayPile),
                MapPile(pcs.DiscardPile),
                MapPile(pcs.DrawPile));
        }

        public static IReadOnlyList<CardCandidateDescriptor> CaptureHandCandidates(
            Player player,
            Func<CardModel, bool>? filter = null)
        {
            if (player?.PlayerCombatState?.Hand == null)
                return Array.Empty<CardCandidateDescriptor>();

            var result = new List<CardCandidateDescriptor>();
            var cards = player.PlayerCombatState.Hand.Cards;
            for (int i = 0; i < cards.Count; i++)
            {
                var card = cards[i];
                if (filter != null && !filter(card)) continue;
                result.Add(MapCard(card, i));
            }
            return result;
        }

        public static PendingChoiceSnapshot CreatePendingHandChoice(
            uint choiceId,
            long actionSeq,
            int seatId,
            string choiceKind,
            AbstractModel? source,
            CardSelectorPrefs prefs,
            IReadOnlyList<CardCandidateDescriptor> candidates)
        {
            uint sourceCombatId = 0;
            if (source is CardModel sourceCard && NetCombatCardDb.Instance != null)
            {
                NetCombatCardDb.Instance.TryGetCardId(sourceCard, out sourceCombatId);
            }

            return new PendingChoiceSnapshot(
                choiceId,
                actionSeq,
                seatId,
                choiceKind,
                sourceCombatId,
                source?.Id.ToString() ?? string.Empty,
                prefs.MinSelect,
                prefs.MaxSelect,
                prefs.RequireManualConfirmation,
                candidates);
        }

        public static IReadOnlyList<RngCounterSnapshot> CaptureCombatRngStreams(IRunState runState)
        {
            if (runState?.Rng == null) return Array.Empty<RngCounterSnapshot>();

            var rngSet = runState.Rng;
            return new[]
            {
                MapRng("Shuffle", rngSet.Shuffle.ToSerializable()),
                MapRng("CombatCardSelection", rngSet.CombatCardSelection.ToSerializable()),
                MapRng("CombatTargets", rngSet.CombatTargets.ToSerializable()),
                MapRng("CombatCardGeneration", rngSet.CombatCardGeneration.ToSerializable()),
                MapRng("MonsterAi", rngSet.MonsterAi.ToSerializable())
            };
        }

        private static IReadOnlyList<CardCandidateDescriptor> MapPile(CardPile pile)
        {
            if (pile?.Cards == null) return Array.Empty<CardCandidateDescriptor>();
            return pile.Cards.Select((c, idx) => MapCard(c, idx)).ToList();
        }

        private static CardCandidateDescriptor MapCard(CardModel card, int index)
        {
            uint combatCardId = 0;
            if (NetCombatCardDb.Instance != null)
            {
                NetCombatCardDb.Instance.TryGetCardId(card, out combatCardId);
            }

            return new CardCandidateDescriptor(
                combatCardId,
                card.Id.ToString(),
                index,
                card.IsUpgraded,
                card.EnergyCost.GetResolved());
        }

        private static RngCounterSnapshot MapRng(string name, SerializableRng rng) =>
            new RngCounterSnapshot(name, rng.counter, rng.state0, rng.state1, rng.state2, rng.state3);
    }
}
