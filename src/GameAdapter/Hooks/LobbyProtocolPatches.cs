using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using BetterConnection.GameAdapter.Diagnostics;
using BetterConnection.Party;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Lobby;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Nodes.Debug.Multiplayer;
using MegaCrit.Sts2.Core.Nodes.Screens.Blitz;
using MegaCrit.Sts2.Core.Nodes.Screens.CharacterSelect;
using MegaCrit.Sts2.Core.Nodes.Screens.CustomRun;
using MegaCrit.Sts2.Core.Nodes.Screens.DailyRun;
using MegaCrit.Sts2.Core.Nodes.Screens.Dread;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Saves;

namespace BetterConnection.GameAdapter.Hooks
{
    /// <summary>
    /// Widens start-run lobby wire fields from 2-bit slotId / 3-bit player-list length
    /// to 3-bit slotId / 4-bit list length and removes hardcoded 4-player host caps.
    /// </summary>
    internal static class LobbyProtocolPatches
    {
        public static int GetConfiguredHostCapacity() => HostCapacitySettings.ConfiguredCapacity;

        public static int GetHostCapacityForSavedRun(SerializableRun? run) =>
            HostCapacitySettings.ResolveForSavedRun(run?.Players.Count ?? 0);

        [HarmonyPatch(typeof(StartRunLobbyPlayer), nameof(StartRunLobbyPlayer.Serialize))]
        private static class StartRunLobbyPlayerSerializePatch
        {
            private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions) =>
                ReplaceConstBeforeCall(
                    instructions,
                    OpCodes.Ldc_I4_2,
                    OpCodes.Ldc_I4_3,
                    typeof(PacketWriter),
                    nameof(PacketWriter.WriteInt),
                    expectedMatches: 1,
                    context: "StartRunLobbyPlayer.Serialize(slotId)");
        }

