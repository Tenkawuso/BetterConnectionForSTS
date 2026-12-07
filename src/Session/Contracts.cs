using System;
using System.Collections.Generic;

namespace BetterConnection.Session
{
    /// <summary>Supported transport layers for multiplayer seat authentication.</summary>
    public enum TransportKind
    {
        Steam = 1,
        ENet = 2
    }

    /// <summary>Execution lifecycle status of a submitted player action.</summary>
    public enum ActionExecutionStatus
    {
        NotFound = 0,
        AcceptedPendingExecution = 1,
        AwaitingPlayerChoice = 2,
        Completed = 3,
        Cancelled = 4
    }

    /// <summary>Classification of reconnect reconciliation outcome.</summary>
    public enum RecoveryOutcomeKind
    {
        ReturnedToClientForResubmit = 1,
        ResumedAtPendingChoice = 2,
        AlreadySettled = 3,
        BlockedDivergence = 4
    }

    /// <summary>Canonical description of a combat card instance and its cost/order state.</summary>
    public sealed class CardCandidateDescriptor
    {
        public CardCandidateDescriptor(uint combatCardId, string modelId, int handIndex, bool upgraded, int energyCost)
        {
            CombatCardId = combatCardId;
            ModelId = modelId ?? throw new ArgumentNullException(nameof(modelId));
            HandIndex = handIndex;
            Upgraded = upgraded;
            EnergyCost = energyCost;
        }

        public uint CombatCardId { get; }
        public string ModelId { get; }
        public int HandIndex { get; }
        public bool Upgraded { get; }
        public int EnergyCost { get; }

        public bool Matches(CardCandidateDescriptor other)
        {
            return other != null
                && CombatCardId == other.CombatCardId
                && string.Equals(ModelId, other.ModelId, StringComparison.Ordinal)
                && HandIndex == other.HandIndex
                && Upgraded == other.Upgraded
                && EnergyCost == other.EnergyCost;
        }
    }

    /// <summary>Pending in-combat card/option choice snapshot missing from vanilla NetFullCombatState.</summary>
    public sealed class PendingChoiceSnapshot
    {
        public PendingChoiceSnapshot(
            uint choiceId,
            long actionSeq,
            int ownerSeatId,
            string choiceKind,
            uint sourceCardCombatId,
            string sourceModelId,
            int minSelect,
            int maxSelect,
            bool requireManualConfirmation,
            IReadOnlyList<CardCandidateDescriptor> candidates)
        {
            ChoiceId = choiceId;
            ActionSeq = actionSeq;
            OwnerSeatId = ownerSeatId;
            ChoiceKind = choiceKind ?? throw new ArgumentNullException(nameof(choiceKind));
            SourceCardCombatId = sourceCardCombatId;
            SourceModelId = sourceModelId ?? throw new ArgumentNullException(nameof(sourceModelId));
            MinSelect = minSelect;
            MaxSelect = maxSelect;
            RequireManualConfirmation = requireManualConfirmation;
            Candidates = candidates ?? throw new ArgumentNullException(nameof(candidates));
        }

        public uint ChoiceId { get; }
        public long ActionSeq { get; }
        public int OwnerSeatId { get; }
        public string ChoiceKind { get; }
        public uint SourceCardCombatId { get; }
        public string SourceModelId { get; }
        public int MinSelect { get; }
        public int MaxSelect { get; }
        public bool RequireManualConfirmation { get; }
        public IReadOnlyList<CardCandidateDescriptor> Candidates { get; }
    }

    /// <summary>Deterministic RNG stream state matching STS2 SerializableRng layout.</summary>
    public sealed class RngCounterSnapshot
    {
        public RngCounterSnapshot(string streamName, int counter, ulong state0, ulong state1, ulong state2, ulong state3)
        {
            StreamName = streamName ?? throw new ArgumentNullException(nameof(streamName));
            Counter = counter;
            State0 = state0;
            State1 = state1;
            State2 = state2;
            State3 = state3;
        }

        public string StreamName { get; }
        public int Counter { get; }
        public ulong State0 { get; }
        public ulong State1 { get; }
        public ulong State2 { get; }
        public ulong State3 { get; }

        public bool Matches(RngCounterSnapshot other)
        {
            return other != null
                && string.Equals(StreamName, other.StreamName, StringComparison.Ordinal)
                && Counter == other.Counter
                && State0 == other.State0
                && State1 == other.State1
                && State2 == other.State2
                && State3 == other.State3;
        }
    }

