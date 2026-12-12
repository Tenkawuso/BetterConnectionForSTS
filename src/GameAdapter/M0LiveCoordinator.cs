using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BetterConnection.GameAdapter.Diagnostics;
using BetterConnection.GameAdapter.Hydration;
using BetterConnection.GameAdapter.UI;
using BetterConnection.GameAdapter.Wire;
using BetterConnection.Persistence;
using BetterConnection.Session;
using BetterConnection.Transport;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Actions;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.MonsterMoves.MonsterMoveStateMachine;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Connection;
using MegaCrit.Sts2.Core.Multiplayer.Transport.ENet;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Multiplayer.Transport.Steam;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Cards.Holders;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Nodes.Screens.CharacterSelect;
using MegaCrit.Sts2.Core.Nodes.Screens.CustomRun;
using MegaCrit.Sts2.Core.Nodes.Screens.DailyRun;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;

namespace BetterConnection.GameAdapter
{
    /// <summary>
    /// Coordinates live M0 session authority, seat identity tickets, action idempotency ledger,
    /// disconnect pause barriers, and client outbox reconciliation inside the running STS2 process.
    /// </summary>
    internal static class M0LiveCoordinator
    {
        private static readonly object Sync = new object();

        private static readonly ConcurrentDictionary<ulong, M0ActionEnvelopePayload> LatestPendingClientEnvelope =
            new ConcurrentDictionary<ulong, M0ActionEnvelopePayload>();

        private static readonly ConcurrentDictionary<ulong, PendingChoiceSnapshot> ActiveChoiceByNetId =
            new ConcurrentDictionary<ulong, PendingChoiceSnapshot>();

        private static readonly ConcurrentDictionary<ulong, List<M0LedgerEntryDto>> HostLedgerHistoryByNetId =
            new ConcurrentDictionary<ulong, List<M0LedgerEntryDto>>();

        private static readonly ConcurrentDictionary<ulong, long> ClientExpectedSeqByNetId =
            new ConcurrentDictionary<ulong, long>();

        private static readonly ConcurrentDictionary<ulong, SeatIdentity> SeatsByNetId =
            new ConcurrentDictionary<ulong, SeatIdentity>();

        private static readonly ConcurrentDictionary<ulong, string> RawTokensByNetId =
            new ConcurrentDictionary<ulong, string>();

        private static readonly ConcurrentDictionary<ulong, string> PresentedClaimTokensByNetId =
            new ConcurrentDictionary<ulong, string>();

        private static readonly ConcurrentDictionary<ulong, (int SeatId, long Generation, string Token)> VerifiedRejoinCache =
            new ConcurrentDictionary<ulong, (int SeatId, long Generation, string Token)>();

        private static readonly HashSet<ulong> InitialTicketDelivered = new HashSet<ulong>();
        private static readonly Dictionary<ulong, long> RejectedRecoveryByPeer = new();

        private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = true
        };

        private static ReconnectSessionCoordinator? _hostSession;
        private static NetHostGameService? _sessionHostService;
        private static DualTransportSeatVerifier? _verifier;
        private static readonly ConditionalWeakTable<NetClientGameService, M0RejoinSyncPayload> RejoinSyncByConnection = new();
        private static M0SeatTicketPayload? _clientTicket;
        private static PersistedClientSessionBookmark? _clientBookmark;
        private sealed record ClientJoinSession(int Epoch, bool IsFirstLanJoin, PersistedClientSessionBookmark? StagedSeat);
        private sealed record PendingLanLobby(NetClientGameService Service, ENetClientConnectionInitializer Endpoint);
        private static readonly ConditionalWeakTable<NetClientGameService, ClientJoinSession> ClientJoinSessions = new();
        private static readonly ConditionalWeakTable<IClientConnectionInitializer, PersistedClientSessionBookmark> StagedLanJoins = new();
        private const string StagedLanDirectory = "pending_lan_seats";
        private static PendingLanLobby? _pendingLanLobby;
        private static int _clientSessionEpoch;
        private static readonly ReconnectBackoffPolicy ClientBackoff = new ReconnectBackoffPolicy(new[] { 1, 2, 4, 4 });
        private static int _clientJoinInFlight;
        private static int _nativeJoinFlows;
        private static int _autoReconnectEpoch;
        private static int _autoReconnectScheduledEpoch;
        private static int _suppressNextAutoReconnect;
        private static int _clientRejectedByHost;
        private static long _hostCheckpointSeq;
        private static LoadRunLobby? _checkpointLoadLobby;
        private static long _clientSeqCounter;
        private static bool _suppressNextVanillaActionEnqueuedToPeer;
        private static ulong _suppressTargetPeerId;
        private static ulong _suppressSidebandAckPeerId;
        private static ulong _disconnectAfterSpendPeerId;
        private static ulong _pendingDisconnectPeerId;
        private static DateTimeOffset _pendingDisconnectReadyAtUtc;
        private static long _lastActionSeqOnHostExecution;
        private static ulong _lastActionOwnerOnHostExecution;
        private static M3ActionEvidence? _m3CombatRequest;

        public static bool IsHostInputPaused => _sessionHostService != null && ReferenceEquals(RunManager.Instance?.NetService, _sessionHostService) &&
            _hostSession?.IsInputPaused == true;

        public static bool ShouldPreserveDisconnectedPeer(ulong peerId) =>
            RunManager.Instance?.NetService is NetHostGameService host &&
            ReferenceEquals(host, _sessionHostService) &&
            SeatsByNetId.ContainsKey(peerId);

        public static bool HasActiveChoice(ulong netId) => ActiveChoiceByNetId.ContainsKey(netId);

        public static bool ShouldKeepCombatPausedForBarrier() =>
            IsHostInputPaused && CombatManager.Instance?.IsInProgress == true;

        internal static bool ShouldBlockHostCombatInput(out string reason)
        {
            if (IsHostInputPaused)
            {
                reason = "HostPauseBarrier";
                return true;
            }

            reason = string.Empty;
            return false;
        }

        public static bool IsVerifiedHostPeer(ulong peerId)
        {
            lock (Sync)
            {
                if (_hostSession == null || !SeatsByNetId.TryGetValue(peerId, out var identity)) return false;
                var seat = _hostSession.GetSeat(identity.SeatId);
                return seat.IsConnected && seat.IsVerified;
            }
        }

        public static bool IsCurrentClientGeneration(NetClientGameService client, long generation) =>
            _clientTicket is { } ticket && ticket.NetId == client.NetId && ticket.ConnectionGeneration == generation;

        internal static (int SeatId, long Generation)? GetM3ActionSeat(ulong netId, bool host)
        {
            if (!host)
            {
                return RunManager.Instance?.NetService is NetClientGameService client && client.NetId == netId &&
                    _clientTicket is { } ticket && ticket.NetId == netId ? (ticket.SeatId, ticket.ConnectionGeneration) : null;
            }

            lock (Sync)
            {
                if (RunManager.Instance?.NetService is not NetHostGameService hostService || hostService.NetId == netId ||
                    !ReferenceEquals(hostService, _sessionHostService) || _hostSession == null || _hostSession.IsInputPaused ||
                    !SeatsByNetId.TryGetValue(netId, out var identity)) return null;

                var seat = _hostSession.GetSeat(identity.SeatId);
                return seat.IsConnected && seat.IsVerified ? (identity.SeatId, seat.ConnectionGeneration) : null;
            }
        }

        public static M0RejoinSyncPayload? TakeRejoinSync(NetClientGameService client)
        {
            if (!CanUseClientConnection(client) || !RejoinSyncByConnection.TryGetValue(client, out var payload)) return null;
            RejoinSyncByConnection.Remove(client);
            return payload;
        }

        public static bool IsHydratingClientCombat { get; set; }

        public static bool ShouldSuppressOutgoingActionEnqueued(ulong targetPeerId)
        {
            lock (Sync)
            {
                if (_suppressNextVanillaActionEnqueuedToPeer &&
                    (_suppressTargetPeerId == 0 || _suppressTargetPeerId == targetPeerId))
                {
                    _suppressNextVanillaActionEnqueuedToPeer = false;
                    _suppressTargetPeerId = 0;
                    return true;
                }
                return false;
            }
        }

        private static TransportKind GetHostTransport(NetHostGameService hostService) =>
            hostService.NetHost is SteamHost ? TransportKind.Steam : TransportKind.ENet;

        public static void EnsureHostSessionInitialized(NetHostGameService hostService, IEnumerable<ulong> playerNetIds,
            IReadOnlyDictionary<ulong, string>? stagedTokens = null)
        {
            ulong hostNetId = hostService.NetId;
            TransportKind transport = GetHostTransport(hostService);
            lock (Sync)
            {
                if (!ReferenceEquals(_sessionHostService, hostService))
                {
                    ResetHostRuntimeState();
                    PresentedClaimTokensByNetId.Clear();
                    _sessionHostService = hostService;
                    _hostSession = null;
                }

                if (_verifier == null)
                {
                    _verifier = new DualTransportSeatVerifier();
                }

                if (_hostSession == null)
                {
                    _hostSession = new ReconnectSessionCoordinator(_verifier);
                }

                if (!SeatsByNetId.ContainsKey(hostNetId))
                {
                    var hostToken = DualTransportSeatVerifier.IssueLanSeatToken();
                    var hostSeat = new SeatIdentity(0, transport, hostNetId, hostToken.TokenHash);
                    _hostSession.RegisterSeat(hostSeat);
                    SeatsByNetId[hostNetId] = hostSeat;
                    RawTokensByNetId[hostNetId] = hostToken.RawToken;
                }

                int nextSeatId = Math.Max(1, SeatsByNetId.Count);
                foreach (ulong remoteId in playerNetIds.Where(id => id != 0 && id != hostNetId).Distinct().OrderBy(id => id))
                {
                    if (SeatsByNetId.ContainsKey(remoteId)) continue;

                    string rawToken = (stagedTokens != null && stagedTokens.TryGetValue(remoteId, out var stagedToken)) ? stagedToken :
                        !string.IsNullOrEmpty(M0LiveDiagnostics.ExplicitSeatToken)
                        ? M0LiveDiagnostics.ExplicitSeatToken!
                        : DualTransportSeatVerifier.IssueLanSeatToken().RawToken;
                    string tokenHash = DualTransportSeatVerifier.HashToken(rawToken);
                    var seat = new SeatIdentity(nextSeatId++, transport, remoteId, tokenHash);
                    _hostSession.RegisterSeat(seat);
                    SeatsByNetId[remoteId] = seat;
                    RawTokensByNetId[remoteId] = rawToken;
                }

                M0LiveDiagnostics.UpdateRole("host");
            }
        }

        public static void OnHostRunStarted(NetHostGameService hostService, IEnumerable<ulong> playerNetIds)
        {
            ulong[] allIds = playerNetIds.Distinct().ToArray();
            EnsureHostSessionInitialized(hostService, allIds);

            foreach (ulong remoteId in allIds)
            {
                if (remoteId == 0 || remoteId == hostService.NetId) continue;

                PresentedClaimTokensByNetId.TryRemove(remoteId, out _);
                VerifiedRejoinCache.TryRemove(remoteId, out _);

                M0SeatTicketPayload? ticket = null;
                lock (Sync)
                {
                    if (InitialTicketDelivered.Add(remoteId))
                    {
                        ticket = BuildTicketLocked(remoteId);
                    }
                }

                if (ticket != null)
                {
                    M0SidebandChannel.SendToClient(hostService, remoteId, M0SidebandKind.SeatTicket, ticket);
                }
            }
        }

        public static void OnHostClientConnected(ulong clientId)
        {
            if (RunManager.Instance?.NetService is not NetHostGameService hostService)
            {
                return;
            }

            EnsureHostSessionInitialized(hostService, new[] { hostService.NetId, clientId });
            M0SeatTicketPayload? initialTicket = null;
            lock (Sync)
            {
                if (InitialTicketDelivered.Add(clientId))
                {
                    initialTicket = BuildTicketLocked(clientId);
                }
            }

            if (initialTicket != null)
            {
                M0SidebandChannel.SendToClient(hostService, clientId, M0SidebandKind.SeatTicket, initialTicket);
            }
            else
            {
                M0LiveDiagnostics.WriteLine($"Host.AwaitingSeatClaim playerId={clientId}");
            }
        }

        public static void SendClientSeatClaim(NetClientGameService clientService)
        {
            if (!CanUseClientConnection(clientService) || IsFirstLanJoin(clientService)) return;
            M0LiveDiagnostics.UpdateRole("client");
            ulong netId = clientService.NetId;
            var staged = GetStagedJoin(clientService);
            if (_clientTicket == null || _clientTicket.NetId != netId)
            {
                _clientTicket = TryLoadClientTicket(netId);
            }

            if ((_clientTicket == null || string.IsNullOrEmpty(_clientTicket.ReconnectToken)) &&
                TryLoadClientBookmark(netId, out var bookmark) &&
                bookmark?.NetId == netId && !string.IsNullOrEmpty(bookmark.ReconnectToken))
            {
                _clientTicket = new M0SeatTicketPayload
                {
                    NetId = bookmark.NetId,
                    SeatId = bookmark.SeatId,
                    ReconnectToken = bookmark.ReconnectToken,
                    ConnectionGeneration = 1
                };
            }

            string token = !string.IsNullOrEmpty(M0LiveDiagnostics.ExplicitSeatToken)
                ? M0LiveDiagnostics.ExplicitSeatToken!
                : staged?.ReconnectToken ?? _clientTicket?.ReconnectToken ?? string.Empty;

            if (M0LiveDiagnostics.ArmBadSeatClaimOnce || M0LiveDiagnostics.ForceBadSeatClaim)
            {
                M0LiveDiagnostics.ArmBadSeatClaimOnce = false;
                token = $"forged-bad-token-{Guid.NewGuid():N}";
                M0LiveDiagnostics.WriteLine(
                    $"FaultInjection.ClientBadSeatClaimArmed netId={netId} persistent={M0LiveDiagnostics.ForceBadSeatClaim}");
            }

            var claim = new M0SeatClaimPayload
            {
                ClientNetId = netId,
                SeatId = staged?.SeatId ?? _clientTicket?.SeatId ?? 1,
                ReconnectToken = token
            };
            M0SidebandChannel.SendToHost(clientService, M0SidebandKind.SeatClaim, claim);
            M0LiveDiagnostics.WriteLine(
                $"Client.SentSeatClaim netId={netId} seat={claim.SeatId} tokenPresent={!string.IsNullOrEmpty(token)}");
        }

        public static void TrackClientJoin(NetClientGameService client, bool isFirstLanJoin, IClientConnectionInitializer? initializer = null)
        {
            PersistedClientSessionBookmark? staged = null;
            if (initializer != null) StagedLanJoins.TryGetValue(initializer, out staged);
            ClientJoinSessions.AddOrUpdate(client, new ClientJoinSession(_clientSessionEpoch, isFirstLanJoin, staged));
        }

        public static bool IsStagedLanJoin(IClientConnectionInitializer initializer) => StagedLanJoins.TryGetValue(initializer, out _);

        private static PersistedClientSessionBookmark? GetStagedJoin(NetClientGameService client) =>
            ClientJoinSessions.TryGetValue(client, out var session) ? session.StagedSeat : null;

        public static bool CanUseClientConnection(NetClientGameService client) =>
            !ClientJoinSessions.TryGetValue(client, out var session) || session.Epoch == _clientSessionEpoch;

        public static bool IsFirstLanJoin(NetClientGameService client) =>
            ClientJoinSessions.TryGetValue(client, out var session) && session.IsFirstLanJoin;

        public static void AcceptNewLanLobby(NetClientGameService client, ENetClientConnectionInitializer endpoint)
        {
            BeginNewLanSession();
            TrackClientJoin(client, isFirstLanJoin: true);
            _pendingLanLobby = new PendingLanLobby(client, endpoint);
            client.Disconnected += _ =>
            {
                if (ReferenceEquals(_pendingLanLobby?.Service, client)) _pendingLanLobby = null;
            };
        }

        public static void BeginNewLanSession()
        {
            _clientSessionEpoch++;
            _pendingLanLobby = null;
            _clientTicket = null;
            ResetClientBackoff();
            RecoveryBanner.Show(RecoveryBanner.Phase.Idle);
        }

