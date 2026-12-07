using System.Collections.Generic;
using BetterConnection.Session;
using BetterConnection.Transport;

namespace BetterConnection.M0.Tests
{
    internal static class M0TestHarness
    {
        public const ulong HostSteamId = 76561198000000001UL;
        public const ulong ClientSteamId = 76561198000000002UL;
        public const ulong Seed = 0x5EED1234ABCDUL;

        public static (ReconnectSessionCoordinator Coordinator, M0CombatSimulator Combat, FaultInjectableLoopbackBus Bus, string? ClientLanToken)
            CreateDualPlayerSession(TransportKind transport)
        {
            var verifier = new DualTransportSeatVerifier();
            var coordinator = new ReconnectSessionCoordinator(verifier);

            string? hostToken = null;
            string? clientToken = null;

            if (transport == TransportKind.Steam)
            {
                coordinator.RegisterSeat(new SeatIdentity(0, TransportKind.Steam, HostSteamId, null));
                coordinator.RegisterSeat(new SeatIdentity(1, TransportKind.Steam, ClientSteamId, null));
            }
            else
            {
                var hostCred = DualTransportSeatVerifier.IssueLanSeatToken();
                var clientCred = DualTransportSeatVerifier.IssueLanSeatToken();
                hostToken = hostCred.RawToken;
                clientToken = clientCred.RawToken;
                coordinator.RegisterSeat(new SeatIdentity(0, TransportKind.ENet, 0UL, hostCred.TokenHash));
                coordinator.RegisterSeat(new SeatIdentity(1, TransportKind.ENet, 0UL, clientCred.TokenHash));
            }

            _ = hostToken;
            var combat = CreateBaselineCombat();
            var bus = new FaultInjectableLoopbackBus(transport, coordinator, combat);
            return (coordinator, combat, bus, clientToken);
        }

        public static M0CombatSimulator CreateBaselineCombat()
        {
            var combat = new M0CombatSimulator("combat-m0-act1-01", Seed);
            combat.AddSeat(0, energy: 3, maxEnergy: 3, hand: new[]
            {
                new SimCardInstance(101, "CARD.BASH", 2, false, false, 0, 0, false),
                new SimCardInstance(102, "CARD.DEFEND_IRONCLAD", 1, false, false, 5, 0, false)
            });
            combat.AddSeat(1, energy: 3, maxEnergy: 3, hand: new[]
            {
                new SimCardInstance(201, "CARD.SURVIVOR", 1, false, true, 8, 0, false),
                new SimCardInstance(202, "CARD.STRIKE_SILENT", 1, false, false, 0, 0, false),
                new SimCardInstance(203, "CARD.DEFEND_SILENT", 1, false, false, 5, 0, false),
                new SimCardInstance(204, "CARD.NEUTRALIZE", 0, false, false, 0, 0, false),
                new SimCardInstance(205, "CARD.BACKFLIP", 1, false, false, 5, 0, true)
            });
            return combat;
        }
    }
}