    /// <summary>Host-authoritative settlement record for idempotent action tracking.</summary>
    public sealed class ActionSettlementRecord
    {
        public ActionSettlementRecord(
            int ownerSeatId,
            long clientActionSeq,
            uint hostActionId,
            uint cardCombatId,
            string modelId,
            int energyBefore,
            int energySpent,
            int energyAfter,
            int blockGained,
            ActionExecutionStatus status,
            PendingChoiceSnapshot? pendingChoice,
            IReadOnlyList<RngCounterSnapshot> rngCheckpoints)
        {
            OwnerSeatId = ownerSeatId;
            ClientActionSeq = clientActionSeq;
            HostActionId = hostActionId;
            CardCombatId = cardCombatId;
            ModelId = modelId ?? throw new ArgumentNullException(nameof(modelId));
            EnergyBefore = energyBefore;
            EnergySpent = energySpent;
            EnergyAfter = energyAfter;
            BlockGained = blockGained;
            Status = status;
            PendingChoice = pendingChoice;
            RngCheckpoints = rngCheckpoints ?? Array.Empty<RngCounterSnapshot>();
        }

        public int OwnerSeatId { get; }
        public long ClientActionSeq { get; }
        public uint HostActionId { get; }
        public uint CardCombatId { get; }
        public string ModelId { get; }
        public int EnergyBefore { get; }
        public int EnergySpent { get; }
        public int EnergyAfter { get; }
        public int BlockGained { get; }
        public ActionExecutionStatus Status { get; }
        public PendingChoiceSnapshot? PendingChoice { get; }
        public IReadOnlyList<RngCounterSnapshot> RngCheckpoints { get; }

        public ActionSettlementRecord WithCompleted() => WithStatus(ActionExecutionStatus.Completed);

        internal ActionSettlementRecord WithStatus(ActionExecutionStatus status)
        {
            return new ActionSettlementRecord(
                OwnerSeatId,
                ClientActionSeq,
                HostActionId,
                CardCombatId,
                ModelId,
                EnergyBefore,
                EnergySpent,
                EnergyAfter,
                BlockGained,
                status,
                null,
                RngCheckpoints);
        }
    }

    /// <summary>Per-seat combat state snapshot captured at action and choice boundaries.</summary>
    public sealed class CombatSeatStateSnapshot
    {
        public CombatSeatStateSnapshot(
            int seatId,
            int currentEnergy,
            int maxEnergy,
            int block,
            IReadOnlyList<CardCandidateDescriptor> hand,
            IReadOnlyList<CardCandidateDescriptor> playPile,
            IReadOnlyList<CardCandidateDescriptor> discardPile,
            IReadOnlyList<CardCandidateDescriptor> drawPile)
        {
            SeatId = seatId;
            CurrentEnergy = currentEnergy;
            MaxEnergy = maxEnergy;
            Block = block;
            Hand = hand ?? Array.Empty<CardCandidateDescriptor>();
            PlayPile = playPile ?? Array.Empty<CardCandidateDescriptor>();
            DiscardPile = discardPile ?? Array.Empty<CardCandidateDescriptor>();
            DrawPile = drawPile ?? Array.Empty<CardCandidateDescriptor>();
        }

        public int SeatId { get; }
        public int CurrentEnergy { get; }
        public int MaxEnergy { get; }
        public int Block { get; }
        public IReadOnlyList<CardCandidateDescriptor> Hand { get; }
        public IReadOnlyList<CardCandidateDescriptor> PlayPile { get; }
        public IReadOnlyList<CardCandidateDescriptor> DiscardPile { get; }
        public IReadOnlyList<CardCandidateDescriptor> DrawPile { get; }
    }

    /// <summary>Full combat checkpoint covering piles, energy, RNG streams, and active pending choices.</summary>
    public sealed class CombatSnapshot
    {
        public CombatSnapshot(
            string combatId,
            int turnNumber,
            IReadOnlyList<CombatSeatStateSnapshot> seats,
            IReadOnlyList<RngCounterSnapshot> rngStreams,
            IReadOnlyList<PendingChoiceSnapshot> pendingChoices,
            IReadOnlyList<ActionSettlementRecord> actionRecords)
        {
            CombatId = combatId ?? throw new ArgumentNullException(nameof(combatId));
            TurnNumber = turnNumber;
            Seats = seats ?? Array.Empty<CombatSeatStateSnapshot>();
            RngStreams = rngStreams ?? Array.Empty<RngCounterSnapshot>();
            PendingChoices = pendingChoices ?? Array.Empty<PendingChoiceSnapshot>();
            ActionRecords = actionRecords ?? Array.Empty<ActionSettlementRecord>();
        }

