using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using BetterConnection.GameAdapter.Wire;
using BetterConnection.Party;
using HarmonyLib;
using MegaCrit.Sts2.Core.Daily;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Orbs;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Connection;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Lobby;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves.Runs;
using MegaCrit.Sts2.Core.Unlocks;

namespace BetterConnection.GameAdapter.Diagnostics
{
    /// <summary>
    /// Runs M2 lobby protocol round-trip and handshake mismatch verification inside the live STS2 .NET 9 runtime
    /// when launched with --bc-self-test=m2-protocol.
    /// </summary>
    internal static class M2ProtocolSelfTest
    {
        private static int _executed;

        public static bool IsRequested() =>
            string.Equals(
                M0LiveDiagnostics.TryGetArgValuePublic("--bc-self-test"),
                "m2-protocol",
                StringComparison.OrdinalIgnoreCase);

        public static void TryRunAndExitIfRequested()
        {
            if (!IsRequested() || System.Threading.Interlocked.Exchange(ref _executed, 1) != 0)
            {
                return;
            }

            int exitCode = 1;
            try
            {
                ExecuteAll();
                exitCode = 0;
                M0LiveDiagnostics.WriteLine("M2.SelfTest.PASSED");
            }
            catch (Exception ex)
            {
                M0LiveDiagnostics.WriteLine($"M2.SelfTest.FAILED {ex}");
            }

            if (NGame.Instance?.GetTree() is { } tree)
            {
                tree.Quit(exitCode);
            }
            System.Threading.Tasks.Task.Run(() =>
            {
                System.Threading.Thread.Sleep(250);
                Environment.Exit(exitCode);
            });
        }

        private static void ExecuteAll()
        {
            VerifyLocalPeerVersionInfo();
            foreach (int count in new[] { 4, 5, 7, 8 })
            {
                VerifyLobbyMessagesRoundTrip(count);
            }
            VerifyHandshakeRejectsMismatchBeforeLobby();
            VerifyGlassOrbPassiveFieldAndWireRoundTrip();
        }

        private static void VerifyLocalPeerVersionInfo()
        {
            PeerVersionInfo local = PeerVersionInfo.LocalDefault();
            if (local.gameplayAffectingMods == null ||
                !local.gameplayAffectingMods.Contains(PartyCapacityPolicy.ProtocolModEntry, StringComparer.Ordinal))
            {
                throw new InvalidOperationException(
                    $"Expected '{PartyCapacityPolicy.ProtocolModEntry}' in PeerVersionInfo.LocalDefault().gameplayAffectingMods, " +
                    $"got [{string.Join(", ", local.gameplayAffectingMods ?? new List<string>())}].");
            }
            M0LiveDiagnostics.WriteLine($"M2.SelfTest.Case version=ok modEntry={PartyCapacityPolicy.ProtocolModEntry}");
        }

        private static void VerifyLobbyMessagesRoundTrip(int playerCount)
        {
            var chars = ModelDb.AllCharacters.ToArray();
            var mods = new List<SerializableModifier>
            {
                new SerializableModifier { Id = new ModelId("MODIFIER", "DRAFT") },
                new SerializableModifier { Id = new ModelId("MODIFIER", "HOARDER") }
            };
            var players = new List<StartRunLobbyPlayer>(playerCount);

            for (int i = 0; i < playerCount; i++)
            {
                players.Add(new StartRunLobbyPlayer
                {
                    id = i == 0 ? 1UL : (ulong)(1000 * i),
                    slotId = i,
                    character = chars[i % chars.Length],
                    unlockState = new SerializableUnlockState(),
                    maxStandardAscension = i + 3,
                    maxBlitzAscension = i % 3,
                    isRotatingDread = i % 2 == 0,
                    isModded = true,
                    isReady = i != playerCount - 1
                });
            }

            var daily = new TimeServerResult
            {
                serverTime = new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero),
                localReceivedTime = new DateTimeOffset(2026, 12, 1, 12, 0, 1, TimeSpan.Zero)
            };
            var joinMsg = new ClientLobbyJoinResponseMessage
            {
                playersInLobby = players,
                dailyTime = daily,
                seed = $"M2JOIN{playerCount}",
                gameMode = GameMode.Standard,
                isCustom = true,
                ascension = 9,
                modifiers = mods
            };