        private static PersistedClientSessionBookmark NewLanBookmark(ENetClientConnectionInitializer endpoint, ulong netId) => new()
        {
            Transport = TransportKind.ENet,
            NetId = netId,
            HostIp = AccessTools.Field(typeof(ENetClientConnectionInitializer), "_ip")?.GetValue(endpoint) as string ?? "127.0.0.1",
            HostPort = (ushort)(AccessTools.Field(typeof(ENetClientConnectionInitializer), "_port")?.GetValue(endpoint) ?? LanEndpoint.LegacyPort),
            UpdatedUtc = DateTimeOffset.UtcNow
        };

        public static void RecordClientInitializer(IClientConnectionInitializer? initializer)
        {
            if (initializer == null || IsStagedLanJoin(initializer)) return;

            var bookmark = _clientBookmark ?? new PersistedClientSessionBookmark();
            bookmark.UpdatedUtc = DateTimeOffset.UtcNow;

            if (initializer is ENetClientConnectionInitializer enet)
            {
                ulong netId = (ulong)(AccessTools.Field(typeof(ENetClientConnectionInitializer), "_netId")?.GetValue(initializer) ?? 0UL);
                var route = NewLanBookmark(enet, netId);
                if (bookmark.Transport != TransportKind.ENet || (bookmark.NetId != 0 && bookmark.NetId != netId))
                    bookmark = route;
                bookmark.Transport = TransportKind.ENet;
                bookmark.NetId = netId;
                bookmark.HostIp = route.HostIp;
                bookmark.HostPort = route.HostPort;
                bookmark.HostSteamId = 0;
                bookmark.HostSteamLobbyId = 0;
            }
            else if (initializer is SteamClientConnectionInitializer)
            {
                ulong hostId = (ulong)(AccessTools.Field(typeof(SteamClientConnectionInitializer), "_playerSteamId")?.GetValue(initializer) ?? 0UL);
                ulong lobbyId = (ulong)(AccessTools.Field(typeof(SteamClientConnectionInitializer), "_lobbySteamId")?.GetValue(initializer) ?? 0UL);
                bool knownEndpoint = bookmark.Transport == TransportKind.Steam &&
                    (hostId != 0 && hostId == bookmark.HostSteamId || lobbyId != 0 && lobbyId == bookmark.HostSteamLobbyId);
                if (!knownEndpoint)
                {
                    bookmark.HostSteamId = 0;
                    bookmark.HostSteamLobbyId = 0;
                }

                bookmark.Transport = TransportKind.Steam;
                if (hostId != 0) bookmark.HostSteamId = hostId;
                if (lobbyId != 0) bookmark.HostSteamLobbyId = lobbyId;
                bookmark.HostIp = string.Empty;
                bookmark.HostPort = 0;
            }
            else
            {
                return;
            }

            if (_clientTicket != null && (bookmark.NetId == 0 || _clientTicket.NetId == bookmark.NetId))
            {
                bookmark.SeatId = _clientTicket.SeatId;
                bookmark.ReconnectToken = _clientTicket.ReconnectToken;
            }

            _clientBookmark = bookmark;
            SaveClientBookmarkFiles(bookmark);
            M0LiveDiagnostics.WriteLine(
                $"Client.BookmarkUpdated transport={bookmark.Transport} netId={bookmark.NetId} seat={bookmark.SeatId} endpoint={DualTransportSeatVerifier.RedactEndpoint(bookmark.HostIp)} port={bookmark.HostPort}");
        }

        public static void RecordConnectedSteamHost(NetClientGameService client)
        {
            if (client.NetClient is not SteamClient steam || client.HostNetId == 0 || _clientBookmark is not { Transport: TransportKind.Steam } bookmark)
            {
                return;
            }

            bookmark.NetId = client.NetId;
            bookmark.HostSteamId = client.HostNetId;
            if (steam.LobbyId is { } lobby) bookmark.HostSteamLobbyId = lobby.m_SteamID;
            bookmark.UpdatedUtc = DateTimeOffset.UtcNow;
            SaveClientBookmarkFiles(bookmark);
            M0LiveDiagnostics.WriteLine($"Client.SteamBookmarkResolved hasHost={bookmark.HostSteamId != 0} hasLobby={bookmark.HostSteamLobbyId != 0}");
        }

        public static bool TryLoadClientBookmark(ulong preferredNetId, out PersistedClientSessionBookmark? bookmark)
        {
            bookmark = null;
            string[] candidates = preferredNetId != 0
                ? new[] { GetRuntimePath($"bookmark_{preferredNetId}.json"), GetRuntimePath("bookmark_last.json") }
                : new[] { GetRuntimePath("bookmark_last.json") };

            foreach (string path in candidates)
            {
                var res = SessionCheckpointStore.LoadClientBookmark(path);
                if (res.Success && res.Value != null && (preferredNetId == 0 || res.Value.NetId == preferredNetId))
                {
                    bookmark = res.Value;
                    _clientBookmark = bookmark;
                    if (res.UsedBackup)
                    {
                        M0LiveDiagnostics.WriteLine($"Client.BookmarkUsedBackup path={Path.GetFileName(path)}");
                    }
                    return true;
                }
            }
            return false;
        }

        public static IClientConnectionInitializer? BuildInitializerFromBookmark(PersistedClientSessionBookmark bookmark)
        {
            if (bookmark.Transport == TransportKind.ENet && bookmark.NetId != 0 && !string.IsNullOrWhiteSpace(bookmark.HostIp))
            {
                return new ENetClientConnectionInitializer(bookmark.NetId, bookmark.HostIp,
                    bookmark.HostPort == 0 ? LanEndpoint.LegacyPort : bookmark.HostPort);
            }
            if (bookmark.Transport == TransportKind.Steam && bookmark.HostSteamId != 0)
            {
                return SteamClientConnectionInitializer.FromPlayer(bookmark.HostSteamId);
            }
            if (bookmark.Transport == TransportKind.Steam && bookmark.HostSteamLobbyId != 0)
            {
                return SteamClientConnectionInitializer.FromLobby(bookmark.HostSteamLobbyId);
            }
            return null;
        }

        public static bool IsClientJoinInProgress =>
            Volatile.Read(ref _clientJoinInFlight) != 0 || Volatile.Read(ref _nativeJoinFlows) != 0 || IsHydratingClientCombat;

#if BC_M5
        internal static ulong? LastRelayCandidate() =>
            SessionCheckpointStore.LoadClientBookmark(GetRuntimePath("bookmark_last.json")).Value is
                { Transport: TransportKind.ENet, SeatId: > 0, ReconnectToken.Length: > 0 } saved ? saved.NetId : null;
#endif

        public static bool TryRejoinLast(string source)
        {
            if (!TryLoadClientBookmark(0, out var bookmark) || bookmark == null ||
                BuildInitializerFromBookmark(bookmark) is not { } initializer)
            {
                M0LiveDiagnostics.WriteLine($"Client.RejoinLastUnavailable source={source}");
                return false;
            }

            return TryTriggerSingleFlightJoin(initializer, source);
        }

        private static string StagedLanBookmarkPath(ulong netId) =>
            Path.Combine(GetRuntimePath(StagedLanDirectory), $"{netId}.json");

        private static PersistedClientSessionBookmark? LoadStagedLanBookmark(ulong netId) =>
            SessionCheckpointStore.LoadClientBookmark(StagedLanBookmarkPath(netId)).Value is
                { Transport: TransportKind.ENet, SeatId: > 0, ReconnectToken.Length: > 0 } bookmark && bookmark.NetId == netId
                ? bookmark : null;

        internal static PersistedClientSessionBookmark[] LoadStagedLanBookmarks()
        {
            string directory = GetRuntimePath(StagedLanDirectory);
            if (!Directory.Exists(directory)) return [];
            return Directory.EnumerateFiles(directory, "*.json*")
                .Select(path => Path.GetFileName(path).Split('.')[0])
                .Distinct()
                .Select(name => ulong.TryParse(name, out var netId) ? LoadStagedLanBookmark(netId) : null)
                .OfType<PersistedClientSessionBookmark>()
                .OrderByDescending(bookmark => bookmark.UpdatedUtc)
                .ToArray();
        }

        private static IClientConnectionInitializer? BuildStagedLanInitializer(PersistedClientSessionBookmark bookmark)
        {
            if (BuildInitializerFromBookmark(bookmark) is not { } initializer) return null;
            StagedLanJoins.Add(initializer, bookmark);
            return initializer;
        }

        internal static bool TryRejoinStagedLanSeat(ulong netId) =>
            LoadStagedLanBookmark(netId) is { } bookmark && BuildStagedLanInitializer(bookmark) is { } initializer &&
            TryTriggerSingleFlightJoin(initializer, "MainMenuRejoinStartingLanRun");

        private static void StageLanSeat(NetClientGameService receiver, M0SeatTicketPayload ticket)
        {
            if (!IsFirstLanJoin(receiver) || _pendingLanLobby is not { } pending ||
                !ReferenceEquals(pending.Service, receiver)) return;
            if (M0LiveDiagnostics.TestControlsEnabled && M0LiveDiagnostics.ArmOmitFirstSeatTicketOnce)
            {
                M0LiveDiagnostics.ArmOmitFirstSeatTicketOnce = false;
                M0LiveDiagnostics.WriteLine("FaultInjection.FirstSeatTicketOmitted");
                return;
            }

            try
            {
                if (!MatchesStagedSeat(LoadStagedLanBookmark(ticket.NetId), ticket))
                {
                    var bookmark = NewLanBookmark(pending.Endpoint, ticket.NetId);
                    bookmark.SeatId = ticket.SeatId;
                    bookmark.ReconnectToken = ticket.ReconnectToken;
                    SessionCheckpointStore.SaveClientBookmark(StagedLanBookmarkPath(ticket.NetId), bookmark);
                    RefreshLanReconnectMenu();
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                M0LiveDiagnostics.WriteLine($"Client.LanSeatStageFailed error={ex.GetType().Name}");
                return;
            }

            M0LiveDiagnostics.WriteLine($"Client.LanSeatStaged netId={ticket.NetId} seat={ticket.SeatId}");
            if (M0LiveDiagnostics.TestControlsEnabled && M0LiveDiagnostics.SkipLanSeatConfirmation) return;
            M0SidebandChannel.SendToHost(receiver, M0SidebandKind.ConfirmStagedSeat, new M0SeatClaimPayload
            {
                ClientNetId = ticket.NetId,
                SeatId = ticket.SeatId,
                ReconnectToken = ticket.ReconnectToken,
            });
        }

        internal static void CommitStagedLanSeat(NetClientGameService receiver)
        {
            if (!CanUseClientConnection(receiver) || !IsFirstLanJoin(receiver) ||
                _pendingLanLobby?.Service != receiver || OmitLanSeatCommitForTest() ||
                LoadStagedLanBookmark(receiver.NetId) is not { } staged) return;

            CommitStagedLanSeat(receiver, staged, new M0SeatTicketPayload
            {
                NetId = staged.NetId,
                SeatId = staged.SeatId,
                ReconnectToken = staged.ReconnectToken,
                ConnectionGeneration = 1,
            });
        }

        private static bool OmitLanSeatCommitForTest() =>
            M0LiveDiagnostics.TestControlsEnabled && M0LiveDiagnostics.SkipLanSeatCommit;

        private static bool MatchesStagedSeat(PersistedClientSessionBookmark? staged, M0SeatTicketPayload ticket) =>
            staged != null && staged.NetId == ticket.NetId && staged.SeatId == ticket.SeatId &&
            staged.ReconnectToken == ticket.ReconnectToken;

        private static void CommitStagedLanSeat(NetClientGameService receiver, PersistedClientSessionBookmark staged,
            M0SeatTicketPayload ticket)
        {
            staged.UpdatedUtc = DateTimeOffset.UtcNow;
            _clientTicket = ticket;
            _clientBookmark = staged;
            if (_pendingLanLobby?.Service == receiver) _pendingLanLobby = null;
            ClientJoinSessions.AddOrUpdate(receiver, new ClientJoinSession(_clientSessionEpoch, false, staged));
            try
            {
                SaveClientTicket(ticket);
                SaveClientBookmarkFiles(staged);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                M0LiveDiagnostics.WriteLine($"Client.LanSeatCommitFailed error={ex.GetType().Name}");
                return;
            }

            TrackClientJoin(receiver, isFirstLanJoin: false);
            M0LiveDiagnostics.WriteLine($"Client.LanSeatCommitted netId={ticket.NetId} seat={ticket.SeatId}");
            if (DeleteStagedLanFiles(ticket.NetId)) RefreshLanReconnectMenu();
        }

        internal static bool ForgetStagedLanSeat(ulong netId)
        {
            if (IsClientJoinInProgress || LoadStagedLanBookmark(netId) == null || !DeleteStagedLanFiles(netId))
                return false;
            M0LiveDiagnostics.WriteLine($"Client.StagedLanSeatForgotten netId={netId}");
            RefreshLanReconnectMenu();
            return true;
        }

        private static bool DeleteStagedLanFiles(ulong netId)
        {
            try
            {
                string path = StagedLanBookmarkPath(netId);
                File.Delete(path + ".bak");
                File.Delete(path);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                M0LiveDiagnostics.WriteLine($"Client.LanSeatStageCleanupFailed error={ex.GetType().Name}");
                return false;
            }
        }

        private static void RefreshLanReconnectMenu() => Godot.Callable.From(() =>
        {
            if (NGame.Instance?.RootSceneContainer.CurrentScene is NMainMenu menu)
                RejoinMenuButton.RefreshReconnectEntries(menu);
        }).CallDeferred();

        public static bool TryTriggerSingleFlightJoin(IClientConnectionInitializer initializer, string source, int? autoEpoch = null)
        {
            if (autoEpoch is { } epoch && !CanAutoReconnect(epoch)) return false;
            if (IsClientJoinInProgress || Interlocked.CompareExchange(ref _clientJoinInFlight, 1, 0) != 0)
            {
                M0LiveDiagnostics.WriteLine($"Client.JoinSkippedInFlight source={source}");
                return false;
            }

            try
            {
                if (!autoEpoch.HasValue)
                {
                    Interlocked.Increment(ref _autoReconnectEpoch);
                }
                RecordClientInitializer(initializer);
                if (initializer is ENetClientConnectionInitializer) RecoveryBanner.Show(RecoveryBanner.Phase.Claiming);
                NModalContainer.Instance?.Clear();
                NMainMenu? menu = NGame.Instance?.RootSceneContainer?.CurrentScene as NMainMenu;
                ushort joinPort = initializer is ENetClientConnectionInitializer
                    ? (ushort)(AccessTools.Field(typeof(ENetClientConnectionInitializer), "_port")?.GetValue(initializer) ?? LanEndpoint.LegacyPort)
                    : (ushort)0;
                M0LiveDiagnostics.WriteLine($"Client.JoinStart source={source} onMenu={menu != null} port={joinPort}");

                var flow = new JoinFlow(new NetClientGameService(PeerVersionInfo.LocalDefault()), initializer);
                _ = ObserveSingleFlightJoinAsync(flow, NGame.Instance?.GetTree(), initializer, source, autoEpoch);
                return true;
            }
            catch (Exception ex)
            {
                Interlocked.Exchange(ref _clientJoinInFlight, 0);
                M0LiveDiagnostics.WriteLine($"Client.JoinStartError source={source} {ex.GetType().Name}: {ex.Message}");
                return false;
            }
        }

        private static async Task ObserveSingleFlightJoinAsync(JoinFlow flow, Godot.SceneTree? tree,
            IClientConnectionInitializer initializer, string source, int? autoEpoch)
        {
            bool retry = false;
            try
            {
#if BC_M5
                if (M5.M5LobbyRuntime.Enabled && initializer is ENetClientConnectionInitializer enet)
                {
                    int sessionEpoch = _clientSessionEpoch;
                    bool IsCurrent() => sessionEpoch == _clientSessionEpoch &&
                        (!autoEpoch.HasValue || CanAutoReconnect(autoEpoch.Value));
                    try
                    {
                        var refreshed = await M5.M5LobbyRuntime.RefreshGuestAsync(enet, IsCurrent);
                        if (!IsCurrent()) return;
                        if (!ReferenceEquals(refreshed, enet))
                        {
                            if (StagedLanJoins.TryGetValue(enet, out var staged)) StagedLanJoins.Add(refreshed, staged);
                            flow = new JoinFlow(new NetClientGameService(PeerVersionInfo.LocalDefault()), refreshed);
                            if (flow.NetService is NetClientGameService relayedClient)
                                M5.M5LobbyRuntime.TrackRefreshedGuest(relayedClient);
                        }
                    }
                    catch (System.Net.Http.HttpRequestException ex) when (IsCurrent() &&
                        ex.StatusCode is System.Net.HttpStatusCode.Locked or System.Net.HttpStatusCode.Gone)
                    {
                        bool waiting = ex.StatusCode == System.Net.HttpStatusCode.Locked;
                        M0LiveDiagnostics.WriteLine(waiting ? "M5.GuestWaitingForCheckpointHost" : "M5.GuestCheckpointRelayExpired");
                        if (waiting) RecoveryBanner.ShowRelayWaiting();
                        else RecoveryBanner.ShowRelayExpired(host: false);
                        retry = waiting;
                        return;
                    }
                    catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or IOException or InvalidDataException or UnauthorizedAccessException or
                                               TimeoutException or OperationCanceledException or System.Net.Sockets.SocketException)
                    {
                        M0LiveDiagnostics.WriteLine($"M5.GuestRouteUnavailable error={ex.GetType().Name}");
                        retry = IsCurrent();
                        RecoveryBanner.Show(autoEpoch.HasValue ? RecoveryBanner.Phase.Interrupted : RecoveryBanner.Phase.Failed);
                        return;
                    }
                }
#endif
                var result = await flow.Begin(tree);
                if (flow.NetService is NetClientGameService connected && !CanUseClientConnection(connected)) return;
                if (result.loadJoinResponse is { } response &&
                    NGame.Instance?.RootSceneContainer?.CurrentScene is NMainMenu menu)
                {
                    await menu.ToSignal(menu.GetTree(), Godot.SceneTree.SignalName.ProcessFrame);
                    if (flow.NetService is NetClientGameService loading && !CanUseClientConnection(loading))
                    {
                        loading.Disconnect(NetError.Quit, false);
                        return;
                    }
                    if (result.gameMode == GameMode.Daily)
                    {
                        var screen = menu.SubmenuStack.GetSubmenuType<NDailyRunLoadScreen>();
                        screen.InitializeAsClient(flow.NetService, response);
                        menu.SubmenuStack.Push(screen);
                    }
                    else if (result.isCustom)
                    {
                        var screen = menu.SubmenuStack.GetSubmenuType<NCustomRunLoadScreen>();
                        screen.InitializeAsClient(flow.NetService, response);
                        menu.SubmenuStack.Push(screen);
                    }
                    else if (result.gameMode == GameMode.Standard)
                    {
                        var screen = menu.SubmenuStack.GetSubmenuType<NMultiplayerLoadGameScreen>();
                        screen.InitializeAsClient(flow.NetService, response);
                        menu.SubmenuStack.Push(screen);
                    }
                    else
                    {
                        flow.NetService.Disconnect(NetError.RunInProgress, false);
                        return;
                    }
                    ResetClientBackoff();
                    RecoveryBanner.Show(RecoveryBanner.Phase.Idle);
                    M0LiveDiagnostics.WriteLine("Client.CheckpointLoadLobbyOpened");
                }
                else if (!result.rejoinResponse.HasValue)
                {
                    flow.NetService.Disconnect(NetError.RunInProgress, false);
                    retry = true;
                    if (initializer is ENetClientConnectionInitializer)
                        RecoveryBanner.Show(autoEpoch.HasValue ? RecoveryBanner.Phase.Interrupted : RecoveryBanner.Phase.Failed);
                }
            }
            catch (ClientConnectionFailedException ex)
            {
                if (flow.NetService is NetClientGameService client && !CanUseClientConnection(client)) return;
                var reason = ex.info.GetReason();
                M0LiveDiagnostics.WriteLine($"Client.JoinFlowEnded source={source} reason={reason}");
                retry = IsRetryableDisconnect(reason);
                if (initializer is ENetClientConnectionInitializer)
                {
                    if (retry && autoEpoch.HasValue) RecoveryBanner.Show(RecoveryBanner.Phase.Interrupted);
                    else RecoveryBanner.ShowFailure(reason);
                }
            }
            catch (Exception ex)
            {
                if (flow.NetService is NetClientGameService client && !CanUseClientConnection(client)) return;
                M0LiveDiagnostics.WriteLine($"Client.JoinFlowEnded source={source} {ex.GetType().Name}: {ex.Message}");
                if (initializer is ENetClientConnectionInitializer) RecoveryBanner.Show(RecoveryBanner.Phase.Failed);
            }
            finally
            {
                Interlocked.Exchange(ref _clientJoinInFlight, 0);
                if (retry && autoEpoch.HasValue)
                {
                    ScheduleAutoReconnect(initializer, autoEpoch.Value);
                }
            }
        }