        public string CombatId { get; }
        public int TurnNumber { get; }
        public IReadOnlyList<CombatSeatStateSnapshot> Seats { get; }
        public IReadOnlyList<RngCounterSnapshot> RngStreams { get; }
        public IReadOnlyList<PendingChoiceSnapshot> PendingChoices { get; }
        public IReadOnlyList<ActionSettlementRecord> ActionRecords { get; }
    }

    /// <summary>Result of validating a returning peer against host session state.</summary>
    public sealed class RecoveryOutcome
    {
        public RecoveryOutcome(
            RecoveryOutcomeKind kind,
            string message,
            long connectionGeneration,
            ActionSettlementRecord? record,
            CombatSnapshot? verifiedSnapshot)
        {
            Kind = kind;
            Message = message ?? throw new ArgumentNullException(nameof(message));
            ConnectionGeneration = connectionGeneration;
            Record = record;
            VerifiedSnapshot = verifiedSnapshot;
        }

        public RecoveryOutcomeKind Kind { get; }
        public string Message { get; }
        public long ConnectionGeneration { get; }
        public ActionSettlementRecord? Record { get; }
        public CombatSnapshot? VerifiedSnapshot { get; }
    }

    /// <summary>Serialized seat state captured inside a host room-entry checkpoint.</summary>
    public sealed class SeatSessionSnapshot
    {
        public SeatSessionSnapshot(
            int seatId,
            TransportKind transport,
            ulong platformUserId,
            string? lanTokenHash,
            long connectionGeneration,
            bool isConnected,
            long lastActionSeq)
        {
            SeatId = seatId;
            Transport = transport;
            PlatformUserId = platformUserId;
            LanTokenHash = lanTokenHash;
            ConnectionGeneration = connectionGeneration;
            IsConnected = isConnected;
            LastActionSeq = lastActionSeq;
        }

        public int SeatId { get; }
        public TransportKind Transport { get; }
        public ulong PlatformUserId { get; }
        public string? LanTokenHash { get; }
        public long ConnectionGeneration { get; }
        public bool IsConnected { get; }
        public long LastActionSeq { get; }
    }

    /// <summary>Room-entry host checkpoint covering run save, seat credentials, generation fences, and settled actions.</summary>
    public sealed class HostSessionCheckpoint
    {
        public HostSessionCheckpoint(
            string runSeed,
            int actIndex,
            int mapCol,
            int mapRow,
            string roomType,
            long checkpointSeq,
            string serializedRunJson,
            DateTimeOffset createdUtc,
            IReadOnlyList<SeatSessionSnapshot> seats,
            IReadOnlyList<ActionSettlementRecord> actionLedger,
            ushort lanHostPort = 0,
            string? lanBindAddress = null)
        {
            RunSeed = runSeed ?? string.Empty;
            ActIndex = actIndex;
            MapCol = mapCol;
            MapRow = mapRow;
            RoomType = roomType ?? string.Empty;
            CheckpointSeq = checkpointSeq;
            SerializedRunJson = serializedRunJson ?? string.Empty;
            CreatedUtc = createdUtc;
            Seats = seats ?? Array.Empty<SeatSessionSnapshot>();
            ActionLedger = actionLedger ?? Array.Empty<ActionSettlementRecord>();
            LanHostPort = lanHostPort;
            LanBindAddress = lanBindAddress ?? string.Empty;
        }

        public string RunSeed { get; }
        public int ActIndex { get; }
        public int MapCol { get; }
        public int MapRow { get; }
        public string RoomType { get; }
        public long CheckpointSeq { get; }
        public string SerializedRunJson { get; }
        public DateTimeOffset CreatedUtc { get; }
        public IReadOnlyList<SeatSessionSnapshot> Seats { get; }
        public IReadOnlyList<ActionSettlementRecord> ActionLedger { get; }
        public ushort LanHostPort { get; }
        public string LanBindAddress { get; }
    }
}
