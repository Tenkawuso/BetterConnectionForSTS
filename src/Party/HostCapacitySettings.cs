using System.Threading;

namespace BetterConnection.Party
{
    /// <summary>
    /// Thread-safe holder for the host's configured maximum lobby capacity (4..8, default 4).
    /// </summary>
    public static class HostCapacitySettings
    {
        private static int _configuredCapacity = PartyCapacityPolicy.DefaultHostCapacity;

        public static int ConfiguredCapacity => Volatile.Read(ref _configuredCapacity);

        public static int SetCapacity(int requestedCapacity)
        {
            int clamped = PartyCapacityPolicy.ClampHostCapacity(requestedCapacity);
            Volatile.Write(ref _configuredCapacity, clamped);
            return clamped;
        }

        public static int CycleNextCapacity()
        {
            int current = ConfiguredCapacity;
            int next = current >= PartyCapacityPolicy.MaxHostCapacity
                ? PartyCapacityPolicy.MinHostCapacity
                : current + 1;
            return SetCapacity(next);
        }

        public static int ResolveForSavedRun(int savedPlayerCount) =>
            PartyCapacityPolicy.ResolveSavedRunHostCapacity(savedPlayerCount, ConfiguredCapacity);
    }
}
