using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using BetterConnection.GameAdapter.Diagnostics;
using BetterConnection.Party;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes.Screens.TreasureRoomRelic;
using MegaCrit.Sts2.Core.Runs;

namespace BetterConnection.GameAdapter.UI;

/// <summary>
/// Dynamically generates 2-row relic grid layouts above the vanilla layout count (supporting 7-12+ relics)
/// and staggers player hands beyond seat 4 while leaving &lt;= 4-player chests untouched.
/// </summary>
[HarmonyPatch(typeof(NTreasureRoomRelicCollection))]
internal static class TreasureRoomLayoutPatches
{
    private static readonly FieldInfo HolderLayoutsField =
        AccessTools.Field(typeof(NTreasureRoomRelicCollection), "_holderLayouts");

    private static readonly FieldInfo HoldersInUseField =
        AccessTools.Field(typeof(NTreasureRoomRelicCollection), "_holdersInUse");

    private static readonly FieldInfo RelicContainerField =
        AccessTools.Field(typeof(NTreasureRoomRelicCollection), "_relicContainer");

    [HarmonyPrefix]
    [HarmonyPatch(nameof(NTreasureRoomRelicCollection.InitializeRelics))]
    private static void PrefixInitializeRelics(NTreasureRoomRelicCollection __instance)
    {
        IReadOnlyList<RelicModel>? relics = RunManager.Instance?.TreasureRoomRelicSynchronizer?.CurrentRelics;
        if (relics is null ||
            HolderLayoutsField.GetValue(__instance) is not List<Control> layouts ||
            RelicContainerField.GetValue(__instance) is not Control relicContainer)
        {
            return;
        }

        if (!MultiPlayerLayoutPolicy.RequiresExpandedTreasureGrid(relics.Count, layouts.Count))
        {
            return;
        }

        EnsureGridLayoutForCount(relicContainer, layouts, relics.Count);
    }

    [HarmonyPostfix]
    [HarmonyPatch(nameof(NTreasureRoomRelicCollection.InitializeRelics))]
    private static void PostfixInitializeRelics(NTreasureRoomRelicCollection __instance)
    {
        if (HoldersInUseField.GetValue(__instance) is List<NTreasureRoomRelicHolder> inUse &&
            inUse.Count > MultiPlayerLayoutPolicy.VanillaStandardCap)
        {
            M0LiveDiagnostics.WriteLine($"UI.TreasureRelicsExpanded holdersInUse={inUse.Count}");
        }
    }

    [HarmonyPostfix]
    [HarmonyPatch("RefreshNavigation")]
    private static void PostfixRefreshNavigation(NTreasureRoomRelicCollection __instance)
    {
        if (HoldersInUseField.GetValue(__instance) is not List<NTreasureRoomRelicHolder> inUse ||
            inUse.Count == 0)
        {
            return;
        }

        var layouts = HolderLayoutsField.GetValue(__instance) as List<Control>;
        bool expanded = inUse.Count > MultiPlayerLayoutPolicy.VanillaStandardCap ||
                        (inUse[0].GetParent() is Control parent &&
                         (parent.Name.ToString().StartsWith("ExpandedLayout_", StringComparison.Ordinal) ||
                          (layouts != null && layouts.IndexOf(parent) >= MultiPlayerLayoutPolicy.VanillaStandardCap)));
        if (!expanded)
        {
            return;
        }

        var positions = new List<(float X, float Y)>(inUse.Count);
        foreach (NTreasureRoomRelicHolder holder in inUse)
        {
            Vector2 center = holder.Position + holder.Size * (holder.Scale * 0.5f);
            positions.Add((center.X, center.Y));
        }

        var grid = MultiPlayerLayoutPolicy.ComputePositionBasedGridNeighbors(positions);
        for (int i = 0; i < grid.Count && i < inUse.Count; i++)
        {
            var slot = grid[i];
            NTreasureRoomRelicHolder holder = inUse[i];
            holder.FocusMode = Control.FocusModeEnum.All;
            holder.FocusNeighborLeft = inUse[slot.LeftIndex].GetPath();
            holder.FocusNeighborRight = inUse[slot.RightIndex].GetPath();
            holder.FocusNeighborTop = inUse[slot.UpIndex].GetPath();
            holder.FocusNeighborBottom = inUse[slot.DownIndex].GetPath();
        }
    }

