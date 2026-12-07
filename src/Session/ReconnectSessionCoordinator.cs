using System;
using System.Collections.Generic;
using System.Linq;

namespace BetterConnection.Session
{
    /// <summary>Verifies transport-level seat credentials without exposing secrets to session logs.</summary>
    public interface ISeatCredentialVerifier
    {
        bool Verify(SeatIdentity registeredSeat, TransportKind transport, ulong platformUserId, string? rawCredential, out string failureReason);
    }

    /// <summary>Runtime state of an occupied multiplayer seat.</summary>
    public sealed class SeatSessionState
    {
        public SeatSessionState(SeatIdentity identity)
        {
            Identity = identity ?? throw new ArgumentNullException(nameof(identity));
            IsConnected = true;
            IsVerified = true;
            ConnectionGeneration = 1;
        }

        public SeatIdentity Identity { get; }
        public bool IsConnected { get; internal set; }
        public bool IsVerified { get; internal set; }
        public long ConnectionGeneration { get; internal set; }
        public string? DisconnectReason { get; internal set; }
    }

    /// <summary>Immutable identity bound to a seat at session start.</summary>
    public sealed class SeatIdentity
    {
        public SeatIdentity(int seatId, TransportKind transport, ulong platformUserId, string? lanTokenHash)
        {
            SeatId = seatId;
            Transport = transport;
            PlatformUserId = platformUserId;
            LanTokenHash = lanTokenHash;
        }

        public int SeatId { get; }
        public TransportKind Transport { get; }
        public ulong PlatformUserId { get; }
        public string? LanTokenHash { get; }
    }

    /// <summary>Result of submitting an action or choice through the session coordinator.</summary>
    public sealed class SubmissionResult
    {
        public SubmissionResult(bool accepted, bool wasDuplicate, string reason, ActionSettlementRecord? record)
        {
            Accepted = accepted;
            WasDuplicate = wasDuplicate;
            Reason = reason ?? string.Empty;
            Record = record;
        }

        public bool Accepted { get; }
        public bool WasDuplicate { get; }
        public string Reason { get; }
        public ActionSettlementRecord? Record { get; }
    }

    /// <summary>
    /// Host-authoritative session core governing seat ownership, connection generation fencing,
    /// safe pause barriers, idempotent action settlement, and two-phase recovery reconciliation.
    /// </summary>
    public sealed class ReconnectSessionCoordinator
    {
        private readonly object _gate = new object();
        private readonly Dictionary<int, SeatSessionState> _seats = new Dictionary<int, SeatSessionState>();
        private readonly Dictionary<(int SeatId, long ClientActionSeq), ActionSettlementRecord> _ledger =
            new Dictionary<(int, long), ActionSettlementRecord>();
        private readonly ISeatCredentialVerifier _verifier;

        public ReconnectSessionCoordinator(ISeatCredentialVerifier verifier)
        {
            _verifier = verifier ?? throw new ArgumentNullException(nameof(verifier));
        }

        public bool IsInputPaused { get; private set; }
        public string PauseReason { get; private set; } = string.Empty;

        public void RegisterSeat(SeatIdentity identity)
        {
            if (identity == null) throw new ArgumentNullException(nameof(identity));
            lock (_gate)
            {
                if (_seats.ContainsKey(identity.SeatId))
                    throw new InvalidOperationException($"Seat {identity.SeatId} is already registered.");
                _seats[identity.SeatId] = new SeatSessionState(identity);
            }
        }

        public SeatSessionState GetSeat(int seatId)
        {
            lock (_gate)
            {
                if (!_seats.TryGetValue(seatId, out var seat))
                    throw new KeyNotFoundException($"Seat {seatId} is not registered.");
                return seat;
            }
        }

        /// <summary>Marks a seat disconnected and engages the team pause barrier without freeing the seat.</summary>
        public bool MarkSeatDisconnected(int seatId, long generation, string reason)
        {
            lock (_gate)
            {
                if (!_seats.TryGetValue(seatId, out var seat)) return false;
                if (seat.ConnectionGeneration != generation) return false;

                seat.IsConnected = false;
                seat.IsVerified = false;
                seat.DisconnectReason = reason;
                EngagePause($"Seat {seatId} disconnected: {reason}");
                return true;
            }
        }

