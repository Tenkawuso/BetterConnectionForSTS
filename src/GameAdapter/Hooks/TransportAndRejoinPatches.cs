using System;
using System.Collections.Generic;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using BetterConnection.GameAdapter.Diagnostics;
using BetterConnection.GameAdapter.Hydration;
using BetterConnection.GameAdapter.UI;
using BetterConnection.GameAdapter.Wire;
using BetterConnection.Transport;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Connection;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Lobby;
using MegaCrit.Sts2.Core.Multiplayer.Transport.ENet;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;

namespace BetterConnection.GameAdapter.Hooks
{
    /// <summary>
    /// Single-owner M0 hooks for ENet peer eviction on reconnect, custom 0xBC sideband packet dispatch,
    /// mid-run/mid-combat JoinFlow intercept, and per-tick control command/sideband polling.
    /// </summary>
    internal static class TransportAndRejoinPatches
    {
        private static bool _sceneTreeLoopHooked;

        [HarmonyPatch(typeof(NGame), nameof(NGame._Ready))]
        private static class NGameReadyPatch
        {
            private static void Postfix(NGame __instance)
            {
                if (_sceneTreeLoopHooked) return;
                Godot.SceneTree? tree = __instance.GetTree();
                if (tree == null) return;

                _sceneTreeLoopHooked = true;
                RecoveryBanner.Install(__instance);
                tree.ProcessFrame += OnSceneTreeProcessFrame;
                M0LiveDiagnostics.WriteLine($"NGame._Ready hooked SceneTree.ProcessFrame role={M0LiveDiagnostics.Role}");
            }

            private static void OnSceneTreeProcessFrame()
            {
                try
                {
                    M2ProtocolSelfTest.TryRunAndExitIfRequested();
                    if (M0LiveDiagnostics.Role == "host")
                    {
                        HostControlPump.Poll();
                    }
                    else if (M0LiveDiagnostics.Role == "client")
                    {
                        ClientControlPump.Poll();
                    }
                }
                catch (Exception ex)
                {
                    M0LiveDiagnostics.WriteLine($"ProcessFrame.ControlError {ex.Message}");
                }
            }
        }
        private static readonly AccessTools.FieldRef<NetHostGameService, object>? HostHandshakeMgr =
            SafeFieldRef<NetHostGameService, object>("_handshakeManager");

        private static readonly AccessTools.FieldRef<NetClientGameService, object>? ClientHandshakeMgr =
            SafeFieldRef<NetClientGameService, object>("_handshakeManager");

        private static AccessTools.FieldRef<T, TField>? SafeFieldRef<T, TField>(string fieldName) where T : class
        {
            try
            {
                return AccessTools.FieldRefAccess<T, TField>(fieldName);
            }
            catch
            {
                return null;
            }
        }

        [HarmonyPatch(typeof(ENetHost), nameof(ENetHost.StartHost))]
        private static class ENetHostStartHostPatch
        {
            private static void Prefix(ref int maxClients)
            {
                if (maxClients < 16)
                {
                    maxClients = 16;
                }
            }

            private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
            {
                int replaced = 0;
                var bindAddress = AccessTools.Method(typeof(LanLobbyConnection), nameof(LanLobbyConnection.GetRequestedBindAddress));
                foreach (var instruction in instructions)
                {
                    if (instruction.opcode == OpCodes.Ldstr && Equals(instruction.operand, LanEndpoint.AutomaticBindAddress))
                    {
                        instruction.opcode = OpCodes.Call;
                        instruction.operand = bindAddress;
                        replaced++;
                    }
                    yield return instruction;
                }
                if (replaced != 1)
                    throw new InvalidOperationException("Expected one native ENet bind address in ENetHost.StartHost.");
            }
        }

        [HarmonyPatch(typeof(NetHostGameService), nameof(NetHostGameService.StartENetHost))]
        private static class RememberEnetEndpointPatch
        {
            private static void Postfix(NetHostGameService __instance, ushort __0, NetErrorInfo? __result)
            {
                if (__result == null) LanLobbyConnection.RememberHostEndpoint(__instance, __0);
            }
        }

        [HarmonyPatch(typeof(ENetHost), nameof(ENetHost.Update))]
        private static class ENetHostUpdatePatch
        {
            private static readonly System.Reflection.FieldInfo? ConnectedPeersField =
                AccessTools.Field(typeof(ENetHost), "_connectedPeers");

            private static readonly System.Reflection.FieldInfo? IsConnectedField =
                AccessTools.Field(typeof(ENetHost), "_isConnected");