        public static void NotifyJoinFlowStarted() => Interlocked.Increment(ref _nativeJoinFlows);

        public static void NotifyJoinFlowCompleted() => Interlocked.Decrement(ref _nativeJoinFlows);

        public static void SuppressNextAutoReconnect()
        {
            Interlocked.Exchange(ref _suppressNextAutoReconnect, 1);
        }

        public static void ResetClientBackoff()
        {
            ClientBackoff.Reset();
            Interlocked.Exchange(ref _clientRejectedByHost, 0);
            Interlocked.Increment(ref _autoReconnectEpoch);
        }

        public static void OnClientLocalDisconnected(NetError reason, NetClientGameService? client = null)
        {
            if ((client != null && (!CanUseClientConnection(client) || IsFirstLanJoin(client))) || _pendingLanLobby != null) return;
            M0LiveDiagnostics.WriteLine($"Client.TransportDisconnected reason={reason}");
            int epoch = Interlocked.Increment(ref _autoReconnectEpoch);
            if (Interlocked.Exchange(ref _suppressNextAutoReconnect, 0) != 0)
            {
                M0LiveDiagnostics.WriteLine($"Client.AutoReconnectSuppressed reason={reason}");
                return;
            }

            if (Volatile.Read(ref _clientRejectedByHost) != 0)
            {
                M0LiveDiagnostics.WriteLine("Client.AutoReconnectBlockedBySeatRejection");
                return;
            }

            var staged = client == null ? null : GetStagedJoin(client);
            if (!M0LiveDiagnostics.AutoReconnectEnabled || !IsRetryableDisconnect(reason))
            {
                if (staged != null) RecoveryBanner.ShowFailure(reason);
                return;
            }

            IClientConnectionInitializer? init;
            if (staged != null)
            {
                init = BuildStagedLanInitializer(staged);
            }
            else if (TryLoadClientBookmark(_clientTicket?.NetId ?? 0, out var bookmark) && bookmark != null)
            {
                init = BuildInitializerFromBookmark(bookmark);
            }
            else
            {
                M0LiveDiagnostics.WriteLine("Client.AutoReconnectSkipped noBookmark");
                return;
            }

            if (init == null)
            {
                M0LiveDiagnostics.WriteLine("Client.AutoReconnectSkipped invalidInitializer");
                return;
            }

            if (init is ENetClientConnectionInitializer) RecoveryBanner.Show(RecoveryBanner.Phase.Interrupted);
            ClientBackoff.Reset();
            ScheduleAutoReconnect(init, epoch);
        }

        private static void ScheduleAutoReconnect(IClientConnectionInitializer initializer, int epoch)
        {
            if (!CanAutoReconnect(epoch) || NGame.Instance?.GetTree() is not { } tree)
            {
                return;
            }

            if (Volatile.Read(ref _autoReconnectScheduledEpoch) != epoch)
            {
                Interlocked.Exchange(ref _autoReconnectScheduledEpoch, epoch);
            }

            int attempt = ClientBackoff.AttemptCount + 1;
            TimeSpan delay = ClientBackoff.NextDelay();
            M0LiveDiagnostics.WriteLine($"Client.AutoReconnectScheduled attempt={attempt} delaySec={delay.TotalSeconds:F0}");
            _ = MegaCrit.Sts2.Core.Helpers.TaskHelper.RunSafely(RetryAfterDelayAsync(tree, initializer, epoch, attempt, delay));
        }

        public static void OnObservedNativeJoinFailure(IClientConnectionInitializer? initializer, ClientConnectionFailedException ex)
        {
            if (Volatile.Read(ref _clientJoinInFlight) != 0 ||
                Volatile.Read(ref _clientRejectedByHost) != 0 ||
                !M0LiveDiagnostics.AutoReconnectEnabled ||
                !IsRetryableDisconnect(ex.info.GetReason()))
            {
                return;
            }

            int epoch = Volatile.Read(ref _autoReconnectEpoch);
            if (Volatile.Read(ref _autoReconnectScheduledEpoch) == epoch)
            {
                return;
            }

            IClientConnectionInitializer? resolved = initializer;
            if (resolved == null && TryLoadClientBookmark(_clientTicket?.NetId ?? 0, out var bookmark) && bookmark != null)
            {
                resolved = BuildInitializerFromBookmark(bookmark);
            }
            if (resolved == null)
            {
                return;
            }

            ClientBackoff.Reset();
            ScheduleAutoReconnect(resolved, epoch);
        }

        private static async Task RetryAfterDelayAsync(Godot.SceneTree tree, IClientConnectionInitializer initializer,
            int epoch, int attempt, TimeSpan delay)
        {
            await tree.ToSignal(tree.CreateTimer(delay.TotalSeconds), Godot.SceneTreeTimer.SignalName.Timeout);
            if (M0LiveDiagnostics.TestControlsEnabled && CanAutoReconnect(epoch) && IsClientJoinInProgress)
                M0LiveDiagnostics.WriteLine("Client.AutoReconnectWaitingForJoin");
            while (CanAutoReconnect(epoch) && IsClientJoinInProgress)
            {
                await tree.ToSignal(tree.CreateTimer(0.25), Godot.SceneTreeTimer.SignalName.Timeout);
            }

            if (CanAutoReconnect(epoch) && !TryTriggerSingleFlightJoin(initializer, $"AutoBackoff#{attempt}", epoch))
            {
                ScheduleAutoReconnect(initializer, epoch);
            }
        }

        private static bool CanAutoReconnect(int epoch) =>
            M0LiveDiagnostics.AutoReconnectEnabled && Volatile.Read(ref _clientRejectedByHost) == 0 &&
            _pendingLanLobby == null &&
            Volatile.Read(ref _autoReconnectEpoch) == epoch &&
            RunManager.Instance?.NetService is not NetClientGameService { IsConnected: true };

        private static bool IsRetryableDisconnect(NetError reason) =>
            reason is not (NetError.InvalidJoin or NetError.NotInSaveGame or NetError.Kicked or NetError.VersionMismatch or
                NetError.ModMismatch or NetError.CancelledJoin or NetError.Quit or NetError.QuitGameOver);

        public static void SaveHostRoomCheckpoint(RunManager? runManager, string stage, SerializableRun? roomEntrySave = null)
        {
            try
            {
                if (runManager?.NetService is not NetHostGameService hostService)
                {
                    return;
                }

                var runState = runManager.DebugOnlyGetState();
                if (runState == null || runState.Players.Count == 0)
                {
                    return;
                }

                EnsureHostSessionInitialized(hostService, runState.Players.Select(p => p.NetId));
                if (_hostSession == null)
                {
                    return;
                }

                var nativeSave = roomEntrySave ?? runManager.ToSave(null);
                string runJson = SaveManager.ToJson(nativeSave);
                var coord = runState.CurrentMapCoord;
                long seq = Interlocked.Increment(ref _hostCheckpointSeq);
                var endpoint = hostService.NetHost is ENetHost ? LanLobbyConnection.GetHostEndpoint(hostService) : null;
                var checkpoint = _hostSession.CreateCheckpoint(
                    runState.Rng?.StringSeed ?? string.Empty,
                    runState.CurrentActIndex,
                    coord?.col ?? -1,
                    coord?.row ?? -1,
                    stage,
                    seq,
                    runJson,
                    endpoint?.Port ?? (ushort)0,
                    endpoint?.BindAddress);

                SessionCheckpointStore.SaveHostCheckpoint(GetRuntimePath("host_checkpoint.json"), checkpoint);
#if BC_M5
                M5.M5LobbyRuntime.SaveHostRouteForCheckpoint(hostService, nativeSave);
#endif
                M0LiveDiagnostics.WriteLine(
                    $"Host.CheckpointSaved seq={seq} stage={stage} act={checkpoint.ActIndex} coord=({checkpoint.MapCol},{checkpoint.MapRow}) seats={checkpoint.Seats.Count} ledger={checkpoint.ActionLedger.Count}");
            }
            catch (Exception ex)
            {
                M0LiveDiagnostics.WriteLine($"Host.CheckpointSaveError stage={stage} {ex.GetType().Name}: {ex.Message}");
            }
        }

        public static HostSessionCheckpoint? LoadHostRoomCheckpoint(bool backup) =>
            SessionCheckpointStore.LoadHostCheckpoint(GetRuntimePath(backup ? "host_checkpoint.json.bak" : "host_checkpoint.json"),
                allowBackup: false).Value;

        public static bool TryAdmitCheckpointLobbyPeer(LoadRunLobby lobby, HostSessionCheckpoint checkpoint, ulong senderId)
        {
            var hostService = (NetHostGameService)lobby.NetService;
            var savedSeat = checkpoint.Seats.FirstOrDefault(seat => seat.SeatId != 0 && seat.PlatformUserId == senderId);
            if (savedSeat == null)
            {
                hostService.DisconnectClient(senderId, NetError.NotInSaveGame, false);
                return false;
            }

            if (!ReferenceEquals(_checkpointLoadLobby, lobby))
            {
                RestoreHostCheckpoint(hostService, checkpoint);
                _checkpointLoadLobby = lobby;
            }

            if (!TryAuthenticateRejoinRequest(senderId, hostService) ||
                !VerifiedRejoinCache.TryRemove(senderId, out var claim))
            {
                return false;
            }

            RawTokensByNetId[senderId] = claim.Token;
            M0SidebandChannel.SendToClient(hostService, senderId, M0SidebandKind.SeatTicket, new M0SeatTicketPayload
            {
                NetId = senderId,
                SeatId = claim.SeatId,
                ConnectionGeneration = claim.Generation,
                ReconnectToken = claim.Token,
                CheckpointActionSequenceFloor = savedSeat.LastActionSeq
            });
            M0LiveDiagnostics.WriteLine($"Host.CheckpointLobbyPeerAdmitted sender={senderId} gen={claim.Generation}");
            return true;
        }

        public static void OnHostSavedRunLoaded(NetHostGameService hostService, LoadRunLobby lobby)
        {
            if (ReferenceEquals(_checkpointLoadLobby, lobby) && _hostSession != null)
            {
                foreach (ulong playerId in lobby.PlayerIds.Where(id => id != hostService.NetId && lobby.IsPlayerReady(id)))
                {
                    if (SeatsByNetId.TryGetValue(playerId, out var identity))
                    {
                        var seat = _hostSession.GetSeat(identity.SeatId);
                        _hostSession.VerifyCheckpointSeat(identity.SeatId, seat.ConnectionGeneration);
                    }
                }
                bool ready = _hostSession.TryReleasePause(out string status);
                M0LiveDiagnostics.WriteLine($"Host.CheckpointRunLoaded ready={ready} status={status}");
                if (!ready)
                {
                    RunManager.Instance.ActionExecutor.Pause();
                    CombatManager.Instance.Pause();
                    CancelActiveHostCardPlayIfValid();
                }
                _checkpointLoadLobby = null;
                return;
            }

        }

