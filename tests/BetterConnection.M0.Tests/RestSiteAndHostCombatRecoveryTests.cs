using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Xunit;

namespace BetterConnection.M0.Tests
{
    public sealed class RestSiteAndHostCombatRecoveryTests
    {
        [Fact]
        public void Sts2Metadata_ContainsAllReflectionTargetsUsedByRestSiteAndHostCombatRecovery()
        {
            string sts2Dir = Environment.GetEnvironmentVariable("STS2_GAME_DIR")
                ?? @"D:\SteamLibrary\steamapps\common\Slay the Spire 2";
            string sts2Dll = Path.Combine(sts2Dir, "data_sts2_windows_x86_64", "sts2.dll");
            Assert.True(File.Exists(sts2Dll), $"Expected Steam sts2.dll at '{sts2Dll}'.");

            var (fieldsByType, methodsByType) = ReadTypeMembers(sts2Dll);

            var expectedFields = new (string Type, string Field)[]
            {
                ("MegaCrit.Sts2.Core.Multiplayer.Game.RestSiteSynchronizer", "_restSites"),
                ("MegaCrit.Sts2.Core.Multiplayer.Game.RestSiteSynchronizer+PlayerRestSite", "lastChosenOptionIndex"),
                ("MegaCrit.Sts2.Core.Multiplayer.Game.RestSiteSynchronizer+PlayerRestSite", "completionTaskSource"),
                ("MegaCrit.Sts2.Core.Multiplayer.Game.RestSiteSynchronizer+PlayerRestSite", "options"),
                ("MegaCrit.Sts2.Core.GameActions.Multiplayer.ActionQueueSet", "_actionQueues"),
                ("MegaCrit.Sts2.Core.GameActions.Multiplayer.ActionQueueSet+ActionQueue", "ownerId"),
                ("MegaCrit.Sts2.Core.GameActions.Multiplayer.ActionQueueSet+ActionQueue", "actions"),
                ("MegaCrit.Sts2.Core.GameActions.Multiplayer.ActionQueueSet+ActionQueue", "actionCancellingPlayCardActions"),
                ("MegaCrit.Sts2.Core.GameActions.Multiplayer.ActionQueueSet+ActionQueue", "isCancellingPlayerDrivenCombatActions"),
                ("MegaCrit.Sts2.Core.GameActions.Multiplayer.ActionQueueSet+ActionQueue", "isCancellingCombatActions"),
                ("MegaCrit.Sts2.Core.GameActions.Multiplayer.ActionQueueSet+ActionQueue", "isPaused"),
                ("MegaCrit.Sts2.Core.Nodes.Combat.NPlayerHand", "_currentCardPlay"),
                ("MegaCrit.Sts2.Core.Nodes.Combat.NPlayerHand", "_holdersAwaitingQueue"),
                ("MegaCrit.Sts2.Core.Nodes.Combat.NPlayerHand", "_selectionCompletionSource"),
                ("MegaCrit.Sts2.Core.Nodes.Screens.Map.NMapScreen", "_mapPointDictionary"),
            };

            foreach (var (type, field) in expectedFields)
            {
                Assert.True(fieldsByType.TryGetValue(type, out var fields), $"Missing type '{type}' in sts2.dll.");
                Assert.Contains(field, fields!);
            }

            var expectedMethods = new (string Type, string Method)[]
            {
                ("MegaCrit.Sts2.Core.Multiplayer.Game.RestSiteSynchronizer", "ChooseOption"),
                ("MegaCrit.Sts2.Core.Multiplayer.Game.RestSiteSynchronizer", "ChooseLocalOption"),
                ("MegaCrit.Sts2.Core.Multiplayer.Game.RestSiteSynchronizer", "OnPeerDisconnected"),
                ("MegaCrit.Sts2.Core.Nodes.Rooms.NRestSiteRoom", "ShowProceedButton"),
                ("MegaCrit.Sts2.Core.Nodes.Screens.Map.NMapScreen", "Open"),
                ("MegaCrit.Sts2.Core.Nodes.Screens.Map.NMapScreen", "SetTravelEnabled"),
                ("MegaCrit.Sts2.Core.Nodes.Screens.Map.NMapPoint", "get_IsTravelable"),
                ("MegaCrit.Sts2.Core.Nodes.Screens.CardSelection.NDeckUpgradeSelectScreen", "OnCardClicked"),
                ("MegaCrit.Sts2.Core.Nodes.Screens.CardSelection.NDeckUpgradeSelectScreen", "CloseSelection"),
                ("MegaCrit.Sts2.Core.Nodes.Screens.CardSelection.NDeckUpgradeSelectScreen", "ConfirmSelection"),
                ("MegaCrit.Sts2.Core.Combat.CombatManager", "Unpause"),
                ("MegaCrit.Sts2.Core.Combat.CombatManager", "OnEndedTurnLocally"),
                ("MegaCrit.Sts2.Core.Combat.CombatManager", "set_PlayerActionsDisabled"),
                ("MegaCrit.Sts2.Core.Nodes.Combat.NPlayerHand", "AreCardActionsAllowed"),
                ("MegaCrit.Sts2.Core.Nodes.Combat.NPlayerHand", "CanPlayCards"),
                ("MegaCrit.Sts2.Core.Nodes.Combat.NPlayerHand", "OnHolderPressed"),
                ("MegaCrit.Sts2.Core.Nodes.Combat.NPlayerHand", "ReturnHolderToHand"),
                ("MegaCrit.Sts2.Core.Nodes.Combat.NPlayerHand", "UpdateHandDisabledState"),
                ("MegaCrit.Sts2.Core.Nodes.Combat.NPlayerHand", "ForceRefreshCardIndices"),
                ("MegaCrit.Sts2.Core.GameActions.Multiplayer.ActionQueueSet", "EnqueueWithoutSynchronizing"),
            };

            foreach (var (type, method) in expectedMethods)
            {
                Assert.True(methodsByType.TryGetValue(type, out var methods), $"Missing type '{type}' in sts2.dll.");
                Assert.Contains(method, methods!);
            }
        }

        private static (Dictionary<string, HashSet<string>> Fields, Dictionary<string, HashSet<string>> Methods) ReadTypeMembers(string dllPath)
        {
            using var stream = File.OpenRead(dllPath);
            using var pe = new PEReader(stream);
            var md = pe.GetMetadataReader();

            var fields = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            var methods = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);

            foreach (var handle in md.TypeDefinitions)
            {
                var td = md.GetTypeDefinition(handle);
                string fullName = GetFullTypeName(md, td);

                var fSet = new HashSet<string>(StringComparer.Ordinal);
                foreach (var fh in td.GetFields())
                {
                    fSet.Add(md.GetString(md.GetFieldDefinition(fh).Name));
                }
                fields[fullName] = fSet;

                var mSet = new HashSet<string>(StringComparer.Ordinal);
                foreach (var mh in td.GetMethods())
                {
                    mSet.Add(md.GetString(md.GetMethodDefinition(mh).Name));
                }
                methods[fullName] = mSet;
            }

            return (fields, methods);
        }

        private static string GetFullTypeName(MetadataReader md, TypeDefinition td)
        {
            string name = md.GetString(td.Name);
            var decl = td.GetDeclaringType();
            if (!decl.IsNil)
                return GetFullTypeName(md, md.GetTypeDefinition(decl)) + "+" + name;
            string ns = md.GetString(td.Namespace);
            return string.IsNullOrEmpty(ns) ? name : $"{ns}.{name}";
        }
    }
}