            private static readonly System.Reflection.MethodInfo? HandleClientDisconnectionMethod =
                AccessTools.Method(typeof(ENetHost), "HandleClientDisconnection");

            private static void Prefix()
            {
                try
                {
                    M0LiveCoordinator.ProcessInboundSidebandMessages();
                    HostControlPump.Poll();
                }
                catch (Exception ex)
                {
                    M0LiveDiagnostics.WriteLine($"ENetHost.Update.Error {ex.Message}");
                }
            }

            private static void Postfix(ENetHost __instance)
            {
                try
                {
                    ReapDisconnectedPeers(__instance);
                }
                catch (Exception ex)
                {
                    M0LiveDiagnostics.WriteLine($"ENetHost.ReapPeers.Error {ex.Message}");
                }
            }

            private static void ReapDisconnectedPeers(ENetHost host)
            {
                if (IsConnectedField?.GetValue(host) is not bool isConnected || !isConnected ||
                    ConnectedPeersField?.GetValue(host) is not System.Collections.IList peers ||
                    peers.Count == 0 ||
                    HandleClientDisconnectionMethod == null)
                {
                    return;
                }

                List<object>? deadConns = null;
                foreach (object conn in peers)
                {
                    object? peerObj = AccessTools.Field(conn.GetType(), "peer")?.GetValue(conn);
                    bool dead = peerObj is not Godot.ENetPacketPeer peer ||
                                !Godot.GodotObject.IsInstanceValid(peer) ||
                                peer.GetState() == Godot.ENetPacketPeer.PeerState.Disconnected ||
                                peer.GetState() == Godot.ENetPacketPeer.PeerState.Zombie;
                    if (dead)
                    {
                        deadConns ??= new List<object>();
                        deadConns.Add(conn);
                    }
                }

                if (deadConns == null) return;

                foreach (object deadConn in deadConns)
                {
                    ulong netId = (ulong)(AccessTools.Field(deadConn.GetType(), "netId")?.GetValue(deadConn) ?? 0UL);
                    M0LiveDiagnostics.WriteLine($"ENetHost.ReapDeadPeer netId={netId} reason=Timeout");
                    HandleClientDisconnectionMethod.Invoke(host, new object[] { deadConn, NetError.Timeout, true });
                }
            }
        }

        [HarmonyPatch(typeof(ENetHost), "HandlePacketReceived")]
        private static class ENetHostHandlePacketReceivedPatch
        {
            private static void Prefix(ENetHost __instance, out int __state)
            {
                var handshakesObj = AccessTools.Field(typeof(ENetHost), "_receivedHandshakes")?.GetValue(__instance);
                __state = handshakesObj is System.Collections.IList handshakes ? handshakes.Count : 0;
            }

            private static void Postfix(ENetHost __instance, int __state)
            {
                try
                {
                    var handshakesObj = AccessTools.Field(typeof(ENetHost), "_receivedHandshakes")?.GetValue(__instance);
                    var peersObj = AccessTools.Field(typeof(ENetHost), "_connectedPeers")?.GetValue(__instance);
                    if (handshakesObj is not System.Collections.IList handshakes ||
                        peersObj is not System.Collections.IList peers ||
                        handshakes.Count <= __state ||
                        peers.Count == 0)
                    {
                        return;
                    }

                    object? latestHandshake = handshakes[handshakes.Count - 1];
                    object? conn = latestHandshake == null
                        ? null
                        : AccessTools.Field(latestHandshake.GetType(), "conn")?.GetValue(latestHandshake);
                    if (conn == null) return;

                    ulong netId = (ulong)(AccessTools.Field(conn.GetType(), "netId")?.GetValue(conn) ?? 0UL);
                    object? incomingPeer = AccessTools.Field(conn.GetType(), "peer")?.GetValue(conn);
                    if (netId == 0 || !M0LiveCoordinator.CanAcceptReturningENetPeer(netId)) return;

                    ulong incomingInstId = (incomingPeer as Godot.GodotObject)?.GetInstanceId() ?? 0UL;
                    bool incomingAlreadyConnected = false;
                    ulong staleNetId = 0;

                    foreach (object existingConn in peers)
                    {
                        ulong existingNetId = (ulong)(AccessTools.Field(existingConn.GetType(), "netId")?.GetValue(existingConn) ?? 0UL);
                        object? existingPeer = AccessTools.Field(existingConn.GetType(), "peer")?.GetValue(existingConn);
                        ulong existingInstId = (existingPeer as Godot.GodotObject)?.GetInstanceId() ?? 0UL;

                        if (incomingInstId != 0 && existingInstId == incomingInstId)
                        {
                            incomingAlreadyConnected = true;
                            break;
                        }

                        if (existingNetId == netId && !ReferenceEquals(existingPeer, incomingPeer) &&
                            (incomingInstId == 0 || existingInstId != incomingInstId))
                        {
                            staleNetId = netId;
                        }
                    }

                    if (!incomingAlreadyConnected && staleNetId != 0)
                    {
                        M0LiveDiagnostics.WriteLine(
                            $"ENetHost.EvictStalePeer netId={staleNetId} incomingInst={incomingInstId} peers={peers.Count} (preventing IdCollision)");
                        AccessTools.Method(typeof(ENetHost), "DisconnectClientInternal")
                            ?.Invoke(__instance, new object[] { staleNetId, NetError.Quit, true, true });
                    }
                }
                catch (Exception ex)
                {
                    M0LiveDiagnostics.WriteLine($"ENetHost.HandlePacketReceived.Error {ex.Message}");
                }
            }
        }

