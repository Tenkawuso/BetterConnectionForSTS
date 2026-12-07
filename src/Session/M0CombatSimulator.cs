using System;
using System.Collections.Generic;
using System.Linq;

namespace BetterConnection.Session
{
    /// <summary>
    /// Deterministic PRNG stream matching STS2 SerializableRng state+counter semantics
    /// for M0 verification of RNG reproducibility across disconnect/reconnect.
    /// </summary>
    public sealed class DeterministicRngStream
    {
        public DeterministicRngStream(string streamName, ulong seed)
        {
            StreamName = streamName ?? throw new ArgumentNullException(nameof(streamName));
            State0 = SplitMix64(ref seed);
            State1 = SplitMix64(ref seed);
            State2 = SplitMix64(ref seed);
            State3 = SplitMix64(ref seed);
            Counter = 0;
        }

        private DeterministicRngStream(string streamName, int counter, ulong s0, ulong s1, ulong s2, ulong s3)
        {
            StreamName = streamName;
            Counter = counter;
            State0 = s0;
            State1 = s1;
            State2 = s2;
            State3 = s3;
        }

        public string StreamName { get; }
        public int Counter { get; private set; }
        public ulong State0 { get; private set; }
        public ulong State1 { get; private set; }
        public ulong State2 { get; private set; }
        public ulong State3 { get; private set; }

        public int NextInt(int maxExclusive)
        {
            if (maxExclusive <= 0) throw new ArgumentOutOfRangeException(nameof(maxExclusive));
            ulong value = NextUInt64();
            return (int)(value % (ulong)maxExclusive);
        }

        public RngCounterSnapshot ToSnapshot() =>
            new RngCounterSnapshot(StreamName, Counter, State0, State1, State2, State3);

        public static DeterministicRngStream FromSnapshot(RngCounterSnapshot snapshot)
        {
            if (snapshot == null) throw new ArgumentNullException(nameof(snapshot));
            return new DeterministicRngStream(
                snapshot.StreamName,
                snapshot.Counter,
                snapshot.State0,
                snapshot.State1,
                snapshot.State2,
                snapshot.State3);
        }

        private ulong NextUInt64()
        {
            ulong result = RotateLeft(State1 * 5UL, 7) * 9UL;
            ulong t = State1 << 17;

            State2 ^= State0;
            State3 ^= State1;
            State1 ^= State2;
            State0 ^= State3;
            State2 ^= t;
            State3 = RotateLeft(State3, 45);
            Counter++;
            return result;
        }

        private static ulong RotateLeft(ulong value, int shift) =>
            (value << shift) | (value >> (64 - shift));

        private static ulong SplitMix64(ref ulong state)
        {
            ulong z = state += 0x9E3779B97F4A7C15UL;
            z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
            z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
            return z ^ (z >> 31);
        }
    }

    /// <summary>Mutable card instance inside the M0 combat simulator.</summary>
    public sealed class SimCardInstance
    {
        public SimCardInstance(
            uint combatCardId,
            string modelId,
            int energyCost,
            bool upgraded,
            bool requiresDiscardChoice,
            int blockAmount,
            int drawCards,
            bool usesRandomTargetOrRoll)
        {
            CombatCardId = combatCardId;
            ModelId = modelId ?? throw new ArgumentNullException(nameof(modelId));
            EnergyCost = energyCost;
            Upgraded = upgraded;
            RequiresDiscardChoice = requiresDiscardChoice;
            BlockAmount = blockAmount;
            DrawCards = drawCards;
            UsesRandomTargetOrRoll = usesRandomTargetOrRoll;
        }

        public uint CombatCardId { get; }
        public string ModelId { get; }
        public int EnergyCost { get; }
        public bool Upgraded { get; }
        public bool RequiresDiscardChoice { get; }
        public int BlockAmount { get; }
        public int DrawCards { get; }
        public bool UsesRandomTargetOrRoll { get; }

        public CardCandidateDescriptor ToDescriptor(int index) =>
            new CardCandidateDescriptor(CombatCardId, ModelId, index, Upgraded, EnergyCost);
    }

    /// <summary>
    /// Faithful M0 simulation of STS2 PlayCardAction -> SpendResources -> AddDuringManualCardPlay ->
    /// CardSelectCmd.FromHandForDiscard -> CardCmd.Discard -> MoveToDiscard lifecycle.
    /// </summary>
    public sealed class M0CombatSimulator
    {
        private readonly Dictionary<int, SeatState> _seats = new Dictionary<int, SeatState>();
        private readonly Dictionary<string, DeterministicRngStream> _rngs = new Dictionary<string, DeterministicRngStream>(StringComparer.Ordinal);
        private readonly Dictionary<(int SeatId, long ClientActionSeq), ActionSettlementRecord> _records =
            new Dictionary<(int, long), ActionSettlementRecord>();