        private static void RestoreHostCheckpoint(NetHostGameService hostService, HostSessionCheckpoint checkpoint)
        {
            lock (Sync)
            {
                _verifier ??= new DualTransportSeatVerifier();
                ResetHostRuntimeState();
                _sessionHostService = hostService;
                _hostSession = new ReconnectSessionCoordinator(_verifier);
                _hostSession.RestoreFromCheckpoint(checkpoint, hostSeatId: 0);
                _hostCheckpointSeq = Math.Max(_hostCheckpointSeq, checkpoint.CheckpointSeq);

                foreach (var seatSnap in checkpoint.Seats)
                {
                    ulong netId = seatSnap.SeatId == 0 ? hostService.NetId : seatSnap.PlatformUserId;
                    if (netId == 0) continue;
                    SeatsByNetId[netId] = new SeatIdentity(seatSnap.SeatId, seatSnap.Transport, seatSnap.PlatformUserId, seatSnap.LanTokenHash);
                    InitialTicketDelivered.Add(netId);
                    foreach (var action in checkpoint.ActionLedger.Where(action => action.OwnerSeatId == seatSnap.SeatId).OrderBy(action => action.ClientActionSeq))
                    {
                        RecordLedgerHistory(netId, action.ClientActionSeq, action.HostActionId, action.Status, action.EnergyAfter);
                    }
                }
            }
        }

        private static void ResetHostRuntimeState()
        {
            SeatsByNetId.Clear();
            RawTokensByNetId.Clear();
            HostLedgerHistoryByNetId.Clear();
            InitialTicketDelivered.Clear();
            RejectedRecoveryByPeer.Clear();
            ActiveChoiceByNetId.Clear();
            LatestPendingClientEnvelope.Clear();
            VerifiedRejoinCache.Clear();
            _checkpointLoadLobby = null;
            _suppressNextVanillaActionEnqueuedToPeer = false;
            _suppressTargetPeerId = 0;
            _suppressSidebandAckPeerId = 0;
            _disconnectAfterSpendPeerId = 0;
            _pendingDisconnectPeerId = 0;
            _lastActionSeqOnHostExecution = 0;
            _lastActionOwnerOnHostExecution = 0;
        }

        public static bool TryAuthenticateRejoinRequest(ulong senderId, NetHostGameService hostService)
        {
            ProcessInboundSidebandMessages();

            var runState = RunManager.Instance?.DebugOnlyGetState();
            EnsureHostSessionInitialized(
                hostService,
                runState?.Players.Select(p => p.NetId) ?? new[] { hostService.NetId, senderId });

            string presentedToken = PresentedClaimTokensByNetId.TryRemove(senderId, out string? claimed)
                ? claimed
                : string.Empty;

            int seatId = 1;
            long generation = 1;
            bool verified = false;
            string rejectReason = "NoSessionOrSeat";

            lock (Sync)
            {
                if (_hostSession != null && SeatsByNetId.TryGetValue(senderId, out var identity))
                {
                    seatId = identity.SeatId;
                    verified = _hostSession.AuthenticateAndClaimSeat(
                        seatId,
                        GetHostTransport(hostService),
                        senderId,
                        presentedToken,
                        out generation,
                        out rejectReason);
                }
            }

            if (verified)
            {
                VerifiedRejoinCache[senderId] = (seatId, generation, presentedToken);
                M0LiveDiagnostics.WriteLine($"Host.SeatClaimVerified sender={senderId} seat={seatId} gen={generation}");
                return true;
            }

            VerifiedRejoinCache.TryRemove(senderId, out _);
            PresentedClaimTokensByNetId.TryRemove(senderId, out _);
            M0LiveDiagnostics.WriteLine(
                $"Host.SeatAuthFailed sender={senderId} seat={seatId} reason={rejectReason} presented={!string.IsNullOrEmpty(presentedToken)}");

            var rejectedPayload = new M0RejoinSyncPayload
            {
                TargetNetId = senderId,
                SeatId = seatId,
                ReconnectToken = string.Empty,
                ConnectionGeneration = generation,
                IdentityVerified = false,
                IsCombatInProgress = CombatManager.Instance?.IsInProgress ?? false,
                CanResumePlayerTurn = false
            };
            M0SidebandChannel.SendToClient(hostService, senderId, M0SidebandKind.RejoinSync, rejectedPayload);
            hostService.DisconnectClient(senderId, NetError.Quit, false, "BetterConnection.SeatAuthFailed");
            return false;
        }

        public static bool CanAcceptReturningENetPeer(ulong netId)
        {
            if (SeatsByNetId.ContainsKey(netId)) return true;
            var runState = RunManager.Instance?.DebugOnlyGetState();
            return runState?.GetPlayer(netId) != null;
        }

        public static void OnHostClientDisconnected(ulong playerId, NetErrorInfo info)
        {
            if (RunManager.Instance?.NetService is not NetHostGameService hostService)
            {
                return;
            }

            EnsureHostSessionInitialized(hostService, new[] { hostService.NetId, playerId });
            PresentedClaimTokensByNetId.TryRemove(playerId, out _);
            VerifiedRejoinCache.TryRemove(playerId, out _);
            M0LiveDiagnostics.LogCombatSnapshot("Host.BeforeDisconnectPause", playerId);

            lock (Sync)
            {
                if (_hostSession != null && SeatsByNetId.TryGetValue(playerId, out var identity))
                {
                    var state = _hostSession.GetSeat(identity.SeatId);
                    _hostSession.MarkSeatDisconnected(identity.SeatId, state.ConnectionGeneration, $"{identity.Transport}:{info.GetReason()}");
                }
            }

            CombatManager.Instance?.Pause();
            RunManager.Instance?.ActionExecutor?.Pause();
            CancelActiveHostCardPlayIfValid();
            if (RunManager.Instance?.DebugOnlyGetState() is { } currentRun && GetRoomRecoveryLabel(RunManager.Instance, currentRun) is { } label)
            {
                SendRoomInput(hostService, currentRun, label, true);
            }
            PublishLanRecovery(hostService);

            M0LiveDiagnostics.WriteLine(
                $"HostPauseBarrier.Engaged playerId={playerId} reason={info.GetReason()} " +
                $"combatPaused={CombatManager.Instance?.IsPaused} execPaused={RunManager.Instance?.ActionExecutor?.IsPaused}");
            M0LiveDiagnostics.LogCombatSnapshot("Host.AfterDisconnectPause", playerId);
        }

        public static void SendHostRejoinSync(ulong senderId, NetHostGameService hostService)
        {
            var runManager = RunManager.Instance;
            var runState = runManager?.DebugOnlyGetState();
            var combatManager = CombatManager.Instance;
            var combatState = combatManager.DebugOnlyGetState();
            if (runManager == null || runState == null)
            {
                return;
            }

            EnsureHostSessionInitialized(hostService, runState.Players.Select(p => p.NetId));

            int seatId = 1;
            string rawToken = RawTokensByNetId.TryGetValue(senderId, out var tok) ? tok : string.Empty;
            long generation = 1;
            bool verified = false;

            if (VerifiedRejoinCache.TryRemove(senderId, out var cachedAuth))
            {
                seatId = cachedAuth.SeatId;
                generation = cachedAuth.Generation;
                verified = true;
            }
            else
            {
                string presentedToken = PresentedClaimTokensByNetId.TryGetValue(senderId, out string? claimed)
                    ? claimed
                    : string.Empty;
                lock (Sync)
                {
                    if (_hostSession != null && SeatsByNetId.TryGetValue(senderId, out var identity))
                    {
                        seatId = identity.SeatId;
                        verified = _hostSession.AuthenticateAndClaimSeat(
                            seatId,
                            GetHostTransport(hostService),
                            senderId,
                            presentedToken,
                            out generation,
                            out string rejectReason);
                        if (!verified)
                        {
                            M0LiveDiagnostics.WriteLine($"Host.SeatAuthFailed sender={senderId} reason={rejectReason}");
                        }
                    }
                }
            }

            if (verified && M0LiveDiagnostics.TestControlsEnabled && M0LiveDiagnostics.ArmOmitRejoinSyncOnce)
            {
                M0LiveDiagnostics.ArmOmitRejoinSyncOnce = false;
                M0LiveDiagnostics.WriteLine("FaultInjection.RejoinSyncOmitted");
                return;
            }

            Player? targetPlayer = runState.GetPlayer(senderId);
            bool endingOrEnemyTurn = combatManager.EndingPlayerTurnPhaseOne ||
                                     combatManager.EndingPlayerTurnPhaseTwo ||
                                     combatManager.IsEnemyTurnStarted;
            bool allPlayersEndedTurn = combatManager.AllPlayersReadyToEndTurn();
            bool targetAlreadyEndedTurn = targetPlayer != null && combatManager.IsPlayerReadyToEndTurn(targetPlayer);
            var actionState = runManager.ActionQueueSynchronizer.CombatState;

            var payload = new M0RejoinSyncPayload
            {
                TargetNetId = senderId,
                SeatId = seatId,
                ReconnectToken = verified ? rawToken : string.Empty,
                ConnectionGeneration = generation,
                IdentityVerified = verified,
                IsCombatInProgress = combatManager.IsInProgress,
                IsMerchantRoom = runState.CurrentRoom is MerchantRoom,
                IsRewardRoom = !combatManager.IsInProgress && RewardRoomRecovery.IsRewardBoundary(runManager, runState),
                IsRestSite = runState.CurrentRoom is RestSiteRoom,
                IsMapRoom = runState.CurrentRoom is MapRoom,
                IsEventRoom = runState.CurrentRoom is EventRoom,
                HostMapGeneration = verified ? runManager.MapSelectionSynchronizer.MapGenerationCount : null,
                ActTransition = verified ? ActTransitionRecovery.Capture(runManager, runState) : null,
                RoomTransitionInProgress = runManager.IsChangingRooms,
                CanResumePlayerTurn = combatState?.CurrentSide == CombatSide.Player &&
                    actionState == ActionSynchronizerCombatState.PlayPhase &&
                    !endingOrEnemyTurn &&
                    !allPlayersEndedTurn,
                NextChecksumId = RunManager.Instance?.ChecksumTracker?.NextId ?? 0,
                HostNextActionId = RunManager.Instance?.ActionQueueSet?.NextActionId ?? 0,
                HostSpendResourcesCount = M0LiveDiagnostics.SpendResourcesCallCount
            };

            payload.HostEnergyForTarget = targetPlayer?.PlayerCombatState?.Energy ?? -1;
            foreach (Player p in runState.Players)
            {
                if (p.PlayerCombatState is { } pcs)
                {
                    payload.PlayerCombatWatermarks[p.NetId] = new M0PlayerCombatWatermarkDto
                    {
                        TurnNumber = pcs.TurnNumber,
                        Energy = pcs.Energy,
                        Stars = pcs.Stars
                    };
                }
            }

            if (verified && payload.IsMerchantRoom)
            {
                try
                {
                    payload.MerchantRoom = MerchantRoomRecovery.Capture(runManager, runState);
                    if (payload.MerchantRoom is { } shop)
                    {
                        M0LiveDiagnostics.WriteLine($"Shop.HostSnapshot sender={senderId} location={runState.RunLocation} digest={MerchantRoomRecovery.Digest(shop)}");
                    }
                }
                catch (Exception ex)
                {
                    M0LiveDiagnostics.WriteLine($"Shop.HostSnapshotError {ex}");
                }
            }

            if (verified && payload.IsRewardRoom)
            {
                try
                {
                    payload.RewardRoom = RewardRoomRecovery.Capture(runManager, runState);
                    if (payload.RewardRoom is { } rewards)
                    {
                        M0LiveDiagnostics.WriteLine($"Rewards.HostSnapshot sender={senderId} location={runState.RunLocation} digest={RewardRoomRecovery.Digest(rewards)}");
                    }
                }
                catch (Exception ex)
                {
                    M0LiveDiagnostics.WriteLine($"Rewards.HostSnapshotError {ex}");
                }
            }

            if (verified && payload.IsRestSite)
            {
                try
                {
                    payload.RestSite = RestSiteRecovery.Capture(runManager, runState);
                    if (payload.RestSite is { } rest)
                    {
                        M0LiveDiagnostics.WriteLine($"RestSite.HostSnapshot sender={senderId} location={runState.RunLocation} digest={RestSiteRecovery.Digest(rest)}");
                    }
                }
                catch (Exception ex)
                {
                    M0LiveDiagnostics.WriteLine($"RestSite.HostSnapshotError {ex}");
                }
            }

            if (verified && payload.IsMapRoom)
            {
                try
                {
                    payload.MapRoom = MapRoomRecovery.Capture(runManager, runState);
                    if (payload.MapRoom is { } map)
                    {
                        M0LiveDiagnostics.WriteLine($"Map.HostSnapshot sender={senderId} location={runState.RunLocation} digest={MapRoomRecovery.Digest(map)}");
                    }
                }
                catch (Exception ex)
                {
                    M0LiveDiagnostics.WriteLine($"Map.HostSnapshotError {ex}");
                }
            }

            if (verified && payload.IsEventRoom)
            {
                try
                {
                    payload.EventRoom = EventRoomRecovery.Capture(runManager, runState);
                    if (payload.EventRoom is { } currentEvent)
                    {
                        M0LiveDiagnostics.WriteLine($"Event.HostSnapshot sender={senderId} event={currentEvent.EventId} digest={EventRoomRecovery.Digest(currentEvent)}");
                    }
                }
                catch (Exception ex)
                {
                    M0LiveDiagnostics.WriteLine($"Event.HostSnapshotError {ex}");
                }
            }

            if (combatState != null)
            {
                payload.EncounterModelId = combatState.Encounter?.Id.ToString() ?? string.Empty;
                if (combatState.Encounter?.SpawnedEnemies is { } spawnedEnemies)
                {
                    foreach (MonsterModel spawned in spawnedEnemies)
                    {
                        payload.SpawnedEnemyIds.Add(spawned.Id.ToString());
                    }
                }
                payload.RoundNumber = combatState.RoundNumber;
                payload.CurrentSide = (int)combatState.CurrentSide;
                payload.ActiveCombatRoomId = runState.RunLocation.roomId;
                payload.ActiveCombatNextRoomId = runState.NextRoomId;
                if (AccessTools.Field(typeof(CombatState), "_nextCreatureId")?.GetValue(combatState) is uint nextCid)
                {
                    payload.NextCreatureId = nextCid;
                }
                var db = NetCombatCardDb.Instance;

                foreach (var creature in combatState.Creatures)
                {
                    if (creature.CombatId is uint id) payload.CreaturePowers[id] = CombatStateSnapshotMapper.CaptureCombatPowers(creature);
                }

                foreach (Player p in combatState.Players)
                {
                    if (p.Creature.CombatId is uint creatureId) payload.PlayerCreatureIds[p.NetId] = creatureId;
                    if (combatManager.IsPlayerReadyToEndTurn(p))
                    {
                        payload.ReadyToEndTurnNetIds.Add(p.NetId);
                        if (!combatManager.CanUnEndTurn(p))
                        {
                            payload.CannotUndoEndTurnNetIds.Add(p.NetId);
                        }
                    }
                    var pcs = p.PlayerCombatState;
                    if (pcs == null) continue;
                    payload.PlayerOrbQueues[p.NetId] = CombatStateSnapshotMapper.CaptureOrbQueueDto(p);

                    CollectPileMappings(p.NetId, PileType.Hand, pcs.Hand, db, payload.CardMappings);
                    CollectPileMappings(p.NetId, PileType.Draw, pcs.DrawPile, db, payload.CardMappings);
                    CollectPileMappings(p.NetId, PileType.Discard, pcs.DiscardPile, db, payload.CardMappings);
                    CollectPileMappings(p.NetId, PileType.Exhaust, pcs.ExhaustPile, db, payload.CardMappings);
                    CollectPileMappings(p.NetId, PileType.Play, pcs.PlayPile, db, payload.CardMappings);
                }

                foreach (var npc in combatState.Enemies.Concat(combatState.Allies.Where(c => !c.IsPlayer)))
                {
                    var monster = npc.Monster;
                    var moveMachine = monster?.MoveStateMachine;
                    var dto = new M0EnemySnapshotDto
                    {
                        CombatId = npc.CombatId ?? 0,
                        MonsterModelId = npc.Monster?.Id.ToString() ?? npc.ModelId.ToString(),
                        SlotName = npc.SlotName ?? string.Empty,
                        CurrentHp = npc.CurrentHp,
                        MaxHp = npc.MaxHp,
                        Block = npc.Block,
                        NextMoveStateId = monster?.NextMove?.StateId ?? string.Empty,
                        SpawnedThisTurn = monster?.SpawnedThisTurn ?? false,
                        LastFabricatedMonsterId = CombatStateSnapshotMapper.CaptureLastFabricatedMonster(monster),
                        IsAllySide = npc.Side == MegaCrit.Sts2.Core.Combat.CombatSide.Player,
                        PetOwnerNetId = npc.PetOwner?.NetId
                    };
                    if (monster?.Rng is { } monsterRng)
                    {
                        var rng = monsterRng.ToSerializable();
                        dto.MonsterRng = new RngCounterSnapshot("Monster", rng.counter, rng.state0, rng.state1, rng.state2, rng.state3);
                    }
                    if (moveMachine != null)
                    {
                        dto.MoveHistory.AddRange(moveMachine.StateLog.Select(state => state.Id));
                        dto.PerformedFirstMove = AccessTools.Field(typeof(MonsterMoveStateMachine), "_performedFirstMove")
                            .GetValue(moveMachine) is true;
                    }
                    payload.EnemySnapshots.Add(dto);
                }
            }

            if (ActiveChoiceByNetId.TryGetValue(senderId, out var pendingChoice))
            {
                payload.PendingChoice = pendingChoice;
            }

            if (HostLedgerHistoryByNetId.TryGetValue(senderId, out var history))
            {
                lock (history)
                {
                    payload.AcceptedLedgers.AddRange(history);
                    payload.PendingChoiceHostActionId =
                        history.LastOrDefault(x => x.Status == ActionExecutionStatus.AwaitingPlayerChoice)?.HostActionId
                        ?? history.LastOrDefault(x => x.HostActionId != 0)?.HostActionId
                        ?? 0;
                }
            }

            if (verified && M0LiveDiagnostics.TestControlsEnabled && M0LiveDiagnostics.ArmMissingEventRecoveryOnce)
            {
                M0LiveDiagnostics.ArmMissingEventRecoveryOnce = false;
                payload.IsCombatInProgress = false;
                payload.IsEventRoom = true;
                payload.EventRoom = null;
                M0LiveDiagnostics.WriteLine("FaultInjection.EventRecoverySnapshotOmitted");
            }
            M0SidebandChannel.SendToClient(hostService, senderId, M0SidebandKind.RejoinSync, payload);
            M0LiveDiagnostics.WriteLine(
                $"Host.SentRejoinSync target={senderId} seat={seatId} gen={generation} verified={verified} " +
                $"combat={payload.IsCombatInProgress} pendingChoice={payload.PendingChoice?.ChoiceId.ToString() ?? "none"} " +
                $"cardMappings={payload.CardMappings.Count} ledgers={payload.AcceptedLedgers.Count} " +
                $"actionState={actionState} canResumeTurn={payload.CanResumePlayerTurn} targetEnded={targetAlreadyEndedTurn} " +
                $"allEnded={allPlayersEndedTurn} endingOrEnemyTurn={endingOrEnemyTurn}");
        }