        [HarmonyPatch(typeof(ENetHost), nameof(ENetHost.SendMessageToClient))]
        private static class ENetHostSendToClientPatch
        {
            private static bool Prefix(ulong peerId, byte[] bytes)
            {
                // Sideband packets start with 0xBC; only suppress vanilla outgoing confirmation packet on fault trigger.
                if (bytes != null && bytes.Length > 0 && bytes[0] != 0xBC &&
                    M0LiveCoordinator.ShouldSuppressOutgoingActionEnqueued(peerId))
                {
                    M0LiveDiagnostics.WriteLine(
                        $"FaultInjection.DroppedWirePacketToClient peerId={peerId} firstByte=0x{bytes[0]:X2} len={bytes.Length}");
                    return false;
                }
                return true;
            }
        }

        [HarmonyPatch(typeof(ENetClient), nameof(ENetClient.Update))]
        private static class ENetClientUpdatePatch
        {
            private static void Prefix()
            {
                try
                {
                    M0LiveCoordinator.ProcessInboundSidebandMessages();
                    ClientControlPump.Poll();
                }
                catch (Exception ex)
                {
                    M0LiveDiagnostics.WriteLine($"ENetClient.Update.Error {ex.Message}");
                }
            }
        }

        [HarmonyPatch(typeof(NetHostGameService), nameof(NetHostGameService.OnPacketReceived))]
        private static class NetHostPacketReceivedPatch
        {
            private static bool Prefix(NetHostGameService __instance, ulong senderId, byte[] packetBytes)
            {
                if (!M0SidebandChannel.TryDecode(packetBytes, out var kind, out string json))
                {
                    return true;
                }

                if (kind == M0SidebandKind.LanPlayerName)
                {
                    LanPlayerIdentity.ReceiveName(__instance, senderId, json);
                }
                else if (kind == M0SidebandKind.ConfirmStagedSeat)
                {
                    LanSeatStartGate.Confirm(__instance, senderId, json);
                }
                else if (kind is M0SidebandKind.SeatClaim or M0SidebandKind.ActionEnvelope or M0SidebandKind.HydrationReady)
                {
                    M0SidebandChannel.TryHandleIncomingPacket(senderId, packetBytes);
                    M0LiveCoordinator.ProcessInboundSidebandMessages();
                }
                return false;
            }
        }

        [HarmonyPatch(typeof(NetClientGameService), nameof(NetClientGameService.OnPacketReceived))]
        private static class NetClientPacketReceivedPatch
        {
            private static bool Prefix(NetClientGameService __instance, ulong senderId, byte[] packetBytes)
            {
                if (!M0SidebandChannel.TryDecode(packetBytes, out var kind, out string json))
                {
                    return true;
                }

                if (senderId != __instance.NetClient?.HostNetId || !M0LiveCoordinator.CanUseClientConnection(__instance)) return false;
                if (kind == M0SidebandKind.LanNameRoster)
                {
                    LanPlayerIdentity.ReceiveRoster(__instance, json);
                }
                else if (kind is M0SidebandKind.SeatTicket or M0SidebandKind.StageSeatTicket or M0SidebandKind.ActionAck or
                    M0SidebandKind.RejoinSync or M0SidebandKind.MerchantPurchaseResult or M0SidebandKind.RoomInput or
                    M0SidebandKind.RecoveryStatus)
                {
                    M0SidebandChannel.TryHandleIncomingPacket(senderId, packetBytes, __instance);
                    M0LiveCoordinator.ProcessInboundSidebandMessages();
                }
                return false;
            }
        }