        private uint _nextHostActionId = 1;
        private uint _nextChoiceId = 1;
        private PendingChoiceContext? _activeChoice;

        public M0CombatSimulator(string combatId, ulong seed)
        {
            CombatId = combatId ?? throw new ArgumentNullException(nameof(combatId));
            _rngs["Shuffle"] = new DeterministicRngStream("Shuffle", seed ^ 0x1111UL);
            _rngs["CombatCardSelection"] = new DeterministicRngStream("CombatCardSelection", seed ^ 0x2222UL);
            _rngs["CombatTargets"] = new DeterministicRngStream("CombatTargets", seed ^ 0x3333UL);
        }

        public string CombatId { get; }
        public int TurnNumber { get; private set; } = 1;
        public int LastRandomRoll { get; private set; } = -1;

        public void AddSeat(int seatId, int energy, int maxEnergy, IEnumerable<SimCardInstance> hand, IEnumerable<SimCardInstance>? drawPile = null)
        {
            _seats[seatId] = new SeatState(seatId, energy, maxEnergy, hand, drawPile ?? Array.Empty<SimCardInstance>());
        }

        public SeatState GetSeat(int seatId) => _seats[seatId];

        public int TriggerRandomEvent(string streamName, int maxExclusive)
        {
            LastRandomRoll = _rngs[streamName].NextInt(maxExclusive);
            return LastRandomRoll;
        }

        /// <summary>Executes PlayCardAction up to completion or pending discard choice suspension.</summary>
        public ActionSettlementRecord ExecutePlayCard(int seatId, long clientActionSeq, uint cardCombatId)
        {
            if (_activeChoice != null)
                throw new InvalidOperationException($"Cannot play another card while choice {_activeChoice.Snapshot.ChoiceId} is pending.");

            var seat = _seats[seatId];
            int handIdx = seat.Hand.FindIndex(c => c.CombatCardId == cardCombatId);
            if (handIdx < 0)
                throw new InvalidOperationException($"Card {cardCombatId} is not in seat {seatId}'s hand.");

            var card = seat.Hand[handIdx];
            if (seat.Energy < card.EnergyCost)
                throw new InvalidOperationException($"Insufficient energy ({seat.Energy} < {card.EnergyCost}).");

            uint hostActionId = _nextHostActionId++;
            int energyBefore = seat.Energy;

            // 1. CardModel.SpendResources() runs BEFORE OnPlayWrapper / CardSelectCmd.
            seat.Energy -= card.EnergyCost;
            int energyAfter = seat.Energy;

            // 2. CardPileCmd.AddDuringManualCardPlay() moves the played card from Hand -> PlayPile.
            seat.Hand.RemoveAt(handIdx);
            seat.PlayPile.Add(card);

            // 3. CardModel.OnPlay: e.g. Survivor gains block first, then calls CardSelectCmd.FromHandForDiscard.
            seat.Block += card.BlockAmount;
            for (int i = 0; i < card.DrawCards && seat.DrawPile.Count > 0; i++)
            {
                var drawn = seat.DrawPile[0];
                seat.DrawPile.RemoveAt(0);
                seat.Hand.Add(drawn);
            }

            if (card.UsesRandomTargetOrRoll)
            {
                LastRandomRoll = _rngs["CombatTargets"].NextInt(1000);
            }

            if (card.RequiresDiscardChoice && seat.Hand.Count > 0)
            {
                uint choiceId = _nextChoiceId++;
                var candidates = seat.Hand.Select((c, idx) => c.ToDescriptor(idx)).ToList();
                var pending = new PendingChoiceSnapshot(
                    choiceId,
                    clientActionSeq,
                    seatId,
                    "DiscardFromHand",
                    card.CombatCardId,
                    card.ModelId,
                    1,
                    1,
                    requireManualConfirmation: true,
                    candidates);

                var record = new ActionSettlementRecord(
                    seatId,
                    clientActionSeq,
                    hostActionId,
                    card.CombatCardId,
                    card.ModelId,
                    energyBefore,
                    card.EnergyCost,
                    energyAfter,
                    card.BlockAmount,
                    ActionExecutionStatus.AwaitingPlayerChoice,
                    pending,
                    CaptureRngSnapshots());

                _activeChoice = new PendingChoiceContext(record, pending, card);
                _records[(seatId, clientActionSeq)] = record;
                return record;
            }

            // No choice required: move played card from PlayPile -> DiscardPile immediately.
            seat.PlayPile.Remove(card);
            seat.DiscardPile.Add(card);

            var completed = new ActionSettlementRecord(
                seatId,
                clientActionSeq,
                hostActionId,
                card.CombatCardId,
                card.ModelId,
                energyBefore,
                card.EnergyCost,
                energyAfter,
                card.BlockAmount,
                ActionExecutionStatus.Completed,
                null,
                CaptureRngSnapshots());
            _records[(seatId, clientActionSeq)] = completed;
            return completed;
        }