        /// <summary>
        /// Authenticates a returning player and rotates ConnectionGeneration to fence stale packets.
        /// Keeps the session paused until state reconciliation succeeds for all seats.
        /// </summary>
        public bool AuthenticateAndClaimSeat(
            int seatId,
            TransportKind transport,
            ulong platformUserId,
            string? rawCredential,
            out long newGeneration,
            out string rejectReason)
        {
            lock (_gate)
            {
                newGeneration = 0;
                if (!_seats.TryGetValue(seatId, out var seat))
                {
                    rejectReason = $"Unknown seat {seatId}.";
                    return false;
                }

                if (!_verifier.Verify(seat.Identity, transport, platformUserId, rawCredential, out rejectReason))
                {
                    return false;
                }

                seat.ConnectionGeneration++;
                seat.IsConnected = true;
                seat.IsVerified = false;
                seat.DisconnectReason = null;
                newGeneration = seat.ConnectionGeneration;
                EngagePause($"Seat {seatId} reconnected (gen {newGeneration}); awaiting state reconciliation.");
                return true;
            }
        }

        /// <summary>
        /// Submits a PlayCard action on behalf of a seat. Duplicate (seatId, clientActionSeq)
        /// returns the prior settlement record without re-executing energy deduction.
        /// </summary>
        public SubmissionResult SubmitPlayCard(
            int seatId,
            long generation,
            long clientActionSeq,
            Func<ActionSettlementRecord> executeOnHost) =>
            SubmitLedgerActionCore(seatId, generation, clientActionSeq, executeOnHost);

        /// <summary>
        /// Submits a non-combat room action (shop purchase, reward claim, event choice, rest choice, act transition)
        /// using the same generation fence and idempotent settlement ledger.
        /// </summary>
        public SubmissionResult SubmitNonCombatAction(
            int seatId,
            long generation,
            long clientActionSeq,
            Func<ActionSettlementRecord> executeOnHost,
            bool replayOnly = false) =>
            SubmitLedgerActionCore(seatId, generation, clientActionSeq, executeOnHost, replayOnly);

        public bool CompleteNonCombatAction(ActionSettlementRecord reservation, bool completed)
        {
            if (reservation == null) throw new ArgumentNullException(nameof(reservation));

            lock (_gate)
            {
                var key = (reservation.OwnerSeatId, reservation.ClientActionSeq);
                if (!_ledger.TryGetValue(key, out var current) || !ReferenceEquals(current, reservation) ||
                    current.Status != ActionExecutionStatus.AcceptedPendingExecution)
                {
                    return false;
                }

                _ledger[key] = reservation.WithStatus(completed ? ActionExecutionStatus.Completed : ActionExecutionStatus.Cancelled);
                return true;
            }
        }

        private SubmissionResult SubmitLedgerActionCore(
            int seatId,
            long generation,
            long clientActionSeq,
            Func<ActionSettlementRecord> executeOnHost,
            bool replayOnly = false)
        {
            if (executeOnHost == null) throw new ArgumentNullException(nameof(executeOnHost));

            lock (_gate)
            {
                if (!_seats.TryGetValue(seatId, out var seat))
                    return new SubmissionResult(false, false, $"Unknown seat {seatId}.", null);

                if (seat.ConnectionGeneration != generation || !seat.IsConnected)
                    return new SubmissionResult(false, false, "Stale or disconnected connection generation.", null);

                var key = (seatId, clientActionSeq);
                if (_ledger.TryGetValue(key, out var existing))
                {
                    return new SubmissionResult(true, true, "Duplicate submission returned cached host settlement.", existing);
                }

                if (replayOnly)
                    return new SubmissionResult(false, false, "No existing settlement for replay.", null);

                if (IsInputPaused)
                    return new SubmissionResult(false, false, $"Session paused: {PauseReason}", null);

                var record = executeOnHost();
                _ledger[key] = record;
                return new SubmissionResult(true, false, "Action accepted and executed by host.", record);
            }
        }