        [HarmonyPatch]
        private static class LanJoinNamePatch
        {
            private static IEnumerable<System.Reflection.MethodBase> TargetMethods()
            {
                yield return AccessTools.Method(typeof(JoinFlow), "AttemptJoin");
                yield return AccessTools.Method(typeof(JoinFlow), "AttemptLoadJoin");
                yield return AccessTools.Method(typeof(JoinFlow), "AttemptRejoin");
            }

            private static void Prefix(JoinFlow __instance)
            {
                if (__instance.NetService is NetClientGameService client && M0LiveCoordinator.CanUseClientConnection(client))
                    LanPlayerIdentity.SendLocalName(client);
            }
        }

        [HarmonyPatch(typeof(JoinFlow), nameof(JoinFlow.Begin))]
        private static class JoinFlowBeginPatch
        {
            private static void Prefix(JoinFlow __instance)
            {
                if (AccessTools.Field(typeof(JoinFlow), "_initializer")?.GetValue(__instance) is
                    MegaCrit.Sts2.Core.Multiplayer.Connection.IClientConnectionInitializer init)
                {
                    ENetClientInitializerConnectPatch.ApplyForcedRoute(init);
                    bool firstLanJoin = LanLobbyConnection.IsFirstJoin(init);
                    if (__instance.NetService is NetClientGameService client)
                        M0LiveCoordinator.TrackClientJoin(client, firstLanJoin, init);
                    if (!firstLanJoin) M0LiveCoordinator.RecordClientInitializer(init);
                }
                M0LiveCoordinator.NotifyJoinFlowStarted();
            }

            private static void Postfix(JoinFlow __instance, ref Task<JoinResult> __result)
            {
                __result = InterceptRunningJoinAsync(__instance, __result);
            }

            private static async Task<JoinResult> InterceptRunningJoinAsync(JoinFlow flow, Task<JoinResult> inner)
            {
                IClientConnectionInitializer? initializer = AccessTools.Field(typeof(JoinFlow), "_initializer")?.GetValue(flow)
                    as IClientConnectionInitializer;
                try
                {
                    JoinResult result = await inner;
                    if (flow.NetService is NetClientGameService superseded && !M0LiveCoordinator.CanUseClientConnection(superseded))
                    {
                        superseded.Disconnect(NetError.Quit, false);
                        throw new ClientConnectionFailedException("The LAN session changed during the join.",
                            new NetErrorInfo(NetError.CancelledJoin, true));
                    }
                    if (result.sessionState.HasValue && flow.NetService is NetClientGameService connectedClient && connectedClient.IsConnected)
                    {
                        M0LiveCoordinator.RecordConnectedSteamHost(connectedClient);
                    }

                    if (result.loadJoinResponse.HasValue)
                    {
                        M0LiveCoordinator.ResetClientBackoff();
                    }
                    if (result.sessionState == RunSessionState.Running && result.rejoinResponse.HasValue &&
                        (initializer == null || !LanLobbyConnection.IsFirstJoin(initializer)))
                    {
                        M0LiveCoordinator.ResetClientBackoff();
                        ClientRejoinResponseMessage rejoin = result.rejoinResponse.Value;
                        M0LiveDiagnostics.WriteLine(
                            $"JoinFlow.InterceptedRunningState netId={flow.NetService.NetId} players={rejoin.serializableRun.Players.Count}");

                        if (flow.NetService is NetClientGameService clientService)
                        {
                            if (M0LiveCoordinator.IsHydratingClientCombat)
                            {
                                clientService.Disconnect(NetError.Quit, false);
                                throw new ClientConnectionFailedException("A rejoin is already being restored.",
                                    new NetErrorInfo(NetError.CancelledJoin, true));
                            }
                            // JoinFlow can complete inside packet dispatch. Hydration updates the service and
                            // registers run handlers, so start it on the main loop after dispatch unwinds.
                            M0LiveCoordinator.IsHydratingClientCombat = true;
                            Godot.Callable.From(() =>
                            {
                                _ = MidRunCombatHydrator.HydrateRunningGameAsync(clientService, rejoin);
                            }).CallDeferred();
                            result.sessionState = null;
                        }
                    }
                    return result;
                }
                catch (ClientConnectionFailedException ex)
                {
                    if ((initializer == null || (!LanLobbyConnection.IsFirstJoin(initializer) &&
                        !M0LiveCoordinator.IsStagedLanJoin(initializer))) &&
                        (flow.NetService is not NetClientGameService client || M0LiveCoordinator.CanUseClientConnection(client)))
                        M0LiveCoordinator.OnObservedNativeJoinFailure(initializer, ex);
                    throw;
                }
                finally
                {
                    M0LiveCoordinator.NotifyJoinFlowCompleted();
                }
            }
        }