        public static bool TryRegisterClientActionEnvelope(ActionQueueSynchronizer synchronizer, GameAction action)
        {
            if (RunManager.Instance?.NetService is not NetClientGameService clientService)
            {
                return true;
            }

            M0LiveDiagnostics.UpdateRole("client");

            uint combatCardId = 0;
            string modelId = action.GetType().Name;
            uint? targetId = null;
            int energyBefore = -1;
            string kind = action.GetType().Name;

            if (action is PlayCardAction play)
            {
                kind = "PlayCard";
                combatCardId = play.NetCombatCard.CombatCardIndex;
                modelId = play.CardModelId.ToString();
                targetId = play.TargetId;
                energyBefore = play.Player.PlayerCombatState?.Energy ?? -1;
            }

            long seq = NextClientActionSequence(clientService.NetId);

            int seatId = _clientTicket?.SeatId ?? 1;
            long gen = _clientTicket?.ConnectionGeneration ?? 1;
            string token = _clientTicket?.ReconnectToken ?? string.Empty;

            var envelope = new M0ActionEnvelopePayload
            {
                ClientNetId = clientService.NetId,
                SeatId = seatId,
                ConnectionGeneration = gen,
                ClientActionSeq = seq,
                ActionKind = kind,
                CardCombatId = combatCardId,
                CardModelId = modelId,
                TargetCombatId = targetId,
                ClientEnergyBefore = energyBefore,
                SeatToken = token
            };

            SaveClientOutbox(clientService.NetId, envelope, confirmed: false);
            M0LiveDiagnostics.WriteLine(
                $"Client.ActionEnqueued seq={seq} kind={kind} card={modelId}#{combatCardId} energyBefore={energyBefore}");
            M0LiveDiagnostics.LogCombatSnapshot($"Client.BeforeSendSeq{seq}", clientService.NetId);

            if (M0LiveDiagnostics.ArmDropBeforeAcceptOnce)
            {
                M0LiveDiagnostics.ArmDropBeforeAcceptOnce = false;
                M0LiveDiagnostics.WriteLine($"FaultInjection.ClientDropBeforeAcceptTriggered seq={seq}");
                clientService.NetClient?.DisconnectFromHost(NetError.Timeout, false);
                return false;
            }

            if (M0LiveDiagnostics.M3TestEnabled)
                M3ActionEvidence.Capture(clientService.NetId, "Combat", seq.ToString(), host: false)?.Write(host: false);
            M0SidebandChannel.SendToHost(clientService, M0SidebandKind.ActionEnvelope, envelope);
            return true;
        }

        public static void SendStaleActionEnvelopeProbe(NetClientGameService clientService)
        {
            if (_clientTicket is not { } ticket || ticket.NetId != clientService.NetId || string.IsNullOrEmpty(ticket.ReconnectToken))
            {
                M0LiveDiagnostics.WriteLine("FaultInjection.StaleEnvelopeSkipped noTicket");
                return;
            }

            long staleGen = Math.Max(0, ticket.ConnectionGeneration - 1);
            var stale = new BetterConnection.GameAdapter.Wire.M0ActionEnvelopePayload
            {
                ClientNetId = clientService.NetId,
                SeatId = ticket.SeatId,
                ConnectionGeneration = staleGen,
                ClientActionSeq = 999999,
                ActionKind = "PlayCard",
                CardModelId = "CARD.STRIKE_SILENT",
                SeatToken = ticket.ReconnectToken
            };
            M0LiveDiagnostics.WriteLine($"FaultInjection.ClientSentStaleEnvelope netId={clientService.NetId} staleGen={staleGen} currentGen={ticket.ConnectionGeneration}");
            M0SidebandChannel.SendToHost(clientService, M0SidebandKind.ActionEnvelope, stale);
        }

        private static long NextClientActionSequence(ulong netId)
        {
            long seq = ClientExpectedSeqByNetId.AddOrUpdate(netId,
                _ => Math.Max(1, _clientSeqCounter + 1), (_, prev) => Math.Max(prev + 1, _clientSeqCounter + 1));
            _clientSeqCounter = seq;
            return seq;
        }

        public static M0ActionEnvelopePayload? PrepareMerchantPurchase(NetClientGameService client, uint offerId, string location, string offerKey)
        {
            if (_clientTicket is not { } ticket || ticket.NetId != client.NetId || string.IsNullOrEmpty(ticket.ReconnectToken)) return null;

            var request = new M0ActionEnvelopePayload
            {
                ClientNetId = client.NetId,
                SeatId = ticket.SeatId,
                ConnectionGeneration = ticket.ConnectionGeneration,
                ClientActionSeq = NextClientActionSequence(client.NetId),
                ActionKind = MerchantPurchases.ActionKind,
                SeatToken = ticket.ReconnectToken,
                MerchantOfferId = offerId,
                MerchantLocation = location,
                MerchantOfferKey = offerKey
            };
            SaveClientOutbox(client.NetId, request, confirmed: false);
            return request;
        }

        public static SubmissionResult? ReserveMerchantPurchase(ulong senderId, M0ActionEnvelopePayload request, bool canStart)
        {
            lock (Sync)
            {
                if (_hostSession == null || request.ClientNetId != senderId || request.ClientActionSeq <= 0 ||
                    !SeatsByNetId.TryGetValue(senderId, out var identity) || request.SeatId != identity.SeatId ||
                    !RawTokensByNetId.TryGetValue(senderId, out string? token) || request.SeatToken != token)
                {
                    return null;
                }

                string source = $"{MerchantPurchases.ActionKind}/{request.MerchantLocation}/{request.MerchantOfferKey}";
                var submission = _hostSession.SubmitNonCombatAction(identity.SeatId, request.ConnectionGeneration, request.ClientActionSeq,
                    () => new ActionSettlementRecord(identity.SeatId, request.ClientActionSeq, 0, request.MerchantOfferId!.Value,
                        source, -1, 0, -1, 0, ActionExecutionStatus.AcceptedPendingExecution, null, Array.Empty<RngCounterSnapshot>()),
                    replayOnly: request.ForceResubmitProbe || !canStart);
                if (!submission.Accepted || submission.Record?.ModelId != source || submission.Record.CardCombatId != request.MerchantOfferId)
                {
                    M0LiveDiagnostics.WriteLine($"Shop.HostRequestRejected sender={senderId} gen={request.ConnectionGeneration} seq={request.ClientActionSeq} reason={submission.Reason}");
                    return null;
                }

                return submission;
            }
        }

        public static void CompleteMerchantPurchase(ulong senderId, ActionSettlementRecord record, bool purchased)
        {
            lock (Sync)
            {
                if (_hostSession?.CompleteNonCombatAction(record, purchased) == true)
                {
                    RecordLedgerHistory(senderId, record.ClientActionSeq, 0,
                        purchased ? ActionExecutionStatus.Completed : ActionExecutionStatus.Cancelled, -1);
                }
            }
        }

        public static void ConfirmMerchantPurchase(ulong netId, long sequence) => MarkClientOutboxConfirmed(netId, sequence);

        private static string? GetActionEnvelopeRejection(ulong senderId, M0ActionEnvelopePayload envelope)
        {
            lock (Sync)
            {
                if (!ReferenceEquals(RunManager.Instance?.NetService, _sessionHostService) || _hostSession == null ||
                    !SeatsByNetId.TryGetValue(senderId, out var identity) || envelope.SeatId != identity.SeatId ||
                    envelope.ClientNetId != senderId)
                {
                    return "seat";
                }

                var seat = _hostSession.GetSeat(identity.SeatId);
                if (envelope.ConnectionGeneration != seat.ConnectionGeneration || !seat.IsConnected)
                {
                    return "StaleOrDisconnected";
                }

                bool recognizedKind = envelope.ActionKind switch
                {
                    MerchantPurchases.ActionKind => true,
                    "PlayCard" => !string.IsNullOrWhiteSpace(envelope.CardModelId),
                    string action => action.EndsWith("Action", StringComparison.Ordinal) && action == envelope.CardModelId,
                    _ => false
                };
                if (envelope.ClientActionSeq <= 0 || !recognizedKind)
                {
                    return "envelope";
                }

                return null;
            }
        }

        public static bool ShouldAcceptHostRemoteAction(
            ulong senderId,
            INetAction? netAction,
            NetHostGameService hostService)
        {
            var runState = RunManager.Instance?.DebugOnlyGetState();
            Player? player = runState?.GetPlayer(senderId);
            int energyNow = player?.PlayerCombatState?.Energy ?? -1;

            EnsureHostSessionInitialized(
                hostService,
                runState?.Players.Select(p => p.NetId) ?? new[] { hostService.NetId, senderId });

            if (!LatestPendingClientEnvelope.TryRemove(senderId, out var envelope) || envelope.ClientNetId != senderId ||
                envelope.ClientActionSeq <= 0 || player == null ||
                netAction is NetPlayCardAction play &&
                    (envelope.CardCombatId != play.card.CombatCardIndex || envelope.CardModelId != play.modelId.ToString()))
            {
                M0LiveDiagnostics.WriteLine($"Host.ActionRejected sender={senderId} reason=envelope");
                return false;
            }

            long seq = envelope.ClientActionSeq;
            string kind = envelope.ActionKind;
            string cardKey = envelope.CardModelId;
            uint cardCombatId = envelope.CardCombatId;

            M0LiveDiagnostics.WriteLine(
                $"Host.HandleRemoteAction sender={senderId} seq={seq} kind={kind} card={cardKey} energyNow={energyNow} " +
                $"spendCount={M0LiveDiagnostics.SpendResourcesCallCount}");

            lock (Sync)
            {
                if (_hostSession == null || !SeatsByNetId.TryGetValue(senderId, out var identity) || envelope.SeatId != identity.SeatId)
                {
                    M0LiveDiagnostics.WriteLine($"Host.ActionRejected sender={senderId} reason=seat");
                    return false;
                }

                M0LedgerEntryDto? cached = HostLedgerHistoryByNetId.TryGetValue(senderId, out var history)
                    ? history.FirstOrDefault(record => record.ClientActionSeq == seq)
                    : null;
                if (netAction == null && cached == null)
                {
                    return false;
                }

                var sub = _hostSession.SubmitPlayCard(
                    identity.SeatId,
                    envelope.ConnectionGeneration,
                    seq,
                    () => new ActionSettlementRecord(
                        identity.SeatId,
                        seq,
                        0,
                        cardCombatId,
                        cardKey,
                        energyNow,
                        0,
                        energyNow,
                        player.Creature.Block,
                        ActionExecutionStatus.AcceptedPendingExecution,
                        null,
                        CombatStateSnapshotMapper.CaptureCombatRngStreams(runState!)));

                if (!sub.Accepted)
                {
                    M0LiveDiagnostics.WriteLine($"Host.ActionRejected sender={senderId} gen={envelope.ConnectionGeneration} seq={seq} reason={sub.Reason}");
                    return false;
                }

                if (sub.WasDuplicate && sub.Record != null)
                {
                    int cachedEnergy = cached?.EnergyAfter ?? sub.Record.EnergyAfter;

                    M0LiveDiagnostics.WriteLine(
                        $"Host.IdempotentDuplicateBlocked sender={senderId} seq={seq} status={sub.Record.Status} " +
                        $"energyCached={cachedEnergy} spendCount={M0LiveDiagnostics.SpendResourcesCallCount}");

                    var dupAck = new M0ActionAckPayload
                    {
                        ClientNetId = senderId,
                        ClientActionSeq = seq,
                        HostActionId = cached?.HostActionId ?? sub.Record.HostActionId,
                        Status = cached?.Status ?? sub.Record.Status,
                        WasDuplicate = true,
                        EnergyAfter = cachedEnergy,
                        SpendResourcesCount = M0LiveDiagnostics.SpendResourcesCallCount,
                        PendingChoice = ActiveChoiceByNetId.TryGetValue(senderId, out var pc) ? pc : null
                    };
                    M0SidebandChannel.SendToClient(hostService, senderId, M0SidebandKind.ActionAck, dupAck);
                    return false;
                }
            }

            _lastActionSeqOnHostExecution = seq;
            _lastActionOwnerOnHostExecution = senderId;
            if (netAction != null && M0LiveDiagnostics.M3TestEnabled)
                _m3CombatRequest = M3ActionEvidence.Capture(senderId, "Combat", seq.ToString(), host: true);

            if (M0LiveDiagnostics.ArmDropAfterAcceptOnce)
            {
                M0LiveDiagnostics.ArmDropAfterAcceptOnce = false;
                lock (Sync)
                {
                    _suppressNextVanillaActionEnqueuedToPeer = true;
                    _suppressTargetPeerId = senderId;
                    _suppressSidebandAckPeerId = senderId;
                    _disconnectAfterSpendPeerId = senderId;
                }
                M0LiveDiagnostics.WriteLine(
                    $"FaultInjection.HostDropAfterAcceptArmed sender={senderId} seq={seq} (will drop ActionEnqueued/Ack & disconnect after SpendResources/Choice)");
            }

            return true;
        }