            var joinWriter = new PacketWriter();
            joinMsg.Serialize(joinWriter);
            joinWriter.ZeroByteRemainder();
            byte[] joinBytes = new byte[joinWriter.BytePosition];
            Array.Copy(joinWriter.Buffer, joinBytes, joinBytes.Length);

            var joinReader = new PacketReader();
            joinReader.Reset(joinBytes);
            var decodedJoin = new ClientLobbyJoinResponseMessage();
            decodedJoin.Deserialize(joinReader);

            AssertSamePlayers(players, decodedJoin.playersInLobby, "ClientLobbyJoinResponseMessage");
            if (decodedJoin.dailyTime?.serverTime != daily.serverTime ||
                decodedJoin.dailyTime?.localReceivedTime != daily.localReceivedTime ||
                decodedJoin.seed != joinMsg.seed ||
                decodedJoin.gameMode != joinMsg.gameMode ||
                decodedJoin.isCustom != joinMsg.isCustom ||
                decodedJoin.ascension != joinMsg.ascension ||
                decodedJoin.modifiers == null ||
                !decodedJoin.modifiers.Select(m => m.Id).SequenceEqual(mods.Select(m => m.Id)))
            {
                throw new InvalidOperationException($"ClientLobbyJoinResponseMessage trailing field mismatch for playerCount={playerCount}.");
            }

            var beginMsg = new LobbyBeginRunMessage
            {
                playersInLobby = players,
                seed = $"M2BEGIN{playerCount}",
                modifiers = mods,
                act1 = "OVERGROWTH"
            };

            var beginWriter = new PacketWriter();
            beginMsg.Serialize(beginWriter);
            beginWriter.ZeroByteRemainder();
            byte[] beginBytes = new byte[beginWriter.BytePosition];
            Array.Copy(beginWriter.Buffer, beginBytes, beginBytes.Length);

            var beginReader = new PacketReader();
            beginReader.Reset(beginBytes);
            var decodedBegin = new LobbyBeginRunMessage();
            decodedBegin.Deserialize(beginReader);

            AssertSamePlayers(players, decodedBegin.playersInLobby, "LobbyBeginRunMessage");
            if (decodedBegin.seed != beginMsg.seed ||
                decodedBegin.act1 != beginMsg.act1 ||
                decodedBegin.modifiers == null ||
                !decodedBegin.modifiers.Select(m => m.Id).SequenceEqual(mods.Select(m => m.Id)))
            {
                throw new InvalidOperationException($"LobbyBeginRunMessage trailing field mismatch for playerCount={playerCount}.");
            }

            M0LiveDiagnostics.WriteLine($"M2.SelfTest.Case roundtrip players={playerCount} joinBytes={joinBytes.Length} beginBytes={beginBytes.Length} ok=true");
        }

        private static void AssertSamePlayers(
            List<StartRunLobbyPlayer> expected,
            List<StartRunLobbyPlayer>? actual,
            string context)
        {
            if (actual == null || actual.Count != expected.Count)
            {
                throw new InvalidOperationException($"{context}: expected {expected.Count} players, decoded {actual?.Count ?? -1}.");
            }

            for (int i = 0; i < expected.Count; i++)
            {
                StartRunLobbyPlayer e = expected[i];
                StartRunLobbyPlayer a = actual[i];
                if (a.id != e.id ||
                    a.slotId != e.slotId ||
                    a.character?.Id != e.character?.Id ||
                    a.maxStandardAscension != e.maxStandardAscension ||
                    a.maxBlitzAscension != e.maxBlitzAscension ||
                    a.isRotatingDread != e.isRotatingDread ||
                    a.isModded != e.isModded ||
                    a.isReady != e.isReady)
                {
                    throw new InvalidOperationException(
                        $"{context}: player[{i}] mismatch expected=(id={e.id},slot={e.slotId},char={e.character?.Id}) actual=(id={a.id},slot={a.slotId},char={a.character?.Id}).");
                }
            }
        }

