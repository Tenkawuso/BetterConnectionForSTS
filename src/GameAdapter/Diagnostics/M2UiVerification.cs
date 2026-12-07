using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using BetterConnection.Party;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Nodes.GodotExtensions;
using MegaCrit.Sts2.Core.Nodes.Multiplayer;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Nodes.Screens.CharacterSelect;
using MegaCrit.Sts2.Core.Nodes.Screens.TreasureRoomRelic;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;

namespace BetterConnection.GameAdapter.Diagnostics;

/// <summary>
/// Runtime diagnostics and live-scene verification helpers for M2-B2 5-8 player UI layouts and targeting.
/// </summary>
internal static class M2UiVerification
{
    private static readonly FieldInfo CharacterContainersField =
        AccessTools.Field(typeof(NRestSiteRoom), "_characterContainers");

    private static readonly FieldInfo TreasureRelicCollectionField =
        AccessTools.Field(typeof(NTreasureRoom), "_relicCollection");

    private static readonly FieldInfo RelicHoldersInUseField =
        AccessTools.Field(typeof(NTreasureRoomRelicCollection), "_holdersInUse");

    private static readonly FieldInfo RelicHolderLayoutsField =
        AccessTools.Field(typeof(NTreasureRoomRelicCollection), "_holderLayouts");

    private static readonly FieldInfo RelicHandsField =
        AccessTools.Field(typeof(NTreasureRoomRelicCollection), "_hands");

    private static readonly FieldInfo HandCollectionHandsField =
        AccessTools.Field(typeof(NHandImageCollection), "_hands");

    private static readonly FieldInfo CombatCreatureNodesField =
        AccessTools.Field(typeof(NCombatRoom), "_creatureNodes");

    private static readonly FieldInfo StateContainerNodesField =
        AccessTools.Field(typeof(NMultiplayerPlayerStateContainer), "_nodes");

    private static readonly FieldInfo LobbyContainerNodeField =
        AccessTools.Field(typeof(NRemoteLobbyPlayerContainer), "_container");

    private static readonly FieldInfo TargetValidTypeField =
        AccessTools.Field(typeof(NTargetManager), "_validTargetsType");

    private static readonly FieldInfo CurrentRelicsField =
        AccessTools.Field(typeof(TreasureRoomRelicSynchronizer), "_currentRelics");

    public static void DumpCurrentUiState()
    {
        if (NRun.Instance?.GlobalUi?.MultiplayerPlayerContainer is { } sidebar)
        {
            var nodes = StateContainerNodesField?.GetValue(sidebar) as List<NMultiplayerPlayerState>;
            float bottomY = nodes is { Count: > 0 }
                ? nodes.Max(n => n.GlobalPosition.Y + n.Size.Y * sidebar.Scale.Y)
                : 0f;
            float vpH = sidebar.GetViewportRect().Size.Y;
            M0LiveDiagnostics.WriteLine(
                $"B2.Sidebar nodes={nodes?.Count ?? 0} scale=({sidebar.Scale.X:F3},{sidebar.Scale.Y:F3}) bottomY={bottomY:F1} viewportH={vpH:F1}");
        }

        if (NGame.Instance?.GetTree()?.Root is { } root)
        {
            var lobbyContainers = FindNodesOfType<NRemoteLobbyPlayerContainer>(root);
            foreach (var lc in lobbyContainers)
            {
                if (LobbyContainerNodeField?.GetValue(lc) is Control inner)
                {
                    M0LiveDiagnostics.WriteLine(
                        $"B2.LobbyContainer children={inner.GetChildCount()} scale=({inner.Scale.X:F3},{inner.Scale.Y:F3})");
                }
            }
        }

        if (NCombatRoom.Instance is { } combat)
        {
            var nodes = CombatCreatureNodesField?.GetValue(combat) as List<NCreature>;
            var allies = nodes?.Where(n => n.Entity.IsPlayer).ToList() ?? new List<NCreature>();
            bool canReachLastSeat = false;
            bool allowTargetLastAlly = false;
            int totalPlayers = RunManager.Instance?.DebugOnlyGetState()?.Players.Count ?? 0;

            if (allies.Count > 0)
            {
                canReachLastSeat = IsReachableViaFocusNeighbors(allies[0].Hitbox, allies[^1].Hitbox);
                NCreature lastRemote = allies.LastOrDefault(a => !MegaCrit.Sts2.Core.Context.LocalContext.IsMe(a.Entity)) ?? allies[^1];
                allowTargetLastAlly = CanTargetCreature(TargetType.AnyAlly, lastRemote.Entity);
            }

            M0LiveDiagnostics.WriteLine(
                $"B2.Combat allies={allies.Count}/{totalPlayers} reachLastSeat={canReachLastSeat} allowTargetAnyAlly={allowTargetLastAlly}");
        }

        if (NRestSiteRoom.Instance is { } restSite)
        {
            var containers = CharacterContainersField?.GetValue(restSite) as List<Control>;
            var players = RunManager.Instance?.DebugOnlyGetState()?.Players;
            bool allMapped = players != null && players.All(p => restSite.GetCharacterForPlayer(p) != null);
            M0LiveDiagnostics.WriteLine(
                $"B2.RestSite containers={containers?.Count ?? 0} chars={restSite.Characters.Count} allPlayersMapped={allMapped}");
        }

        if (RunManager.Instance?.DebugOnlyGetState()?.CurrentRoom is TreasureRoom &&
            NRun.Instance is { } runRoot &&
            FindNodesOfType<NTreasureRoom>(runRoot).FirstOrDefault() is { } treasure)
        {
            DumpTreasureNode(treasure, "B2.Treasure");
        }
    }

