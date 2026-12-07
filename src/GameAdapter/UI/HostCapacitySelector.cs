using BetterConnection.GameAdapter.Diagnostics;
using BetterConnection.Party;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;

namespace BetterConnection.GameAdapter.UI
{
    /// <summary>
    /// Adds a minimal host capacity toggle (4-8 players, default 4) to the multiplayer host menu.
    /// </summary>
    [HarmonyPatch(typeof(NMultiplayerHostSubmenu), nameof(NMultiplayerHostSubmenu._Ready))]
    internal static class HostCapacitySelector
    {
        private const string ButtonName = "BetterConnectionMaxPlayers";

        private static void Postfix(NMultiplayerHostSubmenu __instance)
        {
            if (__instance.GetNodeOrNull<Button>(ButtonName) != null)
            {
                return;
            }

            bool chinese = LocManager.Instance.CultureInfo.TwoLetterISOLanguageName == "zh";
            var button = new Button
            {
                Name = ButtonName,
                Position = new Vector2(48f, 42f),
                CustomMinimumSize = new Vector2(220f, 44f),
                TooltipText = chinese
                    ? "设置本次多人建房的最高人数上限（4 到 8 人，满 2 人即可开局）。"
                    : "Set maximum lobby capacity (4 to 8 players; 2+ can embark)."
            };

            void RefreshText()
            {
                int cap = HostCapacitySettings.ConfiguredCapacity;
                button.Text = chinese
                    ? $"人数上限：{cap} 人（点击切换）"
                    : $"Max Players: {cap} (Click)";
            }

            RefreshText();
            button.Pressed += () =>
            {
                int updated = HostCapacitySettings.CycleNextCapacity();
                RefreshText();
                M0LiveDiagnostics.WriteLine($"Host.CapacitySelected maxPlayers={updated} source=HostSubmenu");
            };

            __instance.AddChild(button);
        }
    }
}
