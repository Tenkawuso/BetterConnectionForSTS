using System.Collections.Generic;
using BetterConnection.Party;
using Xunit;

namespace BetterConnection.M0.Tests
{
    public sealed class M2PartyAndProtocolTests
    {
        [Theory]
        [InlineData(0, 4)]
        [InlineData(2, 4)]
        [InlineData(4, 4)]
        [InlineData(5, 5)]
        [InlineData(8, 8)]
        [InlineData(12, 8)]
        public void PartyCapacityPolicy_ClampsAndResolvesSavedCapacity(int requestedOrSaved, int expected)
        {
            if (requestedOrSaved is >= 4 and <= 8)
            {
                Assert.Equal(expected, PartyCapacityPolicy.ClampHostCapacity(requestedOrSaved));
            }

            Assert.Equal(expected, PartyCapacityPolicy.ResolveSavedRunHostCapacity(requestedOrSaved, 4));
        }

        [Fact]
        public void PartyCapacityPolicy_AllowsMinTwoToLaunch_AndAllocatesSlotsUpToEight()
        {
            Assert.False(PartyCapacityPolicy.CanLaunchLobby(1));
            Assert.True(PartyCapacityPolicy.CanLaunchLobby(2));
            Assert.True(PartyCapacityPolicy.CanLaunchLobby(8));

            Assert.True(PartyCapacityPolicy.CanJoinLobby(7, 8));
            Assert.False(PartyCapacityPolicy.CanJoinLobby(8, 8));
            Assert.False(PartyCapacityPolicy.CanJoinLobby(4, 4));

            var slots = new List<int>();
            for (int i = 0; i < 8; i++)
            {
                int next = PartyCapacityPolicy.AllocateFirstAvailableSlotId(slots, 8);
                Assert.Equal(i, next);
                slots.Add(next);
            }
            Assert.Equal(-1, PartyCapacityPolicy.AllocateFirstAvailableSlotId(slots, 8));
        }

        [Fact]
        public void HostCapacitySettings_CyclesFourThroughEight_AndPreservesSavedSeats()
        {
            HostCapacitySettings.SetCapacity(PartyCapacityPolicy.DefaultHostCapacity);
            Assert.Equal(4, HostCapacitySettings.ConfiguredCapacity);

            Assert.Equal(5, HostCapacitySettings.CycleNextCapacity());
            Assert.Equal(6, HostCapacitySettings.CycleNextCapacity());
            Assert.Equal(7, HostCapacitySettings.CycleNextCapacity());
            Assert.Equal(8, HostCapacitySettings.CycleNextCapacity());
            Assert.Equal(4, HostCapacitySettings.CycleNextCapacity());

            Assert.Equal(7, HostCapacitySettings.ResolveForSavedRun(7));
            HostCapacitySettings.SetCapacity(8);
            Assert.Equal(8, HostCapacitySettings.ResolveForSavedRun(5));
            HostCapacitySettings.SetCapacity(4);
        }

        [Fact]
        public void PartyCapacityPolicy_RequiresMatchingProtocolModEntry()
        {
            Assert.True(PartyCapacityPolicy.AreProtocolModsCompatible(
                new[] { PartyCapacityPolicy.ProtocolModEntry },
                new[] { PartyCapacityPolicy.ProtocolModEntry }));

            Assert.False(PartyCapacityPolicy.AreProtocolModsCompatible(
                new[] { PartyCapacityPolicy.ProtocolModEntry },
                new[] { "BetterConnectionForSts-0.4.2-m4" }));

            Assert.False(PartyCapacityPolicy.AreProtocolModsCompatible(
                new[] { PartyCapacityPolicy.ProtocolModEntry },
                new[] { "BetterConnectionForSts-0.3.0-m3" }));

            Assert.False(PartyCapacityPolicy.AreProtocolModsCompatible(
                new[] { PartyCapacityPolicy.ProtocolModEntry },
                new[] { "BetterConnectionForSts-0.2.1-m2" }));

            Assert.False(PartyCapacityPolicy.AreProtocolModsCompatible(
                new[] { PartyCapacityPolicy.ProtocolModEntry },
                new[] { "BetterConnectionForSts-0.2.0-m2" }));

            Assert.False(PartyCapacityPolicy.AreProtocolModsCompatible(
                new[] { PartyCapacityPolicy.ProtocolModEntry },
                new[] { "BetterConnectionForSts-0.1.0-m0" }));

            Assert.False(PartyCapacityPolicy.AreProtocolModsCompatible(
                new[] { PartyCapacityPolicy.ProtocolModEntry },
                new string[0]));
        }
    }
}