    public static void EnterDebugRoom(string roomName)
    {
        if (RunManager.Instance is not { } rm || rm.DebugOnlyGetState() is null)
        {
            M0LiveDiagnostics.WriteLine($"B2.EnterDebugRoomSkipped noRun room={roomName}");
            return;
        }

        RoomType rt;
        MapPointType pt;
        int row;
        if (roomName.Equals("RestSite", StringComparison.OrdinalIgnoreCase))
        {
            rt = RoomType.RestSite;
            pt = MapPointType.RestSite;
            row = 2;
        }
        else if (roomName.Equals("Treasure", StringComparison.OrdinalIgnoreCase))
        {
            rt = RoomType.Treasure;
            pt = MapPointType.Treasure;
            row = 3;
        }
        else
        {
            M0LiveDiagnostics.WriteLine($"B2.EnterDebugRoomSkipped unknown={roomName}");
            return;
        }

        var method = AccessTools.Method(typeof(RunManager), "EnterMapCoordDebug");
        var coord = new MapCoord { col = 0, row = row };
        var task = method.Invoke(rm, new object?[] { coord, rt, pt, null, false }) as System.Threading.Tasks.Task;
        if (task is not null)
        {
            TaskHelper.RunSafely(task);
        }

        M0LiveDiagnostics.WriteLine($"B2.EnterDebugRoomRequested room={roomName}");
    }

    public static void TestTreasureRelicLayoutCounts(int targetRelicCount)
    {
        if (RunManager.Instance is not { } rm ||
            rm.TreasureRoomRelicSynchronizer is not { } sync ||
            NRun.Instance is not { } runRoot ||
            FindNodesOfType<NTreasureRoom>(runRoot).FirstOrDefault() is not { } treasure ||
            TreasureRelicCollectionField?.GetValue(treasure) is not NTreasureRoomRelicCollection collection)
        {
            M0LiveDiagnostics.WriteLine($"B2.TreasureProbeSkipped count={targetRelicCount} notInTreasureRoom");
            return;
        }

        if (sync.CurrentRelics is null && rm.DebugOnlyGetState() is { } runState)
        {
            collection.Initialize(runState);
            sync.BeginRelicPicking();
            collection.Visible = true;
        }

        if (CurrentRelicsField?.GetValue(sync) is not List<RelicModel> current)
        {
            current = new List<RelicModel>();
            CurrentRelicsField?.SetValue(sync, current);
        }

        var pool = ModelDb.AllRelics.ToList();
        int idx = 0;
        while (current.Count < targetRelicCount && idx < pool.Count)
        {
            current.Add(pool[idx++].ToMutable());
        }

        if (current.Count > targetRelicCount)
        {
            current.RemoveRange(targetRelicCount, current.Count - targetRelicCount);
        }

        DisconnectRelicHolderSignals(collection);
        collection.InitializeRelics();
        DumpTreasureNode(treasure, $"B2.TreasureProbe({targetRelicCount})");
    }

