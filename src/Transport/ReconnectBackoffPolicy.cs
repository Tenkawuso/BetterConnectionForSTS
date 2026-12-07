using System;

namespace BetterConnection.Transport
{
    /// <summary>
    /// Exponential backoff scheduler for automatic reconnect attempts (1s, 2s, 4s, 8s cap).
    /// </summary>
    public sealed class ReconnectBackoffPolicy
    {
        private static readonly int[] DefaultDelaysSeconds = { 1, 2, 4, 8 };
        private readonly int[] _scheduleSeconds;
        private int _attemptIndex;

        public ReconnectBackoffPolicy(int[]? scheduleSeconds = null)
        {
            if (scheduleSeconds == null || scheduleSeconds.Length == 0)
            {
                _scheduleSeconds = DefaultDelaysSeconds;
            }
            else
            {
                _scheduleSeconds = scheduleSeconds;
            }
        }

        public int AttemptCount => _attemptIndex;

        public static TimeSpan GetDelayForAttempt(int zeroBasedAttempt, int[]? scheduleSeconds = null)
        {
            int[] table = (scheduleSeconds == null || scheduleSeconds.Length == 0)
                ? DefaultDelaysSeconds
                : scheduleSeconds;
            int clamped = Math.Max(0, Math.Min(zeroBasedAttempt, table.Length - 1));
            return TimeSpan.FromSeconds(table[clamped]);
        }

        public TimeSpan NextDelay()
        {
            TimeSpan delay = GetDelayForAttempt(_attemptIndex, _scheduleSeconds);
            _attemptIndex++;
            return delay;
        }

        public void Reset() => _attemptIndex = 0;
    }
}