        /// <summary>Exports an immutable room-entry checkpoint of all seats and settled actions.</summary>
        public HostSessionCheckpoint CreateCheckpoint(
            string runSeed,
            int actIndex,
            int mapCol,
            int mapRow,
            string roomType,
            long checkpointSeq,
            string serializedRunJson,
            ushort lanHostPort = 0,
            string? lanBindAddress = null)
        {
            lock (_gate)
            {
                var seats = _seats.Values
                    .OrderBy(s => s.Identity.SeatId)
                    .Select(s =>
                    {
                        long lastSeq = _ledger.Keys
                            .Where(k => k.SeatId == s.Identity.SeatId)
                            .Select(k => k.ClientActionSeq)
                            .DefaultIfEmpty(0L)
                            .Max();
                        return new SeatSessionSnapshot(
                            s.Identity.SeatId,
                            s.Identity.Transport,
                            s.Identity.PlatformUserId,
                            s.Identity.LanTokenHash,
                            s.ConnectionGeneration,
                            s.IsConnected,
                            lastSeq);
                    })
                    .ToList();

                var ledger = _ledger.Values.ToList();
                return new HostSessionCheckpoint(
                    runSeed,
                    actIndex,
                    mapCol,
                    mapRow,
                    roomType,
                    checkpointSeq,
                    serializedRunJson,
                    DateTimeOffset.UtcNow,
                    seats,
                    ledger,
                    lanHostPort,
                    lanBindAddress);
            }
        }

        /// <summary>
        /// Restores seat credentials, ledger, and generation fences from a persisted host checkpoint.
        /// Bumps every seat generation by 1 and engages the pause barrier for remote seats so stale packets are fenced.
        /// </summary>
        public void RestoreFromCheckpoint(HostSessionCheckpoint checkpoint, int hostSeatId = 0)
        {
            if (checkpoint == null) throw new ArgumentNullException(nameof(checkpoint));

            lock (_gate)
            {
                _seats.Clear();
                _ledger.Clear();

                bool hasRemoteSeat = false;
                foreach (var snap in checkpoint.Seats)
                {
                    var identity = new SeatIdentity(snap.SeatId, snap.Transport, snap.PlatformUserId, snap.LanTokenHash);
                    var state = new SeatSessionState(identity)
                    {
                        // Advance generation past the persisted run so pre-restart packets cannot bypass fencing.
                        ConnectionGeneration = Math.Max(1, snap.ConnectionGeneration) + 1
                    };

                    if (snap.SeatId == hostSeatId)
                    {
                        state.IsConnected = true;
                        state.IsVerified = true;
                    }
                    else
                    {
                        hasRemoteSeat = true;
                        state.IsConnected = false;
                        state.IsVerified = false;
                        state.DisconnectReason = "HostRestartCheckpoint";
                    }

                    _seats[snap.SeatId] = state;
                }

                foreach (var record in checkpoint.ActionLedger)
                {
                    _ledger[(record.OwnerSeatId, record.ClientActionSeq)] = record;
                }

                if (hasRemoteSeat)
                {
                    EngagePause($"Restored from checkpoint #{checkpoint.CheckpointSeq}; awaiting returning seats.");
                }
                else
                {
                    IsInputPaused = false;
                    PauseReason = string.Empty;
                }
            }
        }

