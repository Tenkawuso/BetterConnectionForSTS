using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using BetterConnection.GameAdapter.Diagnostics;
using BetterConnection.Party;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Runs;

namespace BetterConnection.GameAdapter.UI;

/// <summary>
/// Expands NRestSiteRoom character container slots from 4 to up to 8 players without altering &lt;= 4 player layout.
/// </summary>
[HarmonyPatch(typeof(NRestSiteRoom), nameof(NRestSiteRoom._Ready))]
internal static class RestSiteLayoutPatches
{
    private static readonly FieldInfo CharacterContainersField =
        AccessTools.Field(typeof(NRestSiteRoom), "_characterContainers");

    private static readonly FieldInfo RunStateField =
        AccessTools.Field(typeof(NRestSiteRoom), "_runState");

    private static readonly MethodInfo InjectExtraMethod =
        AccessTools.Method(typeof(RestSiteLayoutPatches), nameof(InjectExtraCharacterContainers));

    [HarmonyTranspiler]
    private static IEnumerable<CodeInstruction> TranspileReady(IEnumerable<CodeInstruction> instructions)
    {
        var codes = new List<CodeInstruction>(instructions);
        bool injected = false;

        for (int i = 0; i < codes.Count; i++)
        {
            yield return codes[i];

            if (!injected &&
                i >= 3 &&
                codes[i].opcode == OpCodes.Callvirt &&
                codes[i].operand is MethodInfo mi &&
                mi.Name == "Add" &&
                codes[i - 3].opcode == OpCodes.Ldstr &&
                codes[i - 3].operand is string nodePath &&
                nodePath == "BgContainer/Character_4")
            {
                yield return new CodeInstruction(OpCodes.Ldarg_0);
                yield return new CodeInstruction(OpCodes.Call, InjectExtraMethod);
                injected = true;
            }
        }

        if (!injected)
        {
            throw new InvalidOperationException(
                "Could not locate BgContainer/Character_4 registration in NRestSiteRoom._Ready.");
        }
    }

    [HarmonyPostfix]
    private static void PostfixReady(NRestSiteRoom __instance)
    {
        if (RunStateField.GetValue(__instance) is not IRunState runState)
        {
            return;
        }

        int playerCount = runState.Players.Count;
        if (!MultiPlayerLayoutPolicy.RequiresExpandedRestSiteLayout(playerCount))
        {
            return;
        }

        if (CharacterContainersField.GetValue(__instance) is List<Control> containers)
        {
            var chars = __instance.Characters;
            for (int i = MultiPlayerLayoutPolicy.VanillaStandardCap; i < containers.Count; i++)
            {
                if (i < chars.Count)
                {
                    // Align thought bubble anchors cleanly on scaled back-row seats.
                    chars[i].Scale = containers[i].Scale;
                    containers[i].Scale = Vector2.One;
                }
            }

            M0LiveDiagnostics.WriteLine(
                $"UI.RestSiteExpanded players={playerCount} containers={containers.Count} characters={chars.Count}");
        }
    }

    private static void InjectExtraCharacterContainers(NRestSiteRoom room)
    {
        if (RunStateField.GetValue(room) is not IRunState runState ||
            CharacterContainersField.GetValue(room) is not List<Control> containers)
        {
            return;
        }

        int totalPlayers = runState.Players.Count;
        if (!MultiPlayerLayoutPolicy.RequiresExpandedRestSiteLayout(totalPlayers) ||
            containers.Count >= totalPlayers ||
            containers.Count == 0)
        {
            return;
        }

        var vanillaPositions = new List<(float X, float Y)>(containers.Count);
        foreach (Control slot in containers)
        {
            vanillaPositions.Add((slot.Position.X, slot.Position.Y));
        }

        var extraSlots = MultiPlayerLayoutPolicy.ComputeRestSiteExtraSlots(vanillaPositions, totalPlayers);
        if (extraSlots.Count == 0)
        {
            return;
        }

        Control template = containers[0];
        Node parent = template.GetParent() ?? room.GetNode<Node>("BgContainer");
        int frontRowInsertIndex = template.GetIndex();

        foreach (var extra in extraSlots)
        {
            var container = new Control
            {
                Name = $"Character_{extra.SlotIndex + 1}",
                Position = new Vector2(extra.PositionX, extra.PositionY),
                Size = template.Size,
                CustomMinimumSize = template.CustomMinimumSize,
                MouseFilter = template.MouseFilter,
                Scale = new Vector2(extra.Scale, extra.Scale)
            };

            parent.AddChild(container);
            // Place back-row seats behind front-row Character_1..4 in Z-order.
            parent.MoveChild(container, Math.Max(0, frontRowInsertIndex));
            frontRowInsertIndex++;
            containers.Add(container);
        }
    }
}