        public static void ClearM3CombatRequest() => _m3CombatRequest = null;

        public static void OnHostRemoteActionEnqueued(ulong senderId, GameAction action)
        {
            if (RunManager.Instance?.NetService is not NetHostGameService hostService)
            {
                return;
            }

            long seq = _lastActionOwnerOnHostExecution == senderId ? _lastActionSeqOnHostExecution : 0;
            uint hostActionId = action.Id ?? 0;
            int energy = (action as PlayCardAction)?.Player?.PlayerCombatState?.Energy ?? -1;

            if (_m3CombatRequest is { } request && request.PlayerId == senderId && action.Id is uint nativeId)
            {
                ClearM3CombatRequest();
                request.Write(host: true, hostActionId: nativeId);
            }

            RecordLedgerHistory(senderId, seq, hostActionId, ActionExecutionStatus.AcceptedPendingExecution, energy);

            bool suppressAck;
            lock (Sync)
            {
                suppressAck = _suppressSidebandAckPeerId == senderId;
                if (suppressAck)
                {
                    _suppressSidebandAckPeerId = 0;
                }
            }

            if (!suppressAck)
            {
                var ack = new M0ActionAckPayload
                {
                    ClientNetId = senderId,
                    ClientActionSeq = seq,
                    HostActionId = hostActionId,
                    Status = ActionExecutionStatus.AcceptedPendingExecution,
                    WasDuplicate = false,
                    EnergyAfter = energy,
                    SpendResourcesCount = M0LiveDiagnostics.SpendResourcesCallCount
                };
                M0SidebandChannel.SendToClient(hostService, senderId, M0SidebandKind.ActionAck, ack);
            }
            else
            {
                M0LiveDiagnostics.WriteLine(
                    $"FaultInjection.SuppressedSidebandActionAck sender={senderId} seq={seq} hostActionId={hostActionId}");
            }
        }

        public static void OnHostSpendResourcesCompleted(CardModel card, int energySpent, int remainingEnergy)
        {
            int count = M0LiveDiagnostics.IncrementSpendResourcesCallCount();
            ulong ownerId = card.Owner?.NetId ?? 0;

            M0LiveDiagnostics.WriteLine(
                $"CardModel.SpendResources count={count} netId={ownerId} card={card.Id.Entry} " +
                $"spent={energySpent} energyAfter={remainingEnergy}");

            if (RunManager.Instance?.NetService is not NetHostGameService hostService || ownerId == hostService.NetId)
            {
                return;
            }

            lock (Sync)
            {
                if (_lastActionOwnerOnHostExecution == ownerId && _lastActionSeqOnHostExecution > 0)
                {
                    RecordLedgerHistory(ownerId, _lastActionSeqOnHostExecution, 0, ActionExecutionStatus.AcceptedPendingExecution, remainingEnergy);
                }

                if (_disconnectAfterSpendPeerId == ownerId && ownerId != 0)
                {
                    M0LiveDiagnostics.WriteLine(
                        $"FaultInjection.SchedulingDisconnectAfterAcceptAndSpend ownerId={ownerId} energyAfter={remainingEnergy} count={count}");
                    _disconnectAfterSpendPeerId = 0;
                    _pendingDisconnectPeerId = ownerId;
                    _pendingDisconnectReadyAtUtc = DateTimeOffset.UtcNow.AddMilliseconds(60);
                }
            }
        }

