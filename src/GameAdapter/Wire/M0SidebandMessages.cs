using System;
using System.Collections.Generic;
using BetterConnection.GameAdapter.Hydration;
using BetterConnection.Session;

namespace BetterConnection.GameAdapter.Wire
{
    internal enum M0SidebandKind : byte
    {
        SeatTicket = 1,
        ActionEnvelope = 2,
        ActionAck = 3,
        RejoinSync = 4,
        HydrationReady = 5,
        SeatClaim = 6,
        MerchantPurchaseResult = 7,
        RoomInput = 8,
        RecoveryStatus = 9,
        LanPlayerName = 10,
        LanNameRoster = 11,
        StageSeatTicket = 12,
        ConfirmStagedSeat = 13
    }

    internal sealed class M0SeatClaimPayload
    {
        public ulong ClientNetId { get; set; }
        public int SeatId { get; set; }
        public string ReconnectToken { get; set; } = string.Empty;
    }

    internal sealed class M0SeatTicketPayload
    {
        public ulong NetId { get; set; }
        public int SeatId { get; set; }
        public string ReconnectToken { get; set; } = string.Empty;
        public long ConnectionGeneration { get; set; }
        public long? CheckpointActionSequenceFloor { get; set; }
    }

    internal sealed class M0ActionEnvelopePayload
    {
        public ulong ClientNetId { get; set; }
        public int SeatId { get; set; }
        public long ConnectionGeneration { get; set; }
        public long ClientActionSeq { get; set; }
        public string ActionKind { get; set; } = "PlayCard";
        public uint CardCombatId { get; set; }
        public string CardModelId { get; set; } = string.Empty;
        public uint? TargetCombatId { get; set; }
        public int ClientEnergyBefore { get; set; }
        public string SeatToken { get; set; } = string.Empty;
        public bool ForceResubmitProbe { get; set; }
        public uint? MerchantOfferId { get; set; }
        public string? MerchantLocation { get; set; }
        public string? MerchantOfferKey { get; set; }
    }

    internal sealed record MerchantPurchaseResult(
        ulong BuyerNetId, long ClientActionSeq, long ConnectionGeneration,
        uint OfferId, string Location, string OfferKey, bool Purchased, bool Apply, int GoldAfter);

    internal sealed record RoomInput(string Room, string Location, long ConnectionGeneration, bool Paused);
    internal sealed record RecoveryStatus(long ConnectionGeneration, bool Paused, int[] WaitingSeats,
        string[]? WaitingPlayers = null, bool Rejected = false);

    internal sealed class M0ActionAckPayload
    {
        public ulong ClientNetId { get; set; }
        public long ClientActionSeq { get; set; }
        public uint HostActionId { get; set; }
        public ActionExecutionStatus Status { get; set; }
        public bool WasDuplicate { get; set; }
        public int EnergyAfter { get; set; }
        public int SpendResourcesCount { get; set; }
        public PendingChoiceSnapshot? PendingChoice { get; set; }
    }

    internal sealed class M0CardMappingDto
    {
        public ulong OwnerNetId { get; set; }
        public int PileType { get; set; }
        public int Index { get; set; }
        public uint CombatCardId { get; set; }
        public string ModelId { get; set; } = string.Empty;
    }

    internal sealed class M0EnemySnapshotDto
    {
        public uint CombatId { get; set; }
        public string MonsterModelId { get; set; } = string.Empty;
        public string SlotName { get; set; } = string.Empty;
        public int CurrentHp { get; set; }
        public int MaxHp { get; set; }
        public int Block { get; set; }
        public string NextMoveStateId { get; set; } = string.Empty;
        public RngCounterSnapshot? MonsterRng { get; set; }
        public bool SpawnedThisTurn { get; set; }
        public bool PerformedFirstMove { get; set; }
        public List<string> MoveHistory { get; set; } = new List<string>();
        public string? LastFabricatedMonsterId { get; set; }
        public bool IsAllySide { get; set; }
        public ulong? PetOwnerNetId { get; set; }
    }

    internal sealed class M0OrbDto
    {
        public string ModelId { get; set; } = string.Empty;
        public decimal? DarkEvokeVal { get; set; }
        public decimal? GlassPassiveVal { get; set; }
    }