        /// <summary>
        /// Reconciles a reconnected client's last known action sequence with host state and validates invariants.
        /// </summary>
        public RecoveryOutcome ReconcileReconnect(
            int seatId,
            long generation,
            long clientLastKnownActionSeq,
            CombatSnapshot hostSnapshot)
        {
            if (hostSnapshot == null) throw new ArgumentNullException(nameof(hostSnapshot));

            lock (_gate)
            {
                if (!_seats.TryGetValue(seatId, out var seat))
                {
                    EngagePause($"Reconnect failed: unknown seat {seatId}.");
                    return new RecoveryOutcome(RecoveryOutcomeKind.BlockedDivergence, $"Unknown seat {seatId}.", generation, null, null);
                }

                if (seat.ConnectionGeneration != generation || !seat.IsConnected)
                {
                    return new RecoveryOutcome(RecoveryOutcomeKind.BlockedDivergence, "Stale connection generation during reconcile.", generation, null, null);
                }

                if (!ValidateSnapshotCore(seatId, hostSnapshot, out var validationError))
                {
                    seat.IsVerified = false;
                    EngagePause($"State verification failed for seat {seatId}: {validationError}");
                    return new RecoveryOutcome(RecoveryOutcomeKind.BlockedDivergence, validationError, generation, null, null);
                }

                if (!_ledger.TryGetValue((seatId, clientLastKnownActionSeq), out var record))
                {
                    seat.IsVerified = true;
                    return new RecoveryOutcome(
                        RecoveryOutcomeKind.ReturnedToClientForResubmit,
                        "Action was not accepted by host before disconnect; safe to resubmit.",
                        generation,
                        null,
                        hostSnapshot);
                }

                if (record.Status == ActionExecutionStatus.AwaitingPlayerChoice)
                {
                    if (!ValidatePendingChoice(seatId, record, hostSnapshot, out var choiceError))
                    {
                        seat.IsVerified = false;
                        EngagePause($"Pending choice verification failed: {choiceError}");
                        return new RecoveryOutcome(RecoveryOutcomeKind.BlockedDivergence, choiceError, generation, record, null);
                    }

                    seat.IsVerified = true;
                    return new RecoveryOutcome(
                        RecoveryOutcomeKind.ResumedAtPendingChoice,
                        "Host already deducted energy and is awaiting player choice; restoring candidate set.",
                        generation,
                        record,
                        hostSnapshot);
                }

                seat.IsVerified = true;
                return new RecoveryOutcome(
                    RecoveryOutcomeKind.AlreadySettled,
                    $"Action seq {clientLastKnownActionSeq} already settled ({record.Status}).",
                    generation,
                    record,
                    hostSnapshot);
            }
        }

        /// <summary>Releases the pause barrier only once every seat is connected and verified.</summary>
        public bool TryReleasePause(out string status)
        {
            lock (_gate)
            {
                var blocking = _seats.Values
                    .Where(s => !s.IsConnected || !s.IsVerified)
                    .Select(s => $"seat {s.Identity.SeatId} (connected={s.IsConnected}, verified={s.IsVerified})")
                    .ToList();

                if (blocking.Count > 0)
                {
                    status = "Still paused waiting for: " + string.Join(", ", blocking);
                    return false;
                }

                IsInputPaused = false;
                PauseReason = string.Empty;
                status = "All seats connected and verified; input released.";
                return true;
            }
        }

        /// <summary>Records that an authenticated seat has joined and readied in the native loaded-run lobby.</summary>
        public bool VerifyCheckpointSeat(int seatId, long generation)
        {
            lock (_gate)
            {
                if (!_seats.TryGetValue(seatId, out var seat) || !seat.IsConnected || seat.ConnectionGeneration != generation)
                {
                    return false;
                }

                seat.IsVerified = true;
                return true;
            }
        }