        private static void VerifyHandshakeRejectsMismatchBeforeLobby()
        {
            PeerVersionInfo hostInfo = PeerVersionInfo.LocalDefault();

            byte[] BuildPeerHandshakeBytes(PeerVersionInfo remoteInfo, ulong targetPeerId)
            {
                // NetGameType.Host (type=2) emits WriteHandshakeMessage immediately upon BeginHandshakeFor.
                var senderHandler = new ProbeHandshakeHandler(NetGameType.Host);
                var senderManager = new HandshakeManager(senderHandler, remoteInfo, new PacketWriter());
                senderManager.BeginHandshakeFor(targetPeerId);
                return senderHandler.SentHandshakeBytes
                    ?? throw new InvalidOperationException("HandshakeManager did not emit handshake bytes.");
            }

            void AssertRejected(PeerVersionInfo remoteInfo, string caseLabel)
            {
                byte[] bytes = BuildPeerHandshakeBytes(remoteInfo, 1000UL);
                var hostHandler = new ProbeHandshakeHandler(NetGameType.Host);
                var hostManager = new HandshakeManager(hostHandler, hostInfo, new PacketWriter());

                var reader = new PacketReader();
                reader.Reset(bytes);
                hostManager.BeginHandshakeFor(1000UL);
                hostManager.HandshakeMessageReceived(1000UL, reader);

                if (hostHandler.Succeeded || hostHandler.FailedReason != NetError.ModMismatch)
                {
                    throw new InvalidOperationException(
                        $"Handshake case '{caseLabel}' expected ModMismatch failure without Succeeded, got succeeded={hostHandler.Succeeded} reason={hostHandler.FailedReason}.");
                }
            }

            PeerVersionInfo unmoddedClient = PeerVersionInfo.LocalDefault();
            unmoddedClient.gameplayAffectingMods = new List<string>();
            AssertRejected(unmoddedClient, "unmodded-client");

            PeerVersionInfo oldModClient = PeerVersionInfo.LocalDefault();
            oldModClient.gameplayAffectingMods = new List<string> { "BetterConnectionForSts-0.1.0-m0" };
            AssertRejected(oldModClient, "pre-m2-client");

            PeerVersionInfo prevM2Client = PeerVersionInfo.LocalDefault();
            prevM2Client.gameplayAffectingMods = new List<string> { "BetterConnectionForSts-0.2.0-m2" };
            AssertRejected(prevM2Client, "prev-m2-build-client");

            PeerVersionInfo m2ReleaseClient = PeerVersionInfo.LocalDefault();
            m2ReleaseClient.gameplayAffectingMods = new List<string> { "BetterConnectionForSts-0.2.1-m2" };
            AssertRejected(m2ReleaseClient, "m2-release-client");

            PeerVersionInfo m3Client = PeerVersionInfo.LocalDefault();
            m3Client.gameplayAffectingMods = new List<string> { "BetterConnectionForSts-0.3.0-m3" };
            AssertRejected(m3Client, "m3-client");

            PeerVersionInfo preSeatTicketM4Client = PeerVersionInfo.LocalDefault();
            preSeatTicketM4Client.gameplayAffectingMods = new List<string> { "BetterConnectionForSts-0.4.2-m4" };
            AssertRejected(preSeatTicketM4Client, "pre-seat-ticket-m4-client");

            PeerVersionInfo matchingClient = PeerVersionInfo.LocalDefault();
            byte[] matchBytes = BuildPeerHandshakeBytes(matchingClient, 1001UL);
            var matchHandler = new ProbeHandshakeHandler(NetGameType.Host);
            var matchManager = new HandshakeManager(matchHandler, hostInfo, new PacketWriter());
            var matchReader = new PacketReader();
            matchReader.Reset(matchBytes);
            matchManager.BeginHandshakeFor(1001UL);
            matchManager.HandshakeMessageReceived(1001UL, matchReader);
            if (!matchHandler.Succeeded || matchHandler.FailedReason != null)
            {
                throw new InvalidOperationException(
                    $"Handshake matching client failed unexpectedly: succeeded={matchHandler.Succeeded} reason={matchHandler.FailedReason}.");
            }

            M0LiveDiagnostics.WriteLine("M2.SelfTest.Case handshake_mismatch=ok");
        }

