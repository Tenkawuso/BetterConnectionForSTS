using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using BetterConnection.GameAdapter.Diagnostics;
using BetterConnection.Party;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Nodes.Multiplayer;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Runs;

namespace BetterConnection.GameAdapter.UI;

/// <summary>
/// Scales sidebar player-state rows for 5-8 players so seat 8 never clips off screen, while preserving &lt;= 4p scale.
/// </summary>
[HarmonyPatch(typeof(NMultiplayerPlayerStateContainer))]
internal static class PlayerStateSidebarScalePatches
{
    private static readonly FieldInfo NodesField =
        AccessTools.Field(typeof(NMultiplayerPlayerStateContainer), "_nodes");

    [HarmonyPostfix]
    [HarmonyPatch(nameof(NMultiplayerPlayerStateContainer.Initialize))]
    private static void PostfixInitialize(NMultiplayerPlayerStateContainer __instance) =>
        ApplyCompactScale(__instance, log: true);

    [HarmonyPostfix]
    [HarmonyPatch("UpdatePosition")]
    private static void PostfixUpdatePosition(NMultiplayerPlayerStateContainer __instance) =>
        ApplyCompactScale(__instance, log: false);

    private static void ApplyCompactScale(NMultiplayerPlayerStateContainer container, bool log)
    {
        if (NodesField.GetValue(container) is not List<NMultiplayerPlayerState> nodes)
        {
            return;
        }

        if (nodes.Count <= MultiPlayerLayoutPolicy.VanillaStandardCap)
        {
            container.Scale = Vector2.One;
            return;
        }

        float viewportH = container.GetViewportRect().Size.Y;
        if (viewportH <= 0f)
        {
            viewportH = 1080f;
        }

        float topY = Math.Max(0f, container.Position.Y);
        float rowH = nodes[0].Size.Y > 10f ? nodes[0].Size.Y + 8f : 76f;
        float bottomReserve = Math.Max(150f, viewportH * 0.18f);
        float availableH = Math.Max(200f, viewportH - topY - bottomReserve);
        float scale = MultiPlayerLayoutPolicy.ComputeCompactListScale(nodes.Count, rowH, availableH);

        container.Scale = new Vector2(scale, scale);
        if (log)
        {
            M0LiveDiagnostics.WriteLine($"UI.PlayerStateSidebarScaled count={nodes.Count} scale={scale:F3}");
        }
    }
}

/// <summary>
/// Compacts NRemoteLobbyPlayerContainer tiles cleanly when &gt; 4 players share the lobby screen.
/// </summary>
[HarmonyPatch(typeof(NRemoteLobbyPlayerContainer))]
internal static class RemoteLobbyContainerLayoutPatches
{
    private static readonly FieldInfo ContainerField =
        AccessTools.Field(typeof(NRemoteLobbyPlayerContainer), "_container");

    private static readonly FieldInfo LobbyField =
        AccessTools.Field(typeof(NRemoteLobbyPlayerContainer), "_lobby");

    [HarmonyPostfix]
    [HarmonyPatch(nameof(NRemoteLobbyPlayerContainer.Initialize))]
    private static void PostfixInitialize(NRemoteLobbyPlayerContainer __instance) => ApplyScale(__instance);

    [HarmonyPostfix]
    [HarmonyPatch(nameof(NRemoteLobbyPlayerContainer.OnPlayerConnected))]
    private static void PostfixConnected(NRemoteLobbyPlayerContainer __instance) => ApplyScale(__instance);

    [HarmonyPostfix]
    [HarmonyPatch(nameof(NRemoteLobbyPlayerContainer.OnPlayerDisconnected))]
    private static void PostfixDisconnected(NRemoteLobbyPlayerContainer __instance) => ApplyScale(__instance);

    private static void ApplyScale(NRemoteLobbyPlayerContainer instance)
    {
        if (ContainerField.GetValue(instance) is not Control container)
        {
            return;
        }

        int playerCount = (LobbyField.GetValue(instance) as StartRunLobby)?.Players.Count ?? 0;
        if (playerCount <= MultiPlayerLayoutPolicy.VanillaStandardCap)
        {
            container.Scale = Vector2.One;
            return;
        }

        float scale = MultiPlayerLayoutPolicy.ComputeCompactListScale(
            playerCount,
            estimatedItemHeight: 74f,
            availableHeight: 340f,
            vanillaMaxCount: MultiPlayerLayoutPolicy.VanillaStandardCap,
            minScale: 0.54f);
        container.Scale = new Vector2(scale, scale);
    }
}

/// <summary>
/// Adds Up/Down vertical neighbor links on 5-8 player stacked combat ally rows while keeping vanilla Left/Right cyclic targeting.
/// </summary>
[HarmonyPatch(typeof(NCombatRoom), nameof(NCombatRoom.UpdateCreatureNavigation))]
internal static class CombatMultiRowNavigationPatch
{
    private static readonly FieldInfo CreatureNodesField =
        AccessTools.Field(typeof(NCombatRoom), "_creatureNodes");

    [HarmonyPostfix]
    private static void PostfixUpdateCreatureNavigation(NCombatRoom __instance)
    {
        int playerCount = RunManager.Instance?.DebugOnlyGetState()?.Players.Count ?? 0;
        if (playerCount <= MultiPlayerLayoutPolicy.VanillaStandardCap ||
            CreatureNodesField.GetValue(__instance) is not List<NCreature> nodes)
        {
            return;
        }

        List<NCreature> interactable = nodes.Where(n => n.IsInteractable).ToList();
        if (interactable.Count <= 4)
        {
            return;
        }

        foreach (NCreature current in interactable)
        {
            NCreature? above = FindVerticalNeighbor(current, interactable, above: true);
            if (above is not null)
            {
                current.Hitbox.FocusNeighborTop = above.Hitbox.GetPath();
            }

            NCreature? below = FindVerticalNeighbor(current, interactable, above: false);
            if (below is not null)
            {
                current.Hitbox.FocusNeighborBottom = below.Hitbox.GetPath();
            }
        }
    }

    private static NCreature? FindVerticalNeighbor(NCreature current, IReadOnlyList<NCreature> candidates, bool above)
    {
        Vector2 origin = current.GlobalPosition;
        NCreature? best = null;
        float bestScore = float.MaxValue;

        foreach (NCreature other in candidates)
        {
            if (ReferenceEquals(other, current) || other.Entity.Side != current.Entity.Side)
            {
                continue;
            }

            Vector2 pos = other.GlobalPosition;
            float dy = above ? (origin.Y - pos.Y) : (pos.Y - origin.Y);
            if (dy <= 24f)
            {
                continue;
            }

            float dx = Math.Abs(pos.X - origin.X);
            if (dx > 220f)
            {
                continue;
            }

            float score = dy + dx * 0.5f;
            if (score < bestScore)
            {
                bestScore = score;
                best = other;
            }
        }

        return best;
    }
}
