using System;
using System.Collections.Generic;
using System.Linq;

namespace BetterConnection.Party
{
    /// <summary>
    /// Host-enforced lobby capacity bounds, minimum launch threshold, and wire encoding invariants
    /// shared across Session, GameAdapter, and automated verification.
    /// </summary>
    public static class PartyCapacityPolicy
    {
        public const int MinLaunchPlayers = 2;
        public const int DefaultHostCapacity = 4;
        public const int MinHostCapacity = 4;
        public const int MaxHostCapacity = 8;

        /// <summary>3 bits encode zero-based slot IDs 0..7 for up to 8 seats.</summary>
        public const int LobbySlotIdBitWidth = 3;

        /// <summary>4 bits encode player list lengths 0..15, covering an 8-player lobby roster.</summary>
        public const int LobbyPlayerCountBitWidth = 4;

        public const string ProtocolModId = "BetterConnectionForSts";
        public const string ProtocolVersion = "0.4.4-m4";
        public const string ProtocolModEntry = ProtocolModId + "-" + ProtocolVersion;

        public static int ClampHostCapacity(int requestedCapacity)
        {
            if (requestedCapacity < MinHostCapacity) return MinHostCapacity;
            if (requestedCapacity > MaxHostCapacity) return MaxHostCapacity;
            return requestedCapacity;
        }

        public static int ResolveSavedRunHostCapacity(int savedPlayerCount, int configuredCapacity)
        {
            int clampedConfig = ClampHostCapacity(configuredCapacity);
            int clampedSaved = savedPlayerCount <= 0
                ? MinHostCapacity
                : Math.Min(MaxHostCapacity, savedPlayerCount);
            return Math.Max(clampedConfig, clampedSaved);
        }

        public static bool CanJoinLobby(int currentPlayerCount, int maxPlayers) =>
            currentPlayerCount >= 0 && maxPlayers > 0 && currentPlayerCount < maxPlayers;

        public static bool CanLaunchLobby(int currentPlayerCount) =>
            currentPlayerCount >= MinLaunchPlayers;

        public static int AllocateFirstAvailableSlotId(IEnumerable<int> occupiedSlots, int maxPlayers)
        {
            if (occupiedSlots == null) throw new ArgumentNullException(nameof(occupiedSlots));
            var used = new HashSet<int>(occupiedSlots);
            for (int slot = 0; slot < maxPlayers; slot++)
            {
                if (!used.Contains(slot)) return slot;
            }
            return -1;
        }

        public static bool AreProtocolModsCompatible(
            IEnumerable<string>? localGameplayMods,
            IEnumerable<string>? remoteGameplayMods)
        {
            var local = new HashSet<string>(localGameplayMods ?? Enumerable.Empty<string>(), StringComparer.Ordinal);
            var remote = new HashSet<string>(remoteGameplayMods ?? Enumerable.Empty<string>(), StringComparer.Ordinal);
            return local.Contains(ProtocolModEntry) && local.SetEquals(remote);
        }
    }
}