    internal sealed class M0OrbQueueDto
    {
        public int Capacity { get; set; }
        public List<M0OrbDto> Orbs { get; set; } = new List<M0OrbDto>();
    }

    internal sealed class M0PowerDto
    {
        public string ModelId { get; set; } = string.Empty;
        public int Amount { get; set; }
        public int AmountOnTurnStart { get; set; }
        public uint? ApplierId { get; set; }
        public uint? TargetId { get; set; }
    }

    internal sealed class M0LedgerEntryDto
    {
        public long ClientActionSeq { get; set; }
        public uint HostActionId { get; set; }
        public ActionExecutionStatus Status { get; set; }
        public int EnergyAfter { get; set; }
    }

    internal sealed class M0PlayerCombatWatermarkDto
    {
        public int TurnNumber { get; set; } = 1;
        public int Energy { get; set; }
        public int Stars { get; set; }
    }

    internal sealed class M0RejoinSyncPayload
    {
        public ulong TargetNetId { get; set; }
        public int SeatId { get; set; }
        public string ReconnectToken { get; set; } = string.Empty;
        public long ConnectionGeneration { get; set; }
        public bool IdentityVerified { get; set; }
        public bool IsCombatInProgress { get; set; }
        public bool IsMerchantRoom { get; set; }
        public MerchantRoomSnapshot? MerchantRoom { get; set; }
        public bool IsRewardRoom { get; set; }
        public RewardRoomSnapshot? RewardRoom { get; set; }
        public bool IsRestSite { get; set; }
        public RestSiteSnapshot? RestSite { get; set; }
        public bool IsMapRoom { get; set; }
        public MapRoomSnapshot? MapRoom { get; set; }
        public bool IsEventRoom { get; set; }
        public EventRoomSnapshot? EventRoom { get; set; }
        public int? HostMapGeneration { get; set; }
        public ActTransitionSnapshot? ActTransition { get; set; }
        public bool RoomTransitionInProgress { get; set; }
        public bool CanResumePlayerTurn { get; set; }
        public List<ulong> ReadyToEndTurnNetIds { get; set; } = new();
        public List<ulong> CannotUndoEndTurnNetIds { get; set; } = new();
        public string EncounterModelId { get; set; } = string.Empty;
        public int RoundNumber { get; set; }
        public int CurrentSide { get; set; }
        public int? ActiveCombatRoomId { get; set; }
        public int? ActiveCombatNextRoomId { get; set; }
        public uint NextCreatureId { get; set; }
        public Dictionary<ulong, uint> PlayerCreatureIds { get; set; } = new();
        public Dictionary<ulong, M0OrbQueueDto> PlayerOrbQueues { get; set; } = new();
        public Dictionary<ulong, M0PlayerCombatWatermarkDto> PlayerCombatWatermarks { get; set; } = new();
        public Dictionary<uint, List<M0PowerDto>> CreaturePowers { get; set; } = new();
        public uint LastExecutedActionId { get; set; }
        public uint LastExecutedHookId { get; set; }
        public uint NextChecksumId { get; set; }
        public uint HostNextActionId { get; set; }
        public uint PendingChoiceHostActionId { get; set; }
        public int HostEnergyForTarget { get; set; }
        public int HostSpendResourcesCount { get; set; }
        public List<M0CardMappingDto> CardMappings { get; set; } = new List<M0CardMappingDto>();
        public List<M0EnemySnapshotDto> EnemySnapshots { get; set; } = new List<M0EnemySnapshotDto>();
        public List<string> SpawnedEnemyIds { get; set; } = new List<string>();
        public PendingChoiceSnapshot? PendingChoice { get; set; }
        public List<M0LedgerEntryDto> AcceptedLedgers { get; set; } = new List<M0LedgerEntryDto>();
    }

    internal sealed class M0HydrationReadyPayload
    {
        public ulong ClientNetId { get; set; }
        public int SeatId { get; set; }
        public long ConnectionGeneration { get; set; }
        public string ReconnectToken { get; set; } = string.Empty;
        public int ClientEnergyAfterHydration { get; set; }
        public int ClientHandCount { get; set; }
        public bool PendingChoiceRestored { get; set; }
        public string? RoomDigest { get; set; }
        public bool SupportsShopVotes { get; set; }
        public string? CreatureIdentityDigest { get; set; }
        public ActTransitionSnapshot? ActTransition { get; set; }
    }
}