        /// <summary>Resumes the suspended PlayCardAction after the player selects discard card(s).</summary>
        public ActionSettlementRecord ResolvePendingChoice(PendingChoiceSnapshot choice, IReadOnlyList<uint> selectedCardIds)
        {
            if (_activeChoice == null || _activeChoice.Snapshot.ChoiceId != choice.ChoiceId)
                throw new InvalidOperationException($"No active pending choice {choice.ChoiceId}.");

            var seat = _seats[choice.OwnerSeatId];
            foreach (uint selectedId in selectedCardIds)
            {
                int idx = seat.Hand.FindIndex(c => c.CombatCardId == selectedId);
                if (idx < 0)
                    throw new InvalidOperationException($"Selected card {selectedId} missing from hand.");
                var discarded = seat.Hand[idx];
                seat.Hand.RemoveAt(idx);
                seat.DiscardPile.Add(discarded);
            }

            // Finish OnPlayWrapper: move source card (e.g. Survivor) from PlayPile -> DiscardPile without re-spending energy!
            seat.PlayPile.Remove(_activeChoice.SourceCard);
            seat.DiscardPile.Add(_activeChoice.SourceCard);

            var completed = _activeChoice.Record.WithCompleted();
            _records[(choice.OwnerSeatId, choice.ActionSeq)] = completed;
            _activeChoice = null;
            return completed;
        }

        public CombatSnapshot CreateSnapshot()
        {
            var seatSnapshots = _seats.Values.OrderBy(s => s.SeatId).Select(s =>
                new CombatSeatStateSnapshot(
                    s.SeatId,
                    s.Energy,
                    s.MaxEnergy,
                    s.Block,
                    s.Hand.Select((c, i) => c.ToDescriptor(i)).ToList(),
                    s.PlayPile.Select((c, i) => c.ToDescriptor(i)).ToList(),
                    s.DiscardPile.Select((c, i) => c.ToDescriptor(i)).ToList(),
                    s.DrawPile.Select((c, i) => c.ToDescriptor(i)).ToList())).ToList();

            var pendingChoices = _activeChoice != null
                ? new[] { _activeChoice.Snapshot }
                : Array.Empty<PendingChoiceSnapshot>();

            return new CombatSnapshot(
                CombatId,
                TurnNumber,
                seatSnapshots,
                CaptureRngSnapshots(),
                pendingChoices,
                _records.Values.OrderBy(r => r.HostActionId).ToList());
        }

        private IReadOnlyList<RngCounterSnapshot> CaptureRngSnapshots() =>
            _rngs.Values.OrderBy(r => r.StreamName, StringComparer.Ordinal).Select(r => r.ToSnapshot()).ToList();

        public sealed class SeatState
        {
            public SeatState(int seatId, int energy, int maxEnergy, IEnumerable<SimCardInstance> hand, IEnumerable<SimCardInstance> drawPile)
            {
                SeatId = seatId;
                Energy = energy;
                MaxEnergy = maxEnergy;
                Hand = new List<SimCardInstance>(hand);
                DrawPile = new List<SimCardInstance>(drawPile);
            }

            public int SeatId { get; }
            public int Energy { get; set; }
            public int MaxEnergy { get; }
            public int Block { get; set; }
            public List<SimCardInstance> Hand { get; }
            public List<SimCardInstance> PlayPile { get; } = new List<SimCardInstance>();
            public List<SimCardInstance> DiscardPile { get; } = new List<SimCardInstance>();
            public List<SimCardInstance> DrawPile { get; }
        }

        private sealed class PendingChoiceContext
        {
            public PendingChoiceContext(ActionSettlementRecord record, PendingChoiceSnapshot snapshot, SimCardInstance sourceCard)
            {
                Record = record;
                Snapshot = snapshot;
                SourceCard = sourceCard;
            }

            public ActionSettlementRecord Record { get; }
            public PendingChoiceSnapshot Snapshot { get; }
            public SimCardInstance SourceCard { get; }
        }
    }
}