        private static void VerifyGlassOrbPassiveFieldAndWireRoundTrip()
        {
            FieldInfo passiveField = AccessTools.Field(typeof(GlassOrb), "_passiveVal")
                ?? throw new InvalidOperationException("GlassOrb._passiveVal field not found.");
            OrbModel orb = ModelDb.Orb<GlassOrb>().ToMutable();
            if (passiveField.GetValue(orb) is not decimal initial || initial != 4m)
            {
                throw new InvalidOperationException($"Expected initial GlassOrb _passiveVal=4, got {passiveField.GetValue(orb)}.");
            }

            passiveField.SetValue(orb, 3m);
            if (passiveField.GetValue(orb) is not decimal mutated || mutated != 3m)
            {
                throw new InvalidOperationException($"Expected mutated GlassOrb _passiveVal=3, got {passiveField.GetValue(orb)}.");
            }

            var sync = new M0RejoinSyncPayload
            {
                PlayerOrbQueues = new Dictionary<ulong, M0OrbQueueDto>
                {
                    [2000UL] = new M0OrbQueueDto
                    {
                        Capacity = 3,
                        Orbs = new List<M0OrbDto>
                        {
                            new M0OrbDto
                            {
                                ModelId = orb.Id.ToString(),
                                GlassPassiveVal = (decimal?)passiveField.GetValue(orb)
                            }
                        }
                    }
                }
            };

            string json = JsonSerializer.Serialize(sync);
            M0RejoinSyncPayload roundTripped = JsonSerializer.Deserialize<M0RejoinSyncPayload>(json)
                ?? throw new InvalidOperationException("Failed to deserialize M0RejoinSyncPayload.");
            M0OrbDto restoredDto = roundTripped.PlayerOrbQueues[2000UL].Orbs[0];
            if (restoredDto.GlassPassiveVal != 3m)
            {
                throw new InvalidOperationException($"GlassPassiveVal wire round-trip mismatch: {restoredDto.GlassPassiveVal}.");
            }

            OrbModel hydrated = ModelDb.GetById<OrbModel>(ModelId.Deserialize(restoredDto.ModelId)).ToMutable();
            passiveField.SetValue(hydrated, restoredDto.GlassPassiveVal!.Value);
            if (passiveField.GetValue(hydrated) is not decimal restoredVal || restoredVal != 3m)
            {
                throw new InvalidOperationException($"Expected hydrated GlassOrb _passiveVal=3, got {passiveField.GetValue(hydrated)}.");
            }

            M0LiveDiagnostics.WriteLine("M2.SelfTest.Case glass_orb_passive=ok");
        }

        private sealed class ProbeHandshakeHandler : IHandshakeHandler
        {
            public ProbeHandshakeHandler(NetGameType type) => Type = type;

            public NetGameType Type { get; }
            public bool Succeeded { get; private set; }
            public NetError? FailedReason { get; private set; }
            public byte[]? SentHandshakeBytes { get; private set; }

            public void SendHandshakeMessage(ulong netId, PacketWriter writer)
            {
                writer.ZeroByteRemainder();
                byte[] copy = new byte[writer.BytePosition];
                Array.Copy(writer.Buffer, copy, copy.Length);
                SentHandshakeBytes = copy;
            }

            public void HandshakeFailed(ulong netId, NetErrorInfo info)
            {
                FailedReason = info.GetReason();
            }

            public void HandshakeSucceeded(ulong netId, PeerVersionInfo remoteInfo)
            {
                Succeeded = true;
            }
        }
    }
}