        public static void OnCardChoiceObserved(Player player, uint choiceId, PendingChoiceSnapshot snapshot)
        {
            ActiveChoiceByNetId[player.NetId] = snapshot;
            M0LiveDiagnostics.WriteLine(
                $"PendingChoice.Captured netId={player.NetId} choiceId={choiceId} card={snapshot.SourceModelId}#{snapshot.SourceCardCombatId} " +
                $"min={snapshot.MinSelect} max={snapshot.MaxSelect} candidates=[{string.Join(",", snapshot.Candidates.Select(c => $"{c.ModelId}#{c.CombatCardId}"))}]");

            if (RunManager.Instance?.NetService is NetHostGameService hostService && player.NetId != hostService.NetId &&
                _lastActionOwnerOnHostExecution == player.NetId && _lastActionSeqOnHostExecution > 0)
            {
                RecordLedgerHistory(
                    player.NetId,
                    _lastActionSeqOnHostExecution,
                    0,
                    ActionExecutionStatus.AwaitingPlayerChoice,
                    player.PlayerCombatState?.Energy ?? -1);

                lock (Sync)
                {
                    if (_pendingDisconnectPeerId == player.NetId)
                    {
                        _pendingDisconnectReadyAtUtc = DateTimeOffset.UtcNow;
                    }
                }
            }
        }

        public static void OnCardChoiceResolved(Player player)
        {
            if (ActiveChoiceByNetId.TryRemove(player.NetId, out var prev))
            {
                RecordLedgerHistory(
                    player.NetId,
                    _lastActionSeqOnHostExecution,
                    0,
                    ActionExecutionStatus.Completed,
                    player.PlayerCombatState?.Energy ?? -1);
                M0LiveDiagnostics.WriteLine(
                    $"PendingChoice.Cleared netId={player.NetId} choiceId={prev.ChoiceId}");
            }
        }

        public static void ProcessInboundSidebandMessages()
        {
            ulong disconnectPeerId = 0;
            lock (Sync)
            {
                if (_pendingDisconnectPeerId != 0 && DateTimeOffset.UtcNow >= _pendingDisconnectReadyAtUtc)
                {
                    disconnectPeerId = _pendingDisconnectPeerId;
                    _pendingDisconnectPeerId = 0;
                }
            }

            if (disconnectPeerId != 0 && RunManager.Instance?.NetService is NetHostGameService hostSvc)
            {
                M0LiveDiagnostics.WriteLine($"FaultInjection.DisconnectingPeerAfterAcceptAndSpend ownerId={disconnectPeerId}");
                hostSvc.DisconnectClient(disconnectPeerId, NetError.Timeout, false);
            }

            while (M0SidebandChannel.TryDequeueInbound(out ulong senderId, out var kind, out string json, out var receiver))
            {
                if (receiver != null && !CanUseClientConnection(receiver)) continue;
                switch (kind)
                {
                    case M0SidebandKind.SeatClaim:
                    {
                        var claim = M0SidebandChannel.DeserializePayload<M0SeatClaimPayload>(json);
                        if (claim != null)
                        {
                            PresentedClaimTokensByNetId[senderId] = claim.ReconnectToken ?? string.Empty;
                            M0LiveDiagnostics.WriteLine(
                                $"Host.ReceivedSeatClaim sender={senderId} claimedNetId={claim.ClientNetId} seat={claim.SeatId} tokenLen={claim.ReconnectToken?.Length ?? 0}");
                        }
                        break;
                    }
                    case M0SidebandKind.StageSeatTicket:
                    case M0SidebandKind.SeatTicket:
                    {
                        var ticket = M0SidebandChannel.DeserializePayload<M0SeatTicketPayload>(json);
                        if (ticket != null && receiver?.NetClient != null && ticket.NetId == receiver.NetId &&
                            ticket.SeatId > 0 && ticket.ConnectionGeneration > 0 && !string.IsNullOrEmpty(ticket.ReconnectToken))
                        {
                            if (kind == M0SidebandKind.StageSeatTicket)
                            {
                                StageLanSeat(receiver, ticket);
                                break;
                            }

                            bool promote = IsFirstLanJoin(receiver);
                            var staged = GetStagedJoin(receiver);
                            if (promote)
                            {
                                if (OmitLanSeatCommitForTest()) break;
                                if (_pendingLanLobby is not { } pending || !ReferenceEquals(pending.Service, receiver)) break;
                                staged = LoadStagedLanBookmark(receiver.NetId);
                                if (staged == null)
                                {
                                    // Hosts predating staged LAN tickets still send one initial ticket.
                                    _clientBookmark = NewLanBookmark(pending.Endpoint, ticket.NetId);
                                }
                            }
                            if (staged != null)
                            {
                                if (!MatchesStagedSeat(staged, ticket)) break;
                                CommitStagedLanSeat(receiver, staged, ticket);
                            }
                            else if (promote || _clientTicket is not { } current || current.NetId != ticket.NetId ||
                                current.SeatId != ticket.SeatId || current.ConnectionGeneration != ticket.ConnectionGeneration ||
                                current.ReconnectToken != ticket.ReconnectToken)
                            {
                                _clientTicket = ticket;
                                SaveClientTicket(ticket);
                                UpdateBookmarkFromTicket(ticket);
                                if (promote)
                                {
                                    _pendingLanLobby = null;
                                    TrackClientJoin(receiver, isFirstLanJoin: false);
                                }
                            }
                            if (ticket.CheckpointActionSequenceFloor is long checkpointFloor)
                            {
                                // Saved-run admission does not go through combat hydration.
                                var outbox = LoadClientOutbox(ticket.NetId);
                                long outboxFloor = outbox.Count > 0 ? outbox.Max(item => item.Envelope.ClientActionSeq) : 0;
                                AdvanceClientSequenceFloor(ticket.NetId,
                                    Math.Max(checkpointFloor, Math.Max(outboxFloor, _clientBookmark?.LastActionSeq ?? 0)));
                            }
                            M0LiveDiagnostics.WriteLine(
                                $"Client.ReceivedSeatTicket netId={ticket.NetId} seat={ticket.SeatId} gen={ticket.ConnectionGeneration}");
                        }
                        break;
                    }
                    case M0SidebandKind.ActionEnvelope:
                    {
                        var env = M0SidebandChannel.DeserializePayload<M0ActionEnvelopePayload>(json);
                        if (env != null)
                        {
                            if (GetActionEnvelopeRejection(senderId, env) is { } reason)
                            {
                                M0LiveDiagnostics.WriteLine(
                                    $"Host.ActionRejected sender={senderId} gen={env.ConnectionGeneration} seq={env.ClientActionSeq} reason={reason}");
                                break;
                            }

                            if (env.ActionKind == MerchantPurchases.ActionKind)
                            {
                                if (RunManager.Instance?.NetService is NetHostGameService shopHost)
                                    _ = TaskHelper.RunSafely(MerchantPurchases.HandleRequestAsync(shopHost, senderId, env));
                                break;
                            }

                            LatestPendingClientEnvelope[senderId] = env;
                            if (env.ForceResubmitProbe && RunManager.Instance?.NetService is NetHostGameService hostService)
                            {
                                ShouldAcceptHostRemoteAction(senderId, null, hostService);
                            }
                        }
                        break;
                    }
                    case M0SidebandKind.MerchantPurchaseResult:
                    {
                        if (RunManager.Instance?.NetService is NetClientGameService shopClient && shopClient.HostNetId == senderId &&
                            M0SidebandChannel.DeserializePayload<MerchantPurchaseResult>(json) is { } result)
                        {
                            _ = TaskHelper.RunSafely(MerchantPurchases.HandleResultAsync(shopClient, result));
                        }
                        break;
                    }
                    case M0SidebandKind.RoomInput:
                    {
                        if (RunManager.Instance?.NetService is NetClientGameService roomClient && roomClient.HostNetId == senderId &&
                            M0SidebandChannel.DeserializePayload<RoomInput>(json) is { } gate &&
                            IsCurrentClientGeneration(roomClient, gate.ConnectionGeneration))
                        {
                            RoomInputGate.ApplyClientState(roomClient, gate);
                        }
                        break;
                    }
                    case M0SidebandKind.RecoveryStatus:
                    {
                        if (RunManager.Instance?.NetService is NetClientGameService recoveryClient && recoveryClient.HostNetId == senderId &&
                            M0SidebandChannel.DeserializePayload<RecoveryStatus>(json) is { } status &&
                            IsCurrentClientGeneration(recoveryClient, status.ConnectionGeneration))
                        {
                            if (status.Rejected && status.Paused) RecoveryBanner.ShowRejected(recoveryClient);
                            else RecoveryBanner.Show(status.Paused ? RecoveryBanner.Phase.Waiting : RecoveryBanner.Phase.Resumed,
                                status.WaitingPlayers, recoveryClient);
                            M0LiveDiagnostics.WriteLine($"M4.LanRecoveryStatus paused={status.Paused} rejected={status.Rejected}");
                        }
                        break;
                    }
                    case M0SidebandKind.ActionAck:
                    {
                        var ack = M0SidebandChannel.DeserializePayload<M0ActionAckPayload>(json);
                        if (ack != null)
                        {
                            MarkClientOutboxConfirmed(ack.ClientNetId, ack.ClientActionSeq);
                            M0LiveDiagnostics.WriteLine(
                                $"Client.ReceivedActionAck seq={ack.ClientActionSeq} hostActionId={ack.HostActionId} " +
                                $"status={ack.Status} dup={ack.WasDuplicate} energyAfter={ack.EnergyAfter} hostSpendCount={ack.SpendResourcesCount}");
                        }
                        break;
                    }
                    case M0SidebandKind.RejoinSync:
                    {
                        var sync = M0SidebandChannel.DeserializePayload<M0RejoinSyncPayload>(json);
                        if (sync != null && receiver?.NetClient != null && sync.TargetNetId == receiver.NetId && !IsFirstLanJoin(receiver))
                        {
                            if (sync.IdentityVerified && GetStagedJoin(receiver) is { } staged)
                            {
                                var ticket = new M0SeatTicketPayload
                                {
                                    NetId = sync.TargetNetId, SeatId = sync.SeatId,
                                    ReconnectToken = sync.ReconnectToken, ConnectionGeneration = sync.ConnectionGeneration,
                                };
                                if (!MatchesStagedSeat(staged, ticket)) break;
                                CommitStagedLanSeat(receiver, staged, ticket);
                            }
                            RejoinSyncByConnection.AddOrUpdate(receiver, sync);
                            M0LiveDiagnostics.WriteLine(
                                $"Client.ReceivedRejoinSync target={sync.TargetNetId} gen={sync.ConnectionGeneration} " +
                                $"verified={sync.IdentityVerified} energy={sync.HostEnergyForTarget} spendCount={sync.HostSpendResourcesCount} " +
                                $"pendingChoice={sync.PendingChoice?.ChoiceId.ToString() ?? "none"}");
                            if (!sync.IdentityVerified)
                            {
                                Interlocked.Exchange(ref _clientRejectedByHost, 1);
                                M0LiveDiagnostics.WriteLine($"Client.SeatClaimRejected target={sync.TargetNetId} seat={sync.SeatId}");
                            }
                            else
                            {
                                Interlocked.Exchange(ref _clientRejectedByHost, 0);
                            }
                        }
                        break;
                    }
                    case M0SidebandKind.HydrationReady:
                    {
                        var ready = M0SidebandChannel.DeserializePayload<M0HydrationReadyPayload>(json);
                        if (ready != null)
                        {
                            OnHostReceivedClientHydrationReady(senderId, ready);
                        }
                        break;
                    }
                }
            }
        }

        private static void AdvanceClientSequenceFloor(ulong netId, long floorSeq)
        {
            if (floorSeq > 0)
            {
                ClientExpectedSeqByNetId.AddOrUpdate(netId, floorSeq, (_, prev) => Math.Max(prev, floorSeq));
                long cur = Interlocked.Read(ref _clientSeqCounter);
                while (floorSeq > cur && Interlocked.CompareExchange(ref _clientSeqCounter, floorSeq, cur) != cur)
                {
                    cur = Interlocked.Read(ref _clientSeqCounter);
                }
                if (_clientBookmark != null && _clientBookmark.LastActionSeq < floorSeq)
                {
                    _clientBookmark.LastActionSeq = floorSeq;
                    try { SaveClientBookmarkFiles(_clientBookmark); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        M0LiveDiagnostics.WriteLine($"Client.BookmarkSequenceSaveFailed error={ex.GetType().Name}");
                    }
                }
                M0LiveDiagnostics.WriteLine($"Client.SeqFloorSynced netId={netId} floorSeq={floorSeq}");
            }
        }

        public static void ReconcileClientOutboxAfterHydration(
            NetClientGameService clientService,
            M0RejoinSyncPayload sync)
        {
            ulong netId = clientService.NetId;
            var ticket = new M0SeatTicketPayload
            {
                NetId = netId,
                SeatId = sync.SeatId,
                ConnectionGeneration = sync.ConnectionGeneration,
                ReconnectToken = sync.ReconnectToken
            };
            if (GetStagedJoin(clientService) is { } staged)
            {
                CommitStagedLanSeat(clientService, staged, ticket);
            }
            else if (_clientTicket is not { } current || current.NetId != netId ||
                current.ConnectionGeneration != sync.ConnectionGeneration || current.ReconnectToken != sync.ReconnectToken)
            {
                _clientTicket = ticket;
                SaveClientTicket(ticket);
                UpdateBookmarkFromTicket(ticket);
            }

            var outbox = LoadClientOutbox(netId);
            long maxOutboxSeq = outbox.Count > 0 ? outbox.Max(x => x.Envelope.ClientActionSeq) : 0;
            long maxLedgerSeq = sync.AcceptedLedgers.Count > 0 ? sync.AcceptedLedgers.Max(l => l.ClientActionSeq) : 0;
            long maxBookmarkSeq = _clientBookmark?.LastActionSeq ?? 0;
            AdvanceClientSequenceFloor(netId, Math.Max(maxOutboxSeq, Math.Max(maxLedgerSeq, maxBookmarkSeq)));

            if (outbox.Count == 0)
            {
                M0LiveDiagnostics.WriteLine($"Client.OutboxReconcile netId={netId} pending=0");
                M0LiveDiagnostics.WriteLine($"Client.RecoveryReady netId={netId} gen={sync.ConnectionGeneration} pending=0");
                return;
            }

            foreach (var item in outbox.Where(item => !item.Confirmed).ToArray())
            {
                M0LedgerEntryDto? matched = sync.AcceptedLedgers
                    .FirstOrDefault(l => l.ClientActionSeq == item.Envelope.ClientActionSeq);

                if (matched != null)
                {
                    item.Envelope.ForceResubmitProbe = true;
                    item.Envelope.ConnectionGeneration = sync.ConnectionGeneration;
                    item.Envelope.SeatId = sync.SeatId;
                    M0LiveDiagnostics.WriteLine(
                        $"Client.OutboxResubmitDuplicateProbe seq={item.Envelope.ClientActionSeq} card={item.Envelope.CardModelId} hostStatus={matched.Status}");
                    M0SidebandChannel.SendToHost(clientService, M0SidebandKind.ActionEnvelope, item.Envelope);
                    item.Confirmed = true;
                }
                else
                {
                    M0LiveDiagnostics.WriteLine(
                        $"Client.OutboxReturnedForResubmit seq={item.Envelope.ClientActionSeq} card={item.Envelope.CardModelId}");
                    outbox.Remove(item);
                }
            }

            WriteOutboxFile(netId, outbox);
            M0LiveDiagnostics.WriteLine($"Client.RecoveryReady netId={netId} gen={sync.ConnectionGeneration} pending={outbox.Count}");
        }

        private static void OnHostReceivedClientHydrationReady(ulong senderId, M0HydrationReadyPayload ready)
        {
            M0LiveDiagnostics.WriteLine(
                $"Host.ReceivedHydrationReady sender={senderId} gen={ready.ConnectionGeneration} " +
                $"clientEnergy={ready.ClientEnergyAfterHydration} clientHand={ready.ClientHandCount} " +
                $"pendingRestored={ready.PendingChoiceRestored}");

            var runManager = RunManager.Instance;
            var combatManager = CombatManager.Instance;
            var runState = runManager.DebugOnlyGetState();
            var combatState = combatManager.DebugOnlyGetState();
            if (runManager.NetService is not NetHostGameService || runState == null)
            {
                return;
            }

            if (runState.CurrentRoom is MerchantRoom)
            {
                var shop = MerchantRoomRecovery.Capture(runManager, runState);
                // E1 guests ignore the optional Votes field and attest only the inventory.
                // Select the schema explicitly; never retry a failed new digest as legacy.
                if (shop?.Votes != null && !ready.SupportsShopVotes)
                {
                    M0LiveDiagnostics.WriteLine("Shop.LegacyInventoryVerification");
                    shop = shop with { Votes = null };
                }
                VerifyRoomHydration(senderId, ready, runManager, shop == null ? null : MerchantRoomRecovery.Digest(shop), "Shop");
                return;
            }

            if (!combatManager.IsInProgress && RewardRoomRecovery.IsRewardBoundary(runManager, runState))
            {
                var rewards = RewardRoomRecovery.Capture(runManager, runState);
                VerifyRoomHydration(senderId, ready, runManager, rewards == null ? null : RewardRoomRecovery.Digest(rewards), "Rewards");
                return;
            }

            if (runState.CurrentRoom is RestSiteRoom)
            {
                var rest = RestSiteRecovery.Capture(runManager, runState);
                VerifyRoomHydration(senderId, ready, runManager, rest == null ? null : RestSiteRecovery.Digest(rest), "RestSite");
                return;
            }

            if (runState.CurrentRoom is MapRoom)
            {
                var map = MapRoomRecovery.Capture(runManager, runState);
                VerifyRoomHydration(senderId, ready, runManager, map == null ? null : MapRoomRecovery.Digest(map), "Map");
                return;
            }

            if (runState.CurrentRoom is EventRoom)
            {
                var currentEvent = EventRoomRecovery.Capture(runManager, runState);
                VerifyRoomHydration(senderId, ready, runManager, currentEvent == null ? null : EventRoomRecovery.Digest(currentEvent), "Event");
                return;
            }

            if (combatState == null) return;

            lock (Sync)
            {
                if (_hostSession == null || ready.ClientNetId != senderId ||
                    !SeatsByNetId.TryGetValue(senderId, out var identity) || ready.SeatId != identity.SeatId)
                {
                    M0LiveDiagnostics.WriteLine($"Host.HydrationReadyRejected sender={senderId} reason=seat");
                    return;
                }

                var seatState = _hostSession.GetSeat(identity.SeatId);
                var playerCombat = runState.GetPlayer(senderId)?.PlayerCombatState;
                if (seatState.ConnectionGeneration != ready.ConnectionGeneration || !seatState.IsConnected ||
                    playerCombat == null || playerCombat.Energy != ready.ClientEnergyAfterHydration ||
                    playerCombat.Hand.Cards.Count != ready.ClientHandCount ||
                    ActiveChoiceByNetId.ContainsKey(senderId) != ready.PendingChoiceRestored)
                {
                    M0LiveDiagnostics.WriteLine($"Host.HydrationReadyRejected sender={senderId} reason=generationOrSnapshot");
                    NotifyLanRecoveryRejected(runManager, senderId, ready);
                    return;
                }

                string expectedIdentity = CombatStateSnapshotMapper.CaptureCreatureIdentityDigest(combatState);
                if (ready.CreatureIdentityDigest != expectedIdentity)
                {
                    M0LiveDiagnostics.WriteLine(
                        $"Host.HydrationReadyRejected sender={senderId} reason=creatureIdentity host={expectedIdentity} client={ready.CreatureIdentityDigest}");
                    NotifyLanRecoveryRejected(runManager, senderId, ready);
                    return;
                }

                var seatSnapshots = runState.Players
                    .Select(player => CombatStateSnapshotMapper.CaptureSeatState(player, SeatsByNetId[player.NetId].SeatId))
                    .ToList();
                var combatSnapshot = new CombatSnapshot(
                    combatState.Encounter?.Id.ToString() ?? "combat",
                    combatState.RoundNumber,
                    seatSnapshots,
                    CombatStateSnapshotMapper.CaptureCombatRngStreams(runState),
                    ActiveChoiceByNetId.Values.ToList(),
                    Array.Empty<ActionSettlementRecord>());

                long lastSeq = HostLedgerHistoryByNetId.TryGetValue(senderId, out var history) && history.Count > 0
                    ? history[history.Count - 1].ClientActionSeq
                    : 0;
                var outcome = _hostSession.ReconcileReconnect(identity.SeatId, ready.ConnectionGeneration, lastSeq, combatSnapshot);
                if (outcome.Kind == RecoveryOutcomeKind.BlockedDivergence)
                {
                    NotifyLanRecoveryRejected(runManager, senderId, ready);
                    return;
                }
                if (M0LiveDiagnostics.M3TestEnabled)
                {
                    M0LiveDiagnostics.WriteLine(
                        $"Host.CombatReconciled sender={senderId} seat={identity.SeatId} gen={ready.ConnectionGeneration}");
                }

                bool canRelease = _hostSession.TryReleasePause(out string status);
                M0LiveDiagnostics.WriteLine($"Host.ReconcileOutcome status=\"{status}\"");
                if (!canRelease)
                {
                    if (runManager.NetService is NetHostGameService waitingHost) PublishLanRecovery(waitingHost);
                    return;
                }
            }

            runManager.ActionExecutor.Unpause();
            combatManager.Unpause();
            NormalizeHostCombatStateOnPauseRelease("HydrationReady");
            if (runManager.NetService is NetHostGameService resumedHost) PublishLanRecovery(resumedHost);
            M0LiveDiagnostics.WriteLine(
                $"HostPauseBarrier.Released combatPaused={combatManager.IsPaused} execPaused={runManager.ActionExecutor.IsPaused}");
            M0LiveDiagnostics.LogCombatSnapshot("Host.AfterRejoinRelease", senderId);
        }

        private static void VerifyRoomHydration(ulong senderId, M0HydrationReadyPayload ready, RunManager manager, string? digest, string label)
        {
            ActTransitionSnapshot? hostAct = manager.DebugOnlyGetState() is { } currentRun ? ActTransitionRecovery.Capture(manager, currentRun) : null;
            ActTransitionSnapshot? clientAct = ready.ActTransition;
            lock (Sync)
            {
                if (_hostSession == null || ready.ClientNetId != senderId ||
                    !SeatsByNetId.TryGetValue(senderId, out var identity) || ready.SeatId != identity.SeatId ||
                    !RawTokensByNetId.TryGetValue(senderId, out var token) || ready.ReconnectToken != token ||
                    digest == null || ready.RoomDigest != digest ||
                    hostAct == null || clientAct == null || hostAct.ActIndex != clientAct.ActIndex ||
                    hostAct.LastTransitioningAct != clientAct.LastTransitioningAct || !hostAct.ReadyPlayerIds.SequenceEqual(clientAct.ReadyPlayerIds) ||
                    !_hostSession.VerifyCheckpointSeat(identity.SeatId, ready.ConnectionGeneration))
                {
                    M0LiveDiagnostics.WriteLine($"{label}.HydrationReadyRejected sender={senderId} generation={ready.ConnectionGeneration}");
                    NotifyLanRecoveryRejected(manager, senderId, ready);
                    return;
                }

                bool released = _hostSession.TryReleasePause(out string status);
                M0LiveDiagnostics.WriteLine($"{label}.HostReconciled sender={senderId} generation={ready.ConnectionGeneration} released={released} status={status}");
                if (!released)
                {
                    if (manager.NetService is NetHostGameService waitingHost) PublishLanRecovery(waitingHost);
                    return;
                }
            }

            manager.ActionExecutor.Unpause();
            CombatManager.Instance.Unpause();
            NormalizeHostCombatStateOnPauseRelease(label);
            if (manager.NetService is NetHostGameService host && manager.DebugOnlyGetState() is { } state)
            {
                SendRoomInput(host, state, label, false);
                PublishLanRecovery(host);
            }
        }

        private static void NotifyLanRecoveryRejected(RunManager manager, ulong senderId, M0HydrationReadyPayload ready)
        {
            if (manager.NetService is not NetHostGameService { NetHost: ENetHost } host || _hostSession == null ||
                senderId != ready.ClientNetId || !SeatsByNetId.TryGetValue(senderId, out var identity) || identity.SeatId != ready.SeatId)
                return;
            var seat = _hostSession.GetSeat(identity.SeatId);
            if (!seat.IsConnected || seat.IsVerified || seat.ConnectionGeneration != ready.ConnectionGeneration) return;
            RejectedRecoveryByPeer[senderId] = ready.ConnectionGeneration;
            PublishLanRecovery(host);
        }

        private static void PublishLanRecovery(NetHostGameService host)
        {
            if (host.NetHost is not ENetHost || _hostSession == null) return;

            bool paused = _hostSession.IsInputPaused;
            var seats = SeatsByNetId.Values.Where(identity => identity.SeatId != 0)
                .Select(identity => _hostSession.GetSeat(identity.SeatId)).ToArray();
            var run = RunManager.Instance?.DebugOnlyGetState();
            var waitingIds = seats.Where(seat => !seat.IsVerified || !seat.IsConnected)
                .Select(seat => seat.Identity.PlatformUserId).ToHashSet();
            var waiting = run?.Players.Select((player, index) => (Player: player, Number: index + 1))
                .Where(entry => waitingIds.Contains(entry.Player.NetId)).ToArray();
            int[] waitingSeatIds = seats.Where(seat => waitingIds.Contains(seat.Identity.PlatformUserId))
                .Select(seat => seat.Identity.SeatId).Order().ToArray();
            string[] waitingNames = waiting?.Select(entry => $"#{entry.Number} " +
                (LanPlayerIdentity.GetKnownName(host, entry.Player.NetId) ?? entry.Player.Character.Title.GetFormattedText())).ToArray()
                ?? Array.Empty<string>();
            RecoveryBanner.Show(paused ? RecoveryBanner.Phase.Waiting : RecoveryBanner.Phase.Resumed, waitingNames, host);
            foreach (var seat in seats.Where(seat => seat.IsConnected))
            {
                ulong id = seat.Identity.PlatformUserId;
                bool rejected = paused && RejectedRecoveryByPeer.TryGetValue(id, out long generation) && generation == seat.ConnectionGeneration;
                M0SidebandChannel.SendToClient(host, id, M0SidebandKind.RecoveryStatus,
                    new RecoveryStatus(seat.ConnectionGeneration, paused, waitingSeatIds, waitingNames, rejected));
            }
        }

        private static string? GetRoomRecoveryLabel(RunManager manager, RunState state) => state.CurrentRoom switch
        {
            MerchantRoom => "Shop",
            RestSiteRoom => "RestSite",
            MapRoom => "Map",
            EventRoom => "Event",
            CombatRoom when !CombatManager.Instance.IsInProgress && RewardRoomRecovery.IsRewardBoundary(manager, state) => "Rewards",
            _ => null
        };

        private static void SendRoomInput(NetHostGameService host, RunState state, string label, bool paused)
        {
            string location = RecoveryPacket.Write(state.RunLocation.Serialize);
            foreach (Player player in state.Players)
            {
                if (player.NetId == host.NetId || !IsVerifiedHostPeer(player.NetId) || BuildTicketLocked(player.NetId) is not { } ticket) continue;

                M0SidebandChannel.SendToClient(host, player.NetId, M0SidebandKind.RoomInput,
                    new RoomInput(label, location, ticket.ConnectionGeneration, paused));
            }
        }

        private static void CollectPileMappings(
            ulong ownerNetId,
            PileType pileType,
            CardPile? pile,
            NetCombatCardDb? db,
            List<M0CardMappingDto> sink)
        {
            if (pile?.Cards == null || db == null) return;
            for (int i = 0; i < pile.Cards.Count; i++)
            {
                var card = pile.Cards[i];
                if (!db.TryGetCardId(card, out uint cid))
                {
                    continue;
                }
                sink.Add(new M0CardMappingDto
                {
                    OwnerNetId = ownerNetId,
                    PileType = (int)pileType,
                    Index = i,
                    CombatCardId = cid,
                    ModelId = card.Id.ToString()
                });
            }
        }

        private static void RecordLedgerHistory(
            ulong netId,
            long clientActionSeq,
            uint hostActionId,
            ActionExecutionStatus status,
            int energyAfter)
        {
            var list = HostLedgerHistoryByNetId.GetOrAdd(netId, _ => new List<M0LedgerEntryDto>());
            lock (list)
            {
                var existing = list.FirstOrDefault(x => x.ClientActionSeq == clientActionSeq);
                if (existing != null)
                {
                    if (hostActionId != 0) existing.HostActionId = hostActionId;
                    existing.Status = status;
                    if (energyAfter >= 0) existing.EnergyAfter = energyAfter;
                }
                else
                {
                    list.Add(new M0LedgerEntryDto
                    {
                        ClientActionSeq = clientActionSeq,
                        HostActionId = hostActionId,
                        Status = status,
                        EnergyAfter = energyAfter
                    });
                }
            }
        }

        private static M0SeatTicketPayload? BuildTicketLocked(ulong clientId)
        {
            lock (Sync)
            {
                if (_hostSession != null && SeatsByNetId.TryGetValue(clientId, out var identity) &&
                    RawTokensByNetId.TryGetValue(clientId, out var rawToken))
                {
                    var state = _hostSession.GetSeat(identity.SeatId);
                    return new M0SeatTicketPayload
                    {
                        NetId = clientId,
                        SeatId = identity.SeatId,
                        ReconnectToken = rawToken,
                        ConnectionGeneration = state.ConnectionGeneration
                    };
                }
            }
            return null;
        }

        private sealed class OutboxRecord
        {
            public M0ActionEnvelopePayload Envelope { get; set; } = new M0ActionEnvelopePayload();
            public bool Confirmed { get; set; }
        }

        private static readonly FieldInfo? ActionQueuesField =
            AccessTools.Field(typeof(ActionQueueSet), "_actionQueues");

        private static readonly Type? ActionQueueInnerType =
            AccessTools.Inner(typeof(ActionQueueSet), "ActionQueue");

        private static readonly FieldInfo? QueueOwnerIdField =
            ActionQueueInnerType == null ? null : AccessTools.Field(ActionQueueInnerType, "ownerId");

        private static readonly FieldInfo? QueueActionsField =
            ActionQueueInnerType == null ? null : AccessTools.Field(ActionQueueInnerType, "actions");

        private static readonly FieldInfo? QueueCancellingPlayCardField =
            ActionQueueInnerType == null ? null : AccessTools.Field(ActionQueueInnerType, "actionCancellingPlayCardActions");

        private static readonly FieldInfo? QueueCancellingPlayerCombatField =
            ActionQueueInnerType == null ? null : AccessTools.Field(ActionQueueInnerType, "isCancellingPlayerDrivenCombatActions");

        private static readonly FieldInfo? QueueCancellingCombatField =
            ActionQueueInnerType == null ? null : AccessTools.Field(ActionQueueInnerType, "isCancellingCombatActions");

        private static readonly FieldInfo? QueuePausedField =
            ActionQueueInnerType == null ? null : AccessTools.Field(ActionQueueInnerType, "isPaused");

        private static readonly FieldInfo? HandCurrentCardPlayField =
            AccessTools.Field(typeof(NPlayerHand), "_currentCardPlay");

        private static readonly FieldInfo? HandAwaitingQueueField =
            AccessTools.Field(typeof(NPlayerHand), "_holdersAwaitingQueue");

        private static readonly FieldInfo? HandSelectionTcsField =
            AccessTools.Field(typeof(NPlayerHand), "_selectionCompletionSource");

        private static readonly MethodInfo? HandReturnHolderMethod =
            AccessTools.Method(typeof(NPlayerHand), "ReturnHolderToHand");

        private static readonly MethodInfo? HandUpdateDisabledMethod =
            AccessTools.Method(typeof(NPlayerHand), "UpdateHandDisabledState");

        private static readonly PropertyInfo? HandCurrentModeProperty =
            AccessTools.Property(typeof(NPlayerHand), nameof(NPlayerHand.CurrentMode));

        private static readonly PropertyInfo? PlayerActionsDisabledSetter =
            AccessTools.Property(typeof(CombatManager), nameof(CombatManager.PlayerActionsDisabled));

        private static void CancelActiveHostCardPlayIfValid()
        {
            if (NPlayerHand.Instance is { } hand && Godot.GodotObject.IsInstanceValid(hand) && hand.InCardPlay)
            {
                hand.CancelAllCardPlay();
                HandCurrentCardPlayField?.SetValue(hand, null);
                M0LiveDiagnostics.WriteLine("Host.CombatInputCancelled activeCardPlay=true");
            }
        }

        internal static void NormalizeHostCombatStateOnPauseRelease(string source)
        {
            RunManager? runManager = RunManager.Instance;
            CombatManager? combatManager = CombatManager.Instance;
            if (runManager?.NetService is not NetHostGameService hostService ||
                combatManager is not { IsInProgress: true } ||
                combatManager.DebugOnlyGetState() is not { } combatState ||
                combatState.CurrentSide != CombatSide.Player ||
                combatManager.EndingPlayerTurnPhaseOne ||
                combatManager.EndingPlayerTurnPhaseTwo ||
                combatManager.IsEnemyTurnStarted)
            {
                return;
            }

            Player? hostPlayer = runManager.DebugOnlyGetState()?.GetPlayer(hostService.NetId);
            if (hostPlayer == null || hostPlayer.Creature.IsDead || combatManager.IsPlayerReadyToEndTurn(hostPlayer))
            {
                return;
            }

            var repairs = new List<string>();
            if (combatManager.PlayerActionsDisabled)
            {
                PlayerActionsDisabledSetter?.SetValue(combatManager, false);
                repairs.Add("PlayerActionsDisabled");
            }

            if (runManager.ActionQueueSynchronizer is { } sync &&
                sync.CombatState != ActionSynchronizerCombatState.PlayPhase)
            {
                sync.SetCombatState(ActionSynchronizerCombatState.PlayPhase);
                repairs.Add($"CombatState:{sync.CombatState}->PlayPhase");
            }

            NPlayerHand? hand = NPlayerHand.Instance;
            bool handValid = hand != null && Godot.GodotObject.IsInstanceValid(hand);
            bool inCardSelection = handValid && hand!.IsInCardSelection;
            bool overlayOpen = NOverlayStack.Instance is { ScreenCount: > 0 };
            bool hostInLocalSelection = inCardSelection || overlayOpen || HasActiveChoice(hostService.NetId);

            if (runManager.ActionQueueSet != null)
            {
                repairs.AddRange(NormalizeActionQueue(
                    runManager.ActionQueueSet,
                    hostService.NetId,
                    hostInLocalSelection,
                    runManager.ActionExecutor?.CurrentlyRunningAction));
            }

            if (handValid)
            {
                if (hand!.InCardPlay)
                {
                    hand.CancelAllCardPlay();
                    HandCurrentCardPlayField?.SetValue(hand, null);
                    repairs.Add("InCardPlay");
                }

                if (HandAwaitingQueueField?.GetValue(hand) is IEnumerable awaiting &&
                    runManager.ActionExecutor?.CurrentlyRunningAction == null &&
                    !HasLiveQueuedHostActions(runManager.ActionQueueSet, hostService.NetId))
                {
                    var orphans = awaiting.OfType<NHandCardHolder>().ToList();
                    foreach (NHandCardHolder holder in orphans)
                    {
                        HandReturnHolderMethod?.Invoke(hand, new object[] { holder });
                    }
                    if (orphans.Count > 0)
                    {
                        hand.ForceRefreshCardIndices();
                        repairs.Add($"OrphanHolders:{orphans.Count}");
                    }
                }

                if (!hostInLocalSelection && hand.CurrentMode != NPlayerHand.Mode.Play)
                {
                    object? tcs = HandSelectionTcsField?.GetValue(hand);
                    bool selectionFinished = tcs == null ||
                        (tcs.GetType().GetProperty("Task")?.GetValue(tcs) is Task selectionTask && selectionTask.IsCompleted);
                    if (selectionFinished)
                    {
                        HandCurrentModeProperty?.SetValue(hand, NPlayerHand.Mode.Play);
                        repairs.Add("HandMode->Play");
                    }
                }

                HandUpdateDisabledMethod?.Invoke(hand, new object[] { combatState });
                if (!overlayOpen && NCombatRoom.Instance?.Ui is { } combatUi)
                {
                    combatUi.Enable();
                }
            }

            if (repairs.Count > 0)
            {
                M0LiveDiagnostics.WriteLine(
                    $"Host.CombatRecoveryNormalized source={source} repairs=[{string.Join(",", repairs)}]");
            }
        }

        private static bool HasLiveQueuedHostActions(object? actionQueueSet, ulong ownerNetId)
        {
            if (actionQueueSet == null || ActionQueuesField?.GetValue(actionQueueSet) is not IList queues)
            {
                return false;
            }

            foreach (object? queue in queues)
            {
                if (queue == null || QueueOwnerIdField?.GetValue(queue) is not ulong ownerId || ownerId != ownerNetId)
                {
                    continue;
                }

                if (QueueActionsField?.GetValue(queue) is IList actions)
                {
                    foreach (object? item in actions)
                    {
                        if (item is GameAction action &&
                            action.State is not (GameActionState.Finished or GameActionState.Canceled))
                        {
                            return true;
                        }
                    }
                }
            }

            return false;
        }

        internal static List<string> NormalizeActionQueue(
            object actionQueueSet,
            ulong ownerNetId,
            bool inLocalSelection,
            object? currentlyRunningAction)
        {
            var repairs = new List<string>();
            if (ActionQueuesField?.GetValue(actionQueueSet) is not IList queues || inLocalSelection)
            {
                return repairs;
            }

            foreach (object? queue in queues)
            {
                if (queue == null || QueueOwnerIdField?.GetValue(queue) is not ulong ownerId || ownerId != ownerNetId)
                {
                    continue;
                }

                var actions = QueueActionsField?.GetValue(queue) as IList;
                while (actions is { Count: > 0 } &&
                       !ReferenceEquals(actions[0], currentlyRunningAction) &&
                       actions[0] is GameAction head &&
                       head.State is GameActionState.Finished or GameActionState.Canceled)
                {
                    actions.RemoveAt(0);
                    repairs.Add($"StaleHead:{head.State}");
                }

                object? cancellingPlayCard = QueueCancellingPlayCardField?.GetValue(queue);
                if (cancellingPlayCard != null)
                {
                    bool stillAwaitingChoice = actions != null &&
                        actions.Contains(cancellingPlayCard) &&
                        cancellingPlayCard is GameAction cancellingAction &&
                        cancellingAction.State == GameActionState.GatheringPlayerChoice;
                    if (!stillAwaitingChoice)
                    {
                        QueueCancellingPlayCardField!.SetValue(queue, null);
                        repairs.Add("actionCancellingPlayCardActions");
                    }
                }

                bool waitingChoiceAtHead = actions is { Count: > 0 } &&
                    actions[0] is GameAction front &&
                    front.State == GameActionState.GatheringPlayerChoice;
                if (!waitingChoiceAtHead)
                {
                    if (QueuePausedField?.GetValue(queue) is true)
                    {
                        QueuePausedField.SetValue(queue, false);
                        repairs.Add("queue.isPaused");
                    }

                    if (QueueCancellingPlayerCombatField?.GetValue(queue) is true)
                    {
                        QueueCancellingPlayerCombatField.SetValue(queue, false);
                        repairs.Add("isCancellingPlayerDrivenCombatActions");
                    }

                    if (QueueCancellingCombatField?.GetValue(queue) is true)
                    {
                        QueueCancellingCombatField.SetValue(queue, false);
                        repairs.Add("isCancellingCombatActions");
                    }
                }
            }

            return repairs;
        }

        internal static string DescribeHostQueueState(ActionQueueSet? queueSet, ulong hostNetId)
        {
            if (queueSet == null || ActionQueuesField?.GetValue(queueSet) is not IList queues)
            {
                return "unavailable";
            }

            foreach (object? queue in queues)
            {
                if (queue == null || QueueOwnerIdField?.GetValue(queue) is not ulong ownerId || ownerId != hostNetId)
                {
                    continue;
                }

                var actions = QueueActionsField?.GetValue(queue) as IList;
                string headState = actions is { Count: > 0 } && actions[0] is GameAction head
                    ? $"{head.GetType().Name}:{head.State}"
                    : "empty";
                return $"count={actions?.Count ?? 0} head={headState} paused={QueuePausedField?.GetValue(queue)} " +
                    $"cancelPlay={QueueCancellingPlayCardField?.GetValue(queue) != null} " +
                    $"cancelPlayer={QueueCancellingPlayerCombatField?.GetValue(queue)} " +
                    $"cancelCombat={QueueCancellingCombatField?.GetValue(queue)}";
            }

            return "missingHostQueue";
        }

        private static string GetRuntimePath(string fileName)
        {
            string dir = Path.Combine(M0LiveDiagnostics.DataDirectory, "runtime");
            Directory.CreateDirectory(dir);
            return Path.Combine(dir, fileName);
        }

        private static void SaveClientTicket(M0SeatTicketPayload ticket)
        {
            string path = GetRuntimePath($"ticket_{ticket.NetId}.json");
            File.WriteAllText(path, JsonSerializer.Serialize(ticket, JsonOptions));
        }

        private static void UpdateBookmarkFromTicket(M0SeatTicketPayload ticket)
        {
            PersistedClientSessionBookmark? loaded = null;
            if (_clientBookmark == null)
            {
                TryLoadClientBookmark(ticket.NetId, out loaded);
            }

            PersistedClientSessionBookmark bookmark = _clientBookmark ?? loaded ?? new PersistedClientSessionBookmark
            {
                Transport = TransportKind.ENet,
                HostIp = M0LiveDiagnostics.ForcedENetIp ?? "127.0.0.1",
                HostPort = M0LiveDiagnostics.ForcedENetPort ?? LanEndpoint.LegacyPort
            };
            if (bookmark.Transport == TransportKind.ENet && M0LiveDiagnostics.ForcedENetPort is { } forcedPort)
            {
                bookmark.HostPort = forcedPort;
            }
            bookmark.NetId = ticket.NetId != 0 ? ticket.NetId : bookmark.NetId;
            bookmark.SeatId = ticket.SeatId;
            bookmark.ReconnectToken = ticket.ReconnectToken;
            bookmark.UpdatedUtc = DateTimeOffset.UtcNow;
            _clientBookmark = bookmark;
            SaveClientBookmarkFiles(bookmark);
        }

        private static void SaveClientBookmarkFiles(PersistedClientSessionBookmark bookmark)
        {
            if (bookmark.NetId != 0)
            {
                SessionCheckpointStore.SaveClientBookmark(GetRuntimePath($"bookmark_{bookmark.NetId}.json"), bookmark);
            }
            SessionCheckpointStore.SaveClientBookmark(GetRuntimePath("bookmark_last.json"), bookmark);
        }

        private static M0SeatTicketPayload? TryLoadClientTicket(ulong netId)
        {
            string path = GetRuntimePath($"ticket_{netId}.json");
            if (!File.Exists(path)) return null;
            try
            {
                return JsonSerializer.Deserialize<M0SeatTicketPayload>(File.ReadAllText(path), JsonOptions);
            }
            catch
            {
                return null;
            }
        }

        private static void SaveClientOutbox(ulong netId, M0ActionEnvelopePayload envelope, bool confirmed)
        {
            var list = LoadClientOutbox(netId);
            list.Add(new OutboxRecord { Envelope = envelope, Confirmed = confirmed });
            WriteOutboxFile(netId, list);
        }

        private static void MarkClientOutboxConfirmed(ulong netId, long seq)
        {
            var list = LoadClientOutbox(netId);
            foreach (var r in list)
            {
                if (r.Envelope.ClientActionSeq == seq) r.Confirmed = true;
            }
            WriteOutboxFile(netId, list);
        }

        private static List<OutboxRecord> LoadClientOutbox(ulong netId)
        {
            string path = GetRuntimePath($"outbox_{netId}.json");
            if (!File.Exists(path)) return new List<OutboxRecord>();
            try
            {
                return JsonSerializer.Deserialize<List<OutboxRecord>>(File.ReadAllText(path), JsonOptions)
                       ?? new List<OutboxRecord>();
            }
            catch
            {
                return new List<OutboxRecord>();
            }
        }

        private static void WriteOutboxFile(ulong netId, List<OutboxRecord> records)
        {
            string path = GetRuntimePath($"outbox_{netId}.json");
            File.WriteAllText(path, JsonSerializer.Serialize(records, JsonOptions));
        }
    }
}