        [HarmonyPatch(typeof(StartRunLobbyPlayer), nameof(StartRunLobbyPlayer.Deserialize))]
        private static class StartRunLobbyPlayerDeserializePatch
        {
            private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions) =>
                ReplaceConstBeforeCall(
                    instructions,
                    OpCodes.Ldc_I4_2,
                    OpCodes.Ldc_I4_3,
                    typeof(PacketReader),
                    nameof(PacketReader.ReadInt),
                    expectedMatches: 1,
                    context: "StartRunLobbyPlayer.Deserialize(slotId)");
        }

        [HarmonyPatch(typeof(ClientLobbyJoinResponseMessage), nameof(ClientLobbyJoinResponseMessage.Serialize))]
        private static class JoinResponseSerializePatch
        {
            private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions) =>
                ReplaceConstBeforeCall(
                    instructions,
                    OpCodes.Ldc_I4_3,
                    OpCodes.Ldc_I4_4,
                    typeof(PacketWriter),
                    nameof(PacketWriter.WriteList),
                    expectedMatches: 1,
                    context: "ClientLobbyJoinResponseMessage.Serialize(playersInLobby)");
        }

        [HarmonyPatch(typeof(ClientLobbyJoinResponseMessage), nameof(ClientLobbyJoinResponseMessage.Deserialize))]
        private static class JoinResponseDeserializePatch
        {
            private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions) =>
                ReplaceConstBeforeCall(
                    instructions,
                    OpCodes.Ldc_I4_3,
                    OpCodes.Ldc_I4_4,
                    typeof(PacketReader),
                    nameof(PacketReader.ReadList),
                    expectedMatches: 1,
                    context: "ClientLobbyJoinResponseMessage.Deserialize(playersInLobby)");
        }

        [HarmonyPatch(typeof(LobbyBeginRunMessage), nameof(LobbyBeginRunMessage.Serialize))]
        private static class BeginRunSerializePatch
        {
            private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions) =>
                ReplaceConstBeforeCall(
                    instructions,
                    OpCodes.Ldc_I4_3,
                    OpCodes.Ldc_I4_4,
                    typeof(PacketWriter),
                    nameof(PacketWriter.WriteList),
                    expectedMatches: 1,
                    context: "LobbyBeginRunMessage.Serialize(playersInLobby)");
        }

        [HarmonyPatch(typeof(LobbyBeginRunMessage), nameof(LobbyBeginRunMessage.Deserialize))]
        private static class BeginRunDeserializePatch
        {
            private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions) =>
                ReplaceConstBeforeCall(
                    instructions,
                    OpCodes.Ldc_I4_3,
                    OpCodes.Ldc_I4_4,
                    typeof(PacketReader),
                    nameof(PacketReader.ReadList),
                    expectedMatches: 1,
                    context: "LobbyBeginRunMessage.Deserialize(playersInLobby)");
        }

        [HarmonyPatch]
        private static class HostSubmenuStartCapacityPatch
        {
            private static MethodBase TargetMethod() =>
                FindAsyncMoveNext(typeof(NMultiplayerHostSubmenu), "StartHostAsync");

            private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
            {
                var getter = AccessTools.Method(typeof(LobbyProtocolPatches), nameof(GetConfiguredHostCapacity));
                return ReplaceConst4BeforeCalls(
                    instructions,
                    () => new[] { new CodeInstruction(OpCodes.Call, getter) },
                    new HashSet<(Type, string)>
                    {
                        (typeof(NetHostGameService), nameof(NetHostGameService.StartSteamHost)),
                        (typeof(NetHostGameService), nameof(NetHostGameService.StartENetHost)),
                        (typeof(NCustomRunScreen), nameof(NCustomRunScreen.InitializeMultiplayerAsHost)),
                        (typeof(NCharacterSelectScreen), nameof(NCharacterSelectScreen.InitializeMultiplayerAsHost)),
                        (typeof(NBlitzScreen), nameof(NBlitzScreen.InitializeMultiplayerAsHost)),
                        (typeof(NDreadScreen), nameof(NDreadScreen.InitializeMultiplayerAsHost)),
                    },
                    expectedMatches: 6,
                    context: "NMultiplayerHostSubmenu.StartHostAsync");
            }
        }

        [HarmonyPatch]
        private static class SavedRunHostCapacityPatch
        {
            private static Type StateMachineType => FindStateMachineType(typeof(NMultiplayerSubmenu), "StartHostAsync");
            private static MethodBase TargetMethod() => AccessTools.Method(StateMachineType, "MoveNext");

            private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
            {
                var runField = AccessTools.Field(StateMachineType, "run")
                    ?? throw new InvalidOperationException("Missing run field on NMultiplayerSubmenu.StartHostAsync state machine.");
                var resolver = AccessTools.Method(typeof(LobbyProtocolPatches), nameof(GetHostCapacityForSavedRun));
                return ReplaceConst4BeforeCalls(
                    instructions,
                    () => new[]
                    {
                        new CodeInstruction(OpCodes.Ldarg_0),
                        new CodeInstruction(OpCodes.Ldfld, runField),
                        new CodeInstruction(OpCodes.Call, resolver)
                    },
                    new HashSet<(Type, string)>
                    {
                        (typeof(NetHostGameService), nameof(NetHostGameService.StartSteamHost)),
                        (typeof(NetHostGameService), nameof(NetHostGameService.StartENetHost)),
                    },
                    expectedMatches: 2,
                    context: "NMultiplayerSubmenu.StartHostAsync");
            }
        }

        [HarmonyPatch]
        private static class DailyRunHostCapacityPatch
        {
            private static MethodBase TargetMethod() =>
                FindAsyncMoveNext(typeof(NDailyRunScreen), "SetupLobbyForHostOrSingleplayer");

            private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
            {
                var getter = AccessTools.Method(typeof(LobbyProtocolPatches), nameof(GetConfiguredHostCapacity));
                return ReplaceConst4BeforeCalls(
                    instructions,
                    () => new[] { new CodeInstruction(OpCodes.Call, getter) },
                    new HashSet<(Type, string)>
                    {
                        (typeof(StartRunLobby), ".ctor"),
                    },
                    expectedMatches: 1,
                    context: "NDailyRunScreen.SetupLobbyForHostOrSingleplayer");
            }
        }

        [HarmonyPatch]
        private static class FastMpHostCapacityPatch
        {
            private static MethodBase TargetMethod() =>
                FindAsyncMoveNext(typeof(NMultiplayerTest), "StartHost");

            private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
            {
                var getter = AccessTools.Method(typeof(LobbyProtocolPatches), nameof(GetConfiguredHostCapacity));
                return ReplaceConst4BeforeCalls(
                    instructions,
                    () => new[] { new CodeInstruction(OpCodes.Call, getter) },
                    new HashSet<(Type, string)>
                    {
                        (typeof(NetHostGameService), nameof(NetHostGameService.StartSteamHost)),
                        (typeof(NetHostGameService), nameof(NetHostGameService.StartENetHost)),
                        (typeof(StartRunLobby), ".ctor"),
                    },
                    expectedMatches: 3,
                    context: "NMultiplayerTest.StartHost");
            }
        }

        private static Type FindStateMachineType(Type declaringType, string methodPrefix)
        {
            string marker = $"<{methodPrefix}>d__";
            foreach (Type nested in AccessTools.InnerTypes(declaringType))
            {
                if (nested.Name.StartsWith(marker, StringComparison.Ordinal))
                {
                    return nested;
                }
            }
            throw new InvalidOperationException($"Could not locate async state machine '{marker}*' on {declaringType.FullName}.");
        }

        private static MethodInfo FindAsyncMoveNext(Type declaringType, string methodPrefix) =>
            AccessTools.Method(FindStateMachineType(declaringType, methodPrefix), "MoveNext")
            ?? throw new InvalidOperationException($"Missing MoveNext on async state machine for {declaringType.FullName}.{methodPrefix}.");

        private static List<CodeInstruction> ReplaceConstBeforeCall(
            IEnumerable<CodeInstruction> instructions,
            OpCode expectedConst,
            OpCode replacementConst,
            Type targetDeclaringType,
            string targetMethodName,
            int expectedMatches,
            string context)
        {
            var list = new List<CodeInstruction>(instructions);
            int replaced = 0;
            for (int i = 0; i + 1 < list.Count; i++)
            {
                if (list[i].opcode == expectedConst &&
                    list[i + 1].operand is MethodInfo mi &&
                    mi.DeclaringType == targetDeclaringType &&
                    string.Equals(mi.Name, targetMethodName, StringComparison.Ordinal))
                {
                    list[i].opcode = replacementConst;
                    replaced++;
                }
            }

            if (replaced != expectedMatches)
            {
                throw new InvalidOperationException(
                    $"Expected {expectedMatches} const rewrite(s) in {context}, matched {replaced}.");
            }

            return list;
        }

        private static List<CodeInstruction> ReplaceConst4BeforeCalls(
            IEnumerable<CodeInstruction> instructions,
            Func<CodeInstruction[]> createReplacement,
            HashSet<(Type DeclaringType, string MethodName)> targetCalls,
            int expectedMatches,
            string context)
        {
            var source = new List<CodeInstruction>(instructions);
            var output = new List<CodeInstruction>(source.Count + 8);
            int replaced = 0;

            for (int i = 0; i < source.Count; i++)
            {
                CodeInstruction current = source[i];
                if (current.opcode == OpCodes.Ldc_I4_4 && i + 1 < source.Count &&
                    source[i + 1].operand is MethodBase target &&
                    target.DeclaringType != null &&
                    targetCalls.Contains((target.DeclaringType, target.Name)))
                {
                    CodeInstruction[] replacement = createReplacement();
                    replacement[0].labels.AddRange(current.labels);
                    replacement[0].blocks.AddRange(current.blocks);
                    output.AddRange(replacement);
                    replaced++;
                }
                else
                {
                    output.Add(current);
                }
            }

            if (replaced != expectedMatches)
            {
                throw new InvalidOperationException(
                    $"Expected {expectedMatches} capacity rewrite(s) in {context}, matched {replaced}.");
            }

            return output;
        }
    }
}