    private static void DisconnectRelicHolderSignals(NTreasureRoomRelicCollection collection)
    {
        if (RelicHolderLayoutsField?.GetValue(collection) is not List<Control> layouts)
        {
            return;
        }

        foreach (Control layout in layouts)
        {
            foreach (NTreasureRoomRelicHolder holder in layout.GetChildren().OfType<NTreasureRoomRelicHolder>())
            {
                foreach (Godot.Collections.Dictionary conn in holder.GetSignalConnectionList(NClickableControl.SignalName.Released))
                {
                    if (conn.TryGetValue("callable", out Variant callableVar))
                    {
                        Callable callable = callableVar.AsCallable();
                        if (callable.Target == collection)
                        {
                            holder.Disconnect(NClickableControl.SignalName.Released, callable);
                        }
                    }
                }
            }
        }
    }

    public static void TestTreasureRoundTwoNavigation()
    {
        if (RunManager.Instance is not { } rm ||
            rm.TreasureRoomRelicSynchronizer is null ||
            NRun.Instance is not { } runRoot ||
            FindNodesOfType<NTreasureRoom>(runRoot).FirstOrDefault() is not { } treasure ||
            TreasureRelicCollectionField?.GetValue(treasure) is not NTreasureRoomRelicCollection collection)
        {
            M0LiveDiagnostics.WriteLine("B2.TreasureRound2NavSkipped notInTreasureRoom");
            return;
        }

        var refreshMethod = AccessTools.Method(typeof(NTreasureRoomRelicCollection), "RefreshNavigation");

        // Scenario A: 10-relic chest awards entire bottom row (indices 5..9), leaving top 5 holders at Round-1 positions.
        TestTreasureRelicLayoutCounts(10);
        var inUse = RelicHoldersInUseField?.GetValue(collection) as List<NTreasureRoomRelicHolder>;
        bool topRowOk = false;
        if (inUse is { Count: 10 })
        {
            inUse.RemoveRange(5, 5);
            for (int i = 0; i < inUse.Count; i++)
            {
                inUse[i].Index = i;
            }
            refreshMethod?.Invoke(collection, Array.Empty<object>());

            topRowOk = Enumerable.Range(0, 5).All(i =>
                inUse[i].FocusNeighborTop == inUse[i].GetPath() &&
                inUse[i].FocusNeighborBottom == inUse[i].GetPath() &&
                inUse[i].FocusNeighborRight == inUse[(i + 1) % 5].GetPath() &&
                inUse[i].FocusNeighborLeft == inUse[(i + 4) % 5].GetPath());
        }

        // Scenario B: Jagged 2-row survival from 10-relic chest: keep indices [0, 2, 4] (top) and [5, 7] (bottom).
        TestTreasureRelicLayoutCounts(10);
        inUse = RelicHoldersInUseField?.GetValue(collection) as List<NTreasureRoomRelicHolder>;
        bool jaggedOk = false;
        if (inUse is { Count: 10 })
        {
            foreach (int removeIdx in new[] { 9, 8, 6, 3, 1 })
            {
                inUse.RemoveAt(removeIdx);
            }
            for (int i = 0; i < inUse.Count; i++)
            {
                inUse[i].Index = i;
            }
            refreshMethod?.Invoke(collection, Array.Empty<object>());

            jaggedOk =
                inUse[0].FocusNeighborRight == inUse[1].GetPath() &&
                inUse[1].FocusNeighborRight == inUse[2].GetPath() &&
                inUse[2].FocusNeighborRight == inUse[0].GetPath() &&
                inUse[3].FocusNeighborRight == inUse[4].GetPath() &&
                inUse[4].FocusNeighborRight == inUse[3].GetPath() &&
                inUse[0].FocusNeighborBottom == inUse[3].GetPath() &&
                inUse[1].FocusNeighborBottom == inUse[4].GetPath() &&
                inUse[2].FocusNeighborBottom == inUse[4].GetPath() &&
                inUse[3].FocusNeighborTop == inUse[0].GetPath() &&
                inUse[4].FocusNeighborTop == inUse[1].GetPath();
        }

        TestTreasureRelicLayoutCounts(8);
        M0LiveDiagnostics.WriteLine($"B2.TreasureRound2Nav topRowOk={topRowOk} jaggedOk={jaggedOk} ok={topRowOk && jaggedOk}");
    }

