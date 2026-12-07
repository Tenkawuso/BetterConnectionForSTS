using System;
using System.Collections.Generic;
using BetterConnection.Session;

namespace BetterConnection.Transport
{
    public enum TransportFactKind
    {
        Connected = 1,
        Disconnected = 2,
        RejectedAuth = 3,
        SubmitSent = 4,
        SubmitDropped = 5,
        AckSent = 6,
        AckDropped = 7,
        StalePacketIgnored = 8,
        ReconnectReconciled = 9
    }

    public sealed class TransportFact
    {
        public TransportFact(string endpointRole, TransportKind transport, TransportFactKind kind, int seatId, long generation, string detail)
        {
            TimestampUtc = DateTimeOffset.UtcNow;
            EndpointRole = endpointRole;
            Transport = transport;
            Kind = kind;
            SeatId = seatId;
            Generation = generation;
            Detail = detail;
        }

        public DateTimeOffset TimestampUtc { get; }
        public string EndpointRole { get; }
        public TransportKind Transport { get; }
        public TransportFactKind Kind { get; }
        public int SeatId { get; }
        public long Generation { get; }
        public string Detail { get; }

        public override string ToString() =>
            $"[{EndpointRole}/{Transport}] {Kind} seat={SeatId} gen={Generation}: {Detail}";
    }

    /// <summary>
    /// Fault-injectable two-endpoint (Host/Client) loopback bus for M0 verification of
    /// Steam and ENet disconnect-before-accept, ack-loss-after-accept, and stale generation rejection.
    /// </summary>
    public sealed class FaultInjectableLoopbackBus
    {
        private readonly List<TransportFact> _facts = new List<TransportFact>();

        public FaultInjectableLoopbackBus(
            TransportKind transport,
            ReconnectSessionCoordinator coordinator,
            M0CombatSimulator hostCombat)
        {
            Transport = transport;
            Coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
            HostCombat = hostCombat ?? throw new ArgumentNullException(nameof(hostCombat));
        }

        public TransportKind Transport { get; }
        public ReconnectSessionCoordinator Coordinator { get; }
        public M0CombatSimulator HostCombat { get; }
        public IReadOnlyList<TransportFact> Facts => _facts;

        public bool DropNextClientToHostSubmit { get; set; }
        public bool DropNextHostToClientAck { get; set; }

        /// <summary>
        /// Simulates client submitting PlayCardAction over the wire. Returns whether the client received the ACK.
        /// </summary>
        public (bool DeliveredToHost, bool ClientReceivedAck, SubmissionResult? HostResult) SendPlayCard(
            int seatId,
            long clientGeneration,
            long clientActionSeq,
            uint cardCombatId)
        {
            RecordFact("Client", TransportFactKind.SubmitSent, seatId, clientGeneration, $"seq={clientActionSeq} card={cardCombatId}");

            if (DropNextClientToHostSubmit)
            {
                DropNextClientToHostSubmit = false;
                RecordFact("Network", TransportFactKind.SubmitDropped, seatId, clientGeneration, $"Dropped client->host submit seq={clientActionSeq}");
                Coordinator.MarkSeatDisconnected(seatId, clientGeneration, "Disconnected before host accepted action");
                RecordFact("Host", TransportFactKind.Disconnected, seatId, clientGeneration, "Peer dropped before submit arrival");
                return (false, false, null);
            }

            var hostResult = Coordinator.SubmitPlayCard(
                seatId,
                clientGeneration,
                clientActionSeq,
                () => HostCombat.ExecutePlayCard(seatId, clientActionSeq, cardCombatId));

            if (!hostResult.Accepted)
            {
                RecordFact("Host", TransportFactKind.StalePacketIgnored, seatId, clientGeneration, hostResult.Reason);
                return (true, false, hostResult);
            }

            if (DropNextHostToClientAck)
            {
                DropNextHostToClientAck = false;
                RecordFact("Network", TransportFactKind.AckDropped, seatId, clientGeneration, $"Dropped host->client ACK seq={clientActionSeq}");
                Coordinator.MarkSeatDisconnected(seatId, clientGeneration, "Disconnected after host acceptance (ACK lost)");
                RecordFact("Host", TransportFactKind.Disconnected, seatId, clientGeneration, "Peer dropped after energy deduction");
                return (true, false, hostResult);
            }

            RecordFact("Client", TransportFactKind.AckSent, seatId, clientGeneration, $"Received host settlement status={hostResult.Record?.Status}");
            return (true, true, hostResult);
        }

        /// <summary>Performs identity authentication, snapshot reconciliation, and pause-barrier release.</summary>
        public (bool Authenticated, long NewGeneration, RecoveryOutcome? Outcome, bool PauseReleased) ReconnectAndReconcile(
            int seatId,
            ulong platformUserId,
            string? rawCredential,
            long clientLastKnownActionSeq)
        {
            if (!Coordinator.AuthenticateAndClaimSeat(seatId, Transport, platformUserId, rawCredential, out long newGen, out string rejectReason))
            {
                RecordFact("Host", TransportFactKind.RejectedAuth, seatId, 0, rejectReason);
                return (false, 0, null, false);
            }

            RecordFact("Host", TransportFactKind.Connected, seatId, newGen, "Seat identity verified; old generation fenced");
            var snapshot = HostCombat.CreateSnapshot();
            var outcome = Coordinator.ReconcileReconnect(seatId, newGen, clientLastKnownActionSeq, snapshot);
            RecordFact("Host", TransportFactKind.ReconnectReconciled, seatId, newGen, $"{outcome.Kind}: {outcome.Message}");

            bool released = Coordinator.TryReleasePause(out _);
            return (true, newGen, outcome, released);
        }

        public SubmissionResult SendChoiceSelection(int seatId, long clientGeneration, uint choiceId, IReadOnlyList<uint> selectedCardIds)
        {
            var result = Coordinator.SubmitChoiceSelection(
                seatId,
                clientGeneration,
                choiceId,
                selectedCardIds,
                (choice, ids) => HostCombat.ResolvePendingChoice(choice, ids));

            if (!result.Accepted)
            {
                RecordFact("Host", TransportFactKind.StalePacketIgnored, seatId, clientGeneration, result.Reason);
            }
            return result;
        }

        private void RecordFact(string role, TransportFactKind kind, int seatId, long generation, string detail)
        {
            _facts.Add(new TransportFact(role, Transport, kind, seatId, generation, detail));
        }
    }
}
