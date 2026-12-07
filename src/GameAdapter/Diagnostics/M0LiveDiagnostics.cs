using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using BetterConnection.Party;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Runs;

namespace BetterConnection.GameAdapter.Diagnostics
{
    /// <summary>
    /// Per-process structured logger, CLI flag parser, and control-command reader for M0 dual-instance verification.
    /// Avoids sharing Godot log files by writing per-process files under LocalAppData.
    /// </summary>
    internal static class M0LiveDiagnostics
    {
        private static readonly object FileLock = new object();
        private static readonly ConcurrentQueue<string> ControlQueue = new ConcurrentQueue<string>();
        private static string? _logFilePath;
        private static string? _controlFilePath;
        private static string _role = "unknown";
        private static int _initialized;

        public static string Role => _role;
        public static string LogFilePath => _logFilePath ?? string.Empty;
        internal static string DataDirectory { get; } = Path.GetFullPath(
            Environment.GetEnvironmentVariable("BC_M0_DATA_DIR") ?? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BetterConnectionForSts"));
        public static bool ArmDropAfterAcceptOnce { get; set; }
        public static bool ArmDropBeforeAcceptOnce { get; set; }
        public static bool ArmClientSuppressAckOnce { get; set; }
        public static bool ArmBadSeatClaimOnce { get; set; }
        public static bool ArmOmitRejoinSyncOnce { get; set; }
        public static bool ArmMissingEventRecoveryOnce { get; set; }
        public static bool ArmOmitFirstSeatTicketOnce { get; set; }
        public static bool SkipLanSeatCommit { get; set; }
        public static bool SkipLanSeatConfirmation { get; set; }
        public static bool ArmRejectRecoverySnapshotOnce { get; set; }
        public static bool ForceBadSeatClaim { get; set; }
        public static bool AutoReconnectEnabled { get; set; }
        public static bool M3TestEnabled { get; private set; }
        public static bool TestControlsEnabled { get; private set; }
        public static string? ExplicitSeatToken { get; private set; }
        public static ushort? ForcedENetPort { get; private set; }
        public static string? ForcedENetIp { get; private set; }
        public static int SpendResourcesCallCount => Volatile.Read(ref _spendResourcesCallCount);

        private static int _spendResourcesCallCount;

        public static void EnsureInitialized()
        {
            if (Interlocked.Exchange(ref _initialized, 1) != 0)
            {
                return;
            }

            string[] args = Environment.GetCommandLineArgs();
            _role = DetectRoleFromArgs(args);
            M3TestEnabled = HasFlag(args, "--bc-m3-test");
            TestControlsEnabled = M3TestEnabled || HasFlag(args, "--bc-test-controls") ||
                (HasFlag(args, "--headless") && HasFlag(args, "--bc-role"));
            ExplicitSeatToken = TestControlsEnabled ? TryGetArgValue(args, "--bc-seat-token") : null;
            ForcedENetIp = TestControlsEnabled ? TryGetArgValue(args, "--bc-enet-ip") : null;
            if (TestControlsEnabled && ushort.TryParse(TryGetArgValue(args, "--bc-enet-port"), out ushort forcedPort) && forcedPort > 0)
            {
                ForcedENetPort = forcedPort;
            }
            ArmDropAfterAcceptOnce = TestControlsEnabled && HasFlag(args, "--bc-drop-after-accept");
            ArmDropBeforeAcceptOnce = TestControlsEnabled && HasFlag(args, "--bc-drop-before-accept");
            ArmClientSuppressAckOnce = TestControlsEnabled && HasFlag(args, "--bc-suppress-ack");
            ArmBadSeatClaimOnce = TestControlsEnabled && HasFlag(args, "--bc-bad-claim");
            AutoReconnectEnabled = !TestControlsEnabled || !HasFlag(args, "--bc-no-auto-reconnect");
            if (TestControlsEnabled && int.TryParse(TryGetArgValue(args, "--bc-max-players"), out int configuredMaxPlayers))
            {
                HostCapacitySettings.SetCapacity(configuredMaxPlayers);
            }

            string logsDir = Path.Combine(DataDirectory, "logs");
            Directory.CreateDirectory(logsDir);

            string stamp = DateTimeOffset.UtcNow.ToString("yyyyMMdd_HHmmss");
            _logFilePath = Path.Combine(logsDir, $"m0_{_role}_{Environment.ProcessId}_{stamp}.log");
            PrepareControlFilePath();

            WriteLine($"=== BetterConnection Live Log Started | role={_role} pid={Environment.ProcessId} testControls={TestControlsEnabled} ===");
        }

        public static void UpdateRole(string role)
        {
            EnsureInitialized();
            if (string.IsNullOrWhiteSpace(role) || string.Equals(_role, role, StringComparison.Ordinal))
            {
                return;
            }

            _role = role;
            PrepareControlFilePath();
            WriteLine($"RoleUpdated={_role}");
        }

        private static void PrepareControlFilePath()
        {
            if (!TestControlsEnabled) return;
            string controlDir = Path.Combine(DataDirectory, "control");
            Directory.CreateDirectory(controlDir);
            _controlFilePath = Path.Combine(controlDir, $"{_role}.cmd");
        }

        public static int IncrementSpendResourcesCallCount() => Interlocked.Increment(ref _spendResourcesCallCount);

        public static void WriteLine(string message)
        {
            EnsureInitialized();
            string entry = $"[BC.M0][{_role}][{DateTimeOffset.UtcNow:HH:mm:ss.fff}] {message}";
            lock (FileLock)
            {
                if (!string.IsNullOrEmpty(_logFilePath))
                {
                    File.AppendAllText(_logFilePath, entry + Environment.NewLine, Encoding.UTF8);
                }
            }

            try
            {
                Log.Info(entry, 2);
            }
            catch
            {
                // Ignored outside Godot runtime.
            }
        }

        public static bool TryDequeueControlCommand(out string command)
        {
            EnsureInitialized();
            command = string.Empty;
            if (!TestControlsEnabled) return false;
            PollControlFile();
            return ControlQueue.TryDequeue(out command!);
        }

        public static void LogCombatSnapshot(string stage, ulong focusNetId = 0)
        {
            try
            {
                var runManager = RunManager.Instance;
                var combatManager = CombatManager.Instance;
                var runState = runManager?.DebugOnlyGetState();
                var combatState = combatManager?.DebugOnlyGetState();

                if (runState == null)
                {
                    WriteLine($"Snapshot[{stage}] runState=null");
                    return;
                }

                var sb = new StringBuilder();
                sb.Append($"Snapshot[{stage}] netId={runManager?.NetService?.NetId ?? 0} focus={focusNetId} ");
                sb.Append($"inCombat={combatManager?.IsInProgress ?? false} combatPaused={combatManager?.IsPaused ?? false} ");
                sb.Append($"execPaused={runManager?.ActionExecutor?.IsPaused ?? false} spendCount={SpendResourcesCallCount} ");

                if (combatState != null)
                {
                    sb.Append($"round={combatState.RoundNumber} side={combatState.CurrentSide} ");
                    var enemies = string.Join(
                        ";",
                        combatState.Enemies.Select(e => $"{e.ModelId}:{e.CombatId}:{e.CurrentHp}/{e.MaxHp}:blk={e.Block}"));
                    sb.Append($"enemies=[{enemies}] ");
                }

                if (runState.Rng != null)
                {
                    var rng = runState.Rng;
                    sb.Append($"rng=(shuffle:{rng.Shuffle.ToSerializable().counter},cardSel:{rng.CombatCardSelection.ToSerializable().counter},targets:{rng.CombatTargets.ToSerializable().counter},gen:{rng.CombatCardGeneration.ToSerializable().counter},ai:{rng.MonsterAi.ToSerializable().counter}) ");
                }

                foreach (Player p in runState.Players)
                {
                    if (focusNetId != 0 && p.NetId != focusNetId && runState.Players.Count > 2)
                    {
                        continue;
                    }

                    var pcs = p.PlayerCombatState;
                    int energy = pcs?.Energy ?? -1;
                    int block = p.Creature?.Block ?? -1;
                    int hp = p.Creature?.CurrentHp ?? -1;
                    string hand = FormatPile(pcs?.Hand);
                    string play = FormatPile(pcs?.PlayPile);
                    string discard = FormatPile(pcs?.DiscardPile);
                    string draw = FormatPile(pcs?.DrawPile);
                    string orbs = pcs?.OrbQueue?.Orbs is { Count: > 0 } queueOrbs
                        ? ",orbs=[" + string.Join(",", queueOrbs.Select(o => $"{o.Id.Entry}:p={o.PassiveVal}:e={o.EvokeVal}")) + "]"
                        : string.Empty;
                    sb.Append($"| P({p.NetId}):hp={hp},e={energy},blk={block},hand=[{hand}],play=[{play}],discard=[{discard}],drawCount={(pcs?.DrawPile?.Cards?.Count ?? -1)},draw=[{draw}]{orbs} ");
                }

                WriteLine(sb.ToString());
            }
            catch (Exception ex)
            {
                WriteLine($"Snapshot[{stage}] error={ex.GetType().Name}:{ex.Message}");
            }
        }

        private static string FormatPile(CardPile? pile)
        {
            if (pile?.Cards == null) return string.Empty;
            var db = NetCombatCardDb.Instance;
            return string.Join(",", pile.Cards.Select(c =>
            {
                uint cid = 0;
                if (db != null) db.TryGetCardId(c, out cid);
                return $"{c.Id.Entry}#{cid}";
            }));
        }

        private static void PollControlFile()
        {
            if (string.IsNullOrEmpty(_controlFilePath) || !File.Exists(_controlFilePath))
            {
                return;
            }

            try
            {
                string[] lines;
                string claimPath = _controlFilePath + ".processing";
                lock (FileLock)
                {
                    if (!File.Exists(_controlFilePath))
                    {
                        return;
                    }
                    File.Move(_controlFilePath, claimPath, overwrite: true);
                }

                try
                {
                    lines = File.ReadAllLines(claimPath, Encoding.UTF8);
                }
                finally
                {
                    if (File.Exists(claimPath)) File.Delete(claimPath);
                }

                foreach (string raw in lines)
                {
                    string trimmed = raw.Trim();
                    if (!string.IsNullOrEmpty(trimmed) && !trimmed.StartsWith("#", StringComparison.Ordinal))
                    {
                        ControlQueue.Enqueue(trimmed);
                    }
                }
            }
            catch
            {
                // Retry on next frame if writer still holds lock.
            }
        }

        private static string DetectRoleFromArgs(string[] args)
        {
            string? explicitRole = TryGetArgValue(args, "--bc-role");
            if (!string.IsNullOrWhiteSpace(explicitRole))
            {
                return explicitRole.Trim().ToLowerInvariant();
            }

            foreach (string arg in args)
            {
                if (arg.Contains("--fastmp=host", StringComparison.OrdinalIgnoreCase)) return "host";
                if (arg.Contains("--fastmp=join", StringComparison.OrdinalIgnoreCase)) return "client";
            }

            string? envRole = Environment.GetEnvironmentVariable("BC_ROLE");
            return string.IsNullOrWhiteSpace(envRole) ? "unknown" : envRole.ToLowerInvariant();
        }

        private static bool HasFlag(string[] args, string flagName)
        {
            return args.Any(a => string.Equals(a, flagName, StringComparison.OrdinalIgnoreCase) ||
                                 a.StartsWith(flagName + "=", StringComparison.OrdinalIgnoreCase));
        }

        internal static string? TryGetArgValuePublic(string name) =>
            TryGetArgValue(Environment.GetCommandLineArgs(), name);

        private static string? TryGetArgValue(string[] args, string key)
        {
            string prefix = key + "=";
            foreach (string arg in args)
            {
                if (arg.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    return arg.Substring(prefix.Length);
                }
            }
            return null;
        }
    }
}