        [HarmonyPatch(typeof(JoinFlow), "AttemptRejoin")]
        private static class JoinFlowAttemptRejoinPatch
        {
            private static void Prefix(JoinFlow __instance)
            {
                if (__instance.NetService is NetClientGameService clientService)
                {
                    M0LiveCoordinator.SendClientSeatClaim(clientService);
                }
            }
        }

        [HarmonyPatch(typeof(ENetClientConnectionInitializer), nameof(ENetClientConnectionInitializer.Connect))]
        private static class ENetClientInitializerConnectPatch
        {
            private static readonly ConditionalWeakTable<ENetClientConnectionInitializer, object> ResolvedConnections = new();

            private static readonly System.Reflection.FieldInfo? NetIdField =
                AccessTools.Field(typeof(ENetClientConnectionInitializer), "_netId");

            private static readonly System.Reflection.FieldInfo? IpField =
                AccessTools.Field(typeof(ENetClientConnectionInitializer), "_ip");

            private static readonly System.Reflection.FieldInfo? PortField =
                AccessTools.Field(typeof(ENetClientConnectionInitializer), "_port");

            private static bool Prefix(ENetClientConnectionInitializer __instance, INetClientGameService __0,
                CancellationToken __1, ref Task<NetErrorInfo?> __result)
            {
                if (ResolvedConnections.TryGetValue(__instance, out _)) return true;
                ApplyForcedRoute(__instance);
                if (IpField?.GetValue(__instance) is not string host || LanEndpoint.IsIPv4Literal(host)) return true;

                ulong netId = (ulong)(NetIdField?.GetValue(__instance) ?? 0UL);
                ushort port = (ushort)(PortField?.GetValue(__instance) ?? LanEndpoint.LegacyPort);
                __result = ConnectByHostnameAsync(__0, host, port, netId, __1);
                return false;
            }

            private static async Task<NetErrorInfo?> ConnectByHostnameAsync(INetClientGameService service, string host,
                ushort port, ulong netId, CancellationToken cancellation)
            {
                using var lookup = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                lookup.CancelAfter(TimeSpan.FromSeconds(8));
                string? address;
                try
                {
                    address = await LanEndpoint.ResolveIPv4Async(host).WaitAsync(lookup.Token);
                }
                catch (OperationCanceledException)
                {
                    return new NetErrorInfo(cancellation.IsCancellationRequested ? NetError.CancelledJoin : NetError.Timeout, true);
                }
                if (address == null) return new NetErrorInfo(Godot.Error.CantResolve);

                // Keep the original hostname on the JoinFlow initializer for the next reconnect.
                var connection = new ENetClientConnectionInitializer(netId, address, port);
                ResolvedConnections.Add(connection, new object());
                return await connection.Connect(service, cancellation);
            }

            internal static void ApplyForcedRoute(IClientConnectionInitializer initializer)
            {
                if (initializer is not ENetClientConnectionInitializer enet)
                {
                    return;
                }

                ulong netId = (ulong)(NetIdField?.GetValue(enet) ?? 0UL);
                string ip = IpField?.GetValue(enet) as string ?? "127.0.0.1";
                ushort port = (ushort)(PortField?.GetValue(enet) ?? LanEndpoint.LegacyPort);
                bool forced = false;

                if (!string.IsNullOrWhiteSpace(M0LiveDiagnostics.ForcedENetIp) &&
                    !string.Equals(ip, M0LiveDiagnostics.ForcedENetIp, StringComparison.Ordinal))
                {
                    ip = M0LiveDiagnostics.ForcedENetIp!;
                    IpField?.SetValue(enet, ip);
                    forced = true;
                }

                if (M0LiveDiagnostics.ForcedENetPort is { } forcedPort && port != forcedPort)
                {
                    port = forcedPort;
                    PortField?.SetValue(enet, port);
                    forced = true;
                }

                if (forced)
                {
                    M0LiveDiagnostics.WriteLine($"Client.ENetRouteSelected netId={netId} port={port} forced=True");
                }
            }
        }

        [HarmonyPatch(typeof(JoinFlow), "AttemptLoadJoin")]
        private static class JoinFlowAttemptLoadJoinPatch
        {
            private static void Prefix(JoinFlow __instance)
            {
                if (__instance.NetService is NetClientGameService clientService)
                {
                    M0LiveCoordinator.SendClientSeatClaim(clientService);
                }
            }
        }
    }
}