    private static void DumpTreasureNode(NTreasureRoom treasure, string tag)
    {
        var collection = TreasureRelicCollectionField?.GetValue(treasure) as NTreasureRoomRelicCollection;
        var inUse = collection is null
            ? null
            : RelicHoldersInUseField?.GetValue(collection) as List<NTreasureRoomRelicHolder>;
        var handCol = collection is null
            ? null
            : RelicHandsField?.GetValue(collection) as NHandImageCollection;
        var hands = handCol is null
            ? null
            : HandCollectionHandsField?.GetValue(handCol) as List<NHandImage>;

        bool distinctPositions = inUse is { Count: > 0 } &&
            inUse.Select(h => (Math.Round(h.Position.X, 1), Math.Round(h.Position.Y, 1))).Distinct().Count() == inUse.Count;
        bool validNav = inUse is { Count: > 0 } &&
            inUse.All(h => !h.FocusNeighborLeft.IsEmpty && !h.FocusNeighborRight.IsEmpty && !h.FocusNeighborTop.IsEmpty && !h.FocusNeighborBottom.IsEmpty);
        bool handsDistinct = hands is { Count: > 0 } &&
            hands.Select(h => Math.Round(h.Rotation, 2)).Distinct().Count() >= Math.Min(hands.Count, 4);

        M0LiveDiagnostics.WriteLine(
            $"{tag} holders={inUse?.Count ?? 0} distinctPos={distinctPositions} validNav={validNav} hands={hands?.Count ?? 0} handsDistinct={handsDistinct}");
    }

    private static bool CanTargetCreature(TargetType targetType, Creature creature)
    {
        if (NTargetManager.Instance is not { } tm || TargetValidTypeField is null)
        {
            return false;
        }

        object? prev = TargetValidTypeField.GetValue(tm);
        try
        {
            TargetValidTypeField.SetValue(tm, targetType);
            var method = AccessTools.Method(typeof(NTargetManager), "AllowedToTargetCreature");
            return method?.Invoke(tm, new object[] { creature }) is bool allowed && allowed;
        }
        finally
        {
            if (prev is not null)
            {
                TargetValidTypeField.SetValue(tm, prev);
            }
        }
    }

    private static bool IsReachableViaFocusNeighbors(Control start, Control goal)
    {
        var visited = new HashSet<ulong>();
        var queue = new Queue<Control>();
        queue.Enqueue(start);
        visited.Add(start.GetInstanceId());

        while (queue.Count > 0)
        {
            var cur = queue.Dequeue();
            if (cur == goal)
            {
                return true;
            }

            foreach (NodePath path in new[]
                     {
                         cur.FocusNeighborLeft,
                         cur.FocusNeighborRight,
                         cur.FocusNeighborTop,
                         cur.FocusNeighborBottom
                     })
            {
                if (path is null || path.IsEmpty)
                {
                    continue;
                }

                if (cur.GetNodeOrNull<Control>(path) is { } next && visited.Add(next.GetInstanceId()))
                {
                    queue.Enqueue(next);
                }
            }
        }

        return false;
    }

    private static IEnumerable<T> FindNodesOfType<T>(Node root) where T : Node
    {
        if (root is T match)
        {
            yield return match;
        }

        foreach (Node child in root.GetChildren(false))
        {
            foreach (T nested in FindNodesOfType<T>(child))
            {
                yield return nested;
            }
        }
    }
}