    private static void EnsureGridLayoutForCount(Control relicContainer, List<Control> layouts, int relicCount)
    {
        int targetIndex = relicCount - 1;
        NTreasureRoomRelicHolder? templateHolder = layouts
            .SelectMany(l => l.GetChildren(false).OfType<NTreasureRoomRelicHolder>())
            .FirstOrDefault(h => h.Relic is null);
        if (templateHolder is null)
        {
            return;
        }

        Control? templateLayout = layouts.LastOrDefault() ?? templateHolder.GetParent() as Control;
        Vector2 holderSize = templateHolder.Size.X > 10f ? templateHolder.Size : new Vector2(140f, 140f);
        Vector2 gridCenter = ComputeReferenceCenter(layouts, relicContainer, holderSize);

        while (layouts.Count <= targetIndex)
        {
            var layout = new Control
            {
                Name = $"ExpandedLayout_{layouts.Count + 1}",
                Visible = false,
                MouseFilter = Control.MouseFilterEnum.Ignore
            };
            if (templateLayout is not null)
            {
                layout.AnchorLeft = templateLayout.AnchorLeft;
                layout.AnchorTop = templateLayout.AnchorTop;
                layout.AnchorRight = templateLayout.AnchorRight;
                layout.AnchorBottom = templateLayout.AnchorBottom;
                layout.OffsetLeft = templateLayout.OffsetLeft;
                layout.OffsetTop = templateLayout.OffsetTop;
                layout.OffsetRight = templateLayout.OffsetRight;
                layout.OffsetBottom = templateLayout.OffsetBottom;
                layout.Size = templateLayout.Size;
                layout.Position = templateLayout.Position;
            }

            relicContainer.AddChild(layout);
            layouts.Add(layout);
        }

        Control targetLayout = layouts[targetIndex];
        if (targetLayout.GetChildren(false).OfType<NTreasureRoomRelicHolder>().Count() == relicCount)
        {
            return;
        }

        foreach (Node child in targetLayout.GetChildren(false).ToArray())
        {
            targetLayout.RemoveChild(child);
            child.QueueFree();
        }

        var grid = MultiPlayerLayoutPolicy.ComputeTreasureRelicGrid(relicCount, holderSize.X, holderSize.Y);
        foreach (var slot in grid)
        {
            if (templateHolder.Duplicate() is not NTreasureRoomRelicHolder clone)
            {
                continue;
            }

            clone.Name = $"RelicHolder_{slot.Index + 1}";
            clone.Scale = new Vector2(slot.Scale, slot.Scale);
            Vector2 scaledHalf = holderSize * (slot.Scale * 0.5f);
            clone.Position = new Vector2(
                gridCenter.X + slot.CenterX - scaledHalf.X,
                gridCenter.Y + slot.CenterY - scaledHalf.Y);
            targetLayout.AddChild(clone);
        }
    }

    private static Vector2 ComputeReferenceCenter(
        IReadOnlyList<Control> layouts,
        Control relicContainer,
        Vector2 holderSize)
    {
        for (int i = layouts.Count - 1; i >= 0; i--)
        {
            var holders = layouts[i].GetChildren(false).OfType<NTreasureRoomRelicHolder>().ToList();
            if (holders.Count == 0)
            {
                continue;
            }

            Vector2 sum = Vector2.Zero;
            foreach (var h in holders)
            {
                Vector2 sz = h.Size.X > 10f ? h.Size : holderSize;
                sum += h.Position + sz * (h.Scale * 0.5f);
            }

            return sum / holders.Count;
        }

        return relicContainer.Size * 0.5f;
    }
}

/// <summary>
/// Staggers NHandImage angles/offsets for 5th-8th players in treasure rooms without touching seats 0..3 in &lt;= 4p runs.
/// </summary>
[HarmonyPatch(typeof(NHandImage), nameof(NHandImage._Ready))]
internal static class TreasureHandLayoutPatch
{
    private static readonly FieldInfo OriginalPositionField =
        AccessTools.Field(typeof(NHandImage), "_originalPosition");

    [HarmonyPostfix]
    private static void PostfixReady(NHandImage __instance)
    {
        int totalPlayers = RunManager.Instance?.DebugOnlyGetState()?.Players.Count ?? 0;
        var stagger = MultiPlayerLayoutPolicy.ComputeHandStagger(__instance.Index, totalPlayers);
        if (Math.Abs(stagger.AngleOffsetRadians) < 0.0001f &&
            Math.Abs(stagger.PositionOffsetX) < 0.01f &&
            Math.Abs(stagger.PositionOffsetY) < 0.01f)
        {
            return;
        }

        __instance.Rotation += stagger.AngleOffsetRadians;
        if (OriginalPositionField.GetValue(__instance) is Vector2 orig)
        {
            OriginalPositionField.SetValue(
                __instance,
                orig + new Vector2(stagger.PositionOffsetX, stagger.PositionOffsetY));
        }
    }
}

/// <summary>
/// Prevents duplicate NHandImage creation when a reconnecting peer's input state is re-created in UpdateHandVisibility.
/// </summary>
[HarmonyPatch(typeof(NHandImageCollection), "AddHand")]
internal static class TreasureHandCollectionDedupPatch
{
    [HarmonyPrefix]
    private static bool PrefixAddHand(NHandImageCollection __instance, ulong playerId) =>
        __instance.GetHand(playerId) is null;
}
