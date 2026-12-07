using System;
using BetterConnection.Session;

namespace BetterConnection.Persistence
{
    public sealed class PersistedLanSeatCredential
    {
        public string HostFingerprint { get; set; } = string.Empty;
        public int SeatId { get; set; }
        public string RawToken { get; set; } = string.Empty;
        public DateTimeOffset IssuedUtc { get; set; }
    }

    public sealed class PersistedClientSessionBookmark
    {
        public ulong NetId { get; set; }
        public TransportKind Transport { get; set; } = TransportKind.ENet;
        public string HostIp { get; set; } = string.Empty;
        public ushort HostPort { get; set; }
        public ulong HostSteamId { get; set; }
        public ulong HostSteamLobbyId { get; set; }
        public int SeatId { get; set; }
        public string ReconnectToken { get; set; } = string.Empty;
        public long LastActionSeq { get; set; }
        public DateTimeOffset UpdatedUtc { get; set; }
    }

    /// <summary>
    /// Isolated storage helpers for LAN seat tokens, client reconnect bookmarks, and host checkpoints.
    /// Tests pass explicit temp directory paths so real game saves are never touched.
    /// </summary>
    public static class SessionCheckpointStore
    {
        public const int CurrentSchemaVersion = 1;

        public static void SaveLanCredential(string filePath, PersistedLanSeatCredential credential) =>
            AtomicJsonStore.Save(filePath, CurrentSchemaVersion, credential);

        public static LoadEnvelopeResult<PersistedLanSeatCredential> LoadLanCredential(string filePath) =>
            AtomicJsonStore.Load<PersistedLanSeatCredential>(filePath, CurrentSchemaVersion);

        public static void SaveClientBookmark(string filePath, PersistedClientSessionBookmark bookmark) =>
            AtomicJsonStore.Save(filePath, CurrentSchemaVersion, bookmark);

        public static LoadEnvelopeResult<PersistedClientSessionBookmark> LoadClientBookmark(string filePath) =>
            AtomicJsonStore.Load<PersistedClientSessionBookmark>(filePath, CurrentSchemaVersion);

        public static void SaveCombatCheckpoint(string filePath, CombatSnapshot snapshot) =>
            AtomicJsonStore.Save(filePath, CurrentSchemaVersion, snapshot);

        public static LoadEnvelopeResult<CombatSnapshot> LoadCombatCheckpoint(string filePath) =>
            AtomicJsonStore.Load<CombatSnapshot>(filePath, CurrentSchemaVersion);

        public static void SaveHostCheckpoint(string filePath, HostSessionCheckpoint checkpoint) =>
            AtomicJsonStore.Save(filePath, CurrentSchemaVersion, checkpoint);

        public static LoadEnvelopeResult<HostSessionCheckpoint> LoadHostCheckpoint(string filePath) =>
            LoadHostCheckpoint(filePath, allowBackup: true);

        public static LoadEnvelopeResult<HostSessionCheckpoint> LoadHostCheckpoint(string filePath, bool allowBackup) =>
            AtomicJsonStore.Load<HostSessionCheckpoint>(filePath, CurrentSchemaVersion, allowBackup);
    }
}