        /// <summary>Completes an active pending player choice and updates the host settlement ledger.</summary>
        public SubmissionResult SubmitChoiceSelection(
            int seatId,
            long generation,
            uint choiceId,
            IReadOnlyList<uint> selectedCardIds,
            Func<PendingChoiceSnapshot, IReadOnlyList<uint>, ActionSettlementRecord> applyChoice)
        {
            if (selectedCardIds == null) throw new ArgumentNullException(nameof(selectedCardIds));
            if (applyChoice == null) throw new ArgumentNullException(nameof(applyChoice));

            lock (_gate)
            {
                if (!_seats.TryGetValue(seatId, out var seat))
                    return new SubmissionResult(false, false, $"Unknown seat {seatId}.", null);

                if (seat.ConnectionGeneration != generation || !seat.IsConnected)
                    return new SubmissionResult(false, false, "Stale or disconnected connection generation.", null);

                if (IsInputPaused)
                    return new SubmissionResult(false, false, $"Session paused: {PauseReason}", null);

                var pendingEntry = _ledger.FirstOrDefault(kv =>
                    kv.Key.SeatId == seatId &&
                    kv.Value.PendingChoice != null &&
                    kv.Value.PendingChoice.ChoiceId == choiceId);

                if (pendingEntry.Value == null || pendingEntry.Value.PendingChoice == null)
                {
                    var alreadyDone = _ledger.Values.FirstOrDefault(r =>
                        r.OwnerSeatId == seatId &&
                        r.Status == ActionExecutionStatus.Completed &&
                        r.PendingChoice == null);
                    return new SubmissionResult(false, alreadyDone != null, $"Pending choice {choiceId} is not active.", alreadyDone);
                }

                var choice = pendingEntry.Value.PendingChoice;
                if (selectedCardIds.Count < choice.MinSelect || selectedCardIds.Count > choice.MaxSelect)
                    return new SubmissionResult(false, false, $"Selection count {selectedCardIds.Count} outside [{choice.MinSelect}, {choice.MaxSelect}].", null);

                var candidateSet = new HashSet<uint>(choice.Candidates.Select(c => c.CombatCardId));
                var uniqueSelected = new HashSet<uint>();
                foreach (uint id in selectedCardIds)
                {
                    if (!candidateSet.Contains(id) || !uniqueSelected.Add(id))
                        return new SubmissionResult(false, false, $"Invalid or duplicate candidate card ID {id}.", null);
                }

                var completed = applyChoice(choice, selectedCardIds);
                _ledger[pendingEntry.Key] = completed;
                return new SubmissionResult(true, false, "Choice resolved and action completed.", completed);
            }
        }

        private void EngagePause(string reason)
        {
            IsInputPaused = true;
            PauseReason = reason;
        }

        private static bool ValidateSnapshotCore(int seatId, CombatSnapshot snapshot, out string error)
        {
            var seatSnapshot = snapshot.Seats.FirstOrDefault(s => s.SeatId == seatId);
            if (seatSnapshot == null)
            {
                error = $"Missing combat state for seat {seatId}.";
                return false;
            }

            if (seatSnapshot.CurrentEnergy < 0 || seatSnapshot.MaxEnergy < 0)
            {
                error = "Negative energy state.";
                return false;
            }

            if (snapshot.RngStreams.Count == 0)
            {
                error = "Missing RNG stream checkpoints.";
                return false;
            }

            error = string.Empty;
            return true;
        }

        private static bool ValidatePendingChoice(
            int seatId,
            ActionSettlementRecord record,
            CombatSnapshot snapshot,
            out string error)
        {
            var choice = record.PendingChoice!;
            var seatState = snapshot.Seats.First(s => s.SeatId == seatId);

            if (seatState.CurrentEnergy != record.EnergyAfter)
            {
                error = $"Energy mismatch: expected {record.EnergyAfter} after spend, snapshot has {seatState.CurrentEnergy}.";
                return false;
            }

            if (record.EnergyBefore - record.EnergySpent != record.EnergyAfter)
            {
                error = "Inconsistent energy arithmetic on settlement record.";
                return false;
            }

            var matchingPending = snapshot.PendingChoices.FirstOrDefault(p => p.ChoiceId == choice.ChoiceId && p.OwnerSeatId == seatId);
            if (matchingPending == null)
            {
                error = $"Snapshot missing pending choice {choice.ChoiceId}.";
                return false;
            }

            if (choice.Candidates.Count < choice.MinSelect)
            {
                error = "Snapshot has fewer candidate cards than required MinSelect.";
                return false;
            }

            var handById = seatState.Hand.ToDictionary(c => c.CombatCardId);
            foreach (var candidate in choice.Candidates)
            {
                if (!handById.TryGetValue(candidate.CombatCardId, out var handCard) || !candidate.Matches(handCard))
                {
                    error = $"Candidate card {candidate.CombatCardId} ({candidate.ModelId}) missing or mismatched in hand snapshot.";
                    return false;
                }
            }

            error = string.Empty;
            return true;
        }
    }
}
