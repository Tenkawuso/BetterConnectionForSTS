using System;
using BetterConnection.GameAdapter.Diagnostics;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;

namespace BetterConnection.GameAdapter.UI
{
    [HarmonyPatch(typeof(NMainMenu), nameof(NMainMenu._Ready))]
    internal static class RejoinMenuButton
    {
        private const string ButtonsPath = "MainMenuTextButtons";
        private const string ButtonName = "BetterConnectionRejoinLast";
        private const string StagedButtonName = "BetterConnectionRejoinStartingLanRun";
        private const string StagedForgetButtonName = "BetterConnectionForgetStartingLanRun";
        private const string StagedSelectorName = "BetterConnectionStartingLanRuns";

        private static void Postfix(NMainMenu __instance)
        {
            RecoveryBanner.ClearRunStatus();
            var buttons = __instance.GetNodeOrNull<Container>(ButtonsPath);
            if (buttons == null)
            {
                return;
            }
            M0LiveDiagnostics.WriteLine("M4.LanMenuAvailable");

            bool chinese = LocManager.Instance.CultureInfo.TwoLetterISOLanguageName == "zh";
            HostCheckpointReload.AddEntry(__instance, buttons, chinese);
            RefreshReconnectEntries(__instance);
        }

        internal static void RefreshReconnectEntries(NMainMenu menu)
        {
            if (menu.GetNodeOrNull<Container>(ButtonsPath) is not { } buttons) return;
            bool chinese = LocManager.Instance.CultureInfo.TwoLetterISOLanguageName == "zh";
            Remove(StagedButtonName);
            Remove(StagedForgetButtonName);
            Remove(StagedSelectorName);
            var staged = M0LiveCoordinator.LoadStagedLanBookmarks();
            if (staged.Length > 0)
            {
                OptionButton? selector = null;
                if (staged.Length > 1)
                {
                    selector = new OptionButton { Name = StagedSelectorName };
                    foreach (var seat in staged)
                        selector.AddItem($"{seat.HostIp}:{seat.HostPort} · {seat.UpdatedUtc.ToLocalTime():MM-dd HH:mm:ss}");
                    selector.Select(0);
                    buttons.AddChild(selector);
                    if (buttons.GetNodeOrNull<Control>("MultiplayerButton") is { } multiplayer)
                        buttons.MoveChild(selector, multiplayer.GetIndex() + 1);
                }
                var forget = new Button
                {
                    Name = StagedForgetButtonName,
                    Text = chinese ? "移除未开局房间" : "Forget starting LAN run",
                };
                forget.Pressed += () =>
                {
                    if (M0LiveCoordinator.ForgetStagedLanSeat(staged[selector?.Selected ?? 0].NetId))
                        RefreshReconnectEntries(menu);
                };
                buttons.AddChild(forget);
                if (buttons.GetNodeOrNull<Control>("MultiplayerButton") is { } mp)
                    buttons.MoveChild(forget, mp.GetIndex() + 1);
                AddButton(buttons, StagedButtonName, chinese ? "重返刚开局的局域网房间" : "Rejoin starting LAN run",
                    chinese, () => M0LiveCoordinator.TryRejoinStagedLanSeat(staged[selector?.Selected ?? 0].NetId));
                M0LiveDiagnostics.WriteLine($"Client.StagedLanRejoinButtonAvailable count={staged.Length}");
            }

            if (buttons.GetNodeOrNull<Button>(ButtonName) == null &&
                M0LiveCoordinator.TryLoadClientBookmark(0, out var bookmark) &&
                bookmark != null && M0LiveCoordinator.BuildInitializerFromBookmark(bookmark) != null)
            {
                AddButton(buttons, ButtonName, chinese ? "重返上一局" : "Rejoin last run", chinese,
                    () => M0LiveCoordinator.TryRejoinLast("MainMenuRejoinLast"));
                M0LiveDiagnostics.WriteLine("Client.RejoinButtonAvailable");
            }

            void Remove(string name)
            {
                if (buttons.GetNodeOrNull<Control>(name) is not { } entry) return;
                buttons.RemoveChild(entry);
                entry.QueueFree();
            }
        }

        private static void AddButton(Container buttons, string name, string title, bool chinese, Func<bool> join)
        {
            var rejoin = new Button { Name = name, Text = title };
            var timer = new Timer { WaitTime = 0.25 };
            timer.Timeout += () =>
            {
                if (M0LiveCoordinator.IsClientJoinInProgress)
                {
                    return;
                }

                timer.Stop();
                rejoin.Disabled = false;
                rejoin.Text = chinese ? "重试重连" : "Retry rejoin";
            };

            rejoin.Pressed += () =>
            {
                if (join() || M0LiveCoordinator.IsClientJoinInProgress)
                {
                    rejoin.Disabled = true;
                    rejoin.Text = chinese ? "正在重连…" : "Rejoining…";
                    timer.Start();
                }
                else
                {
                    rejoin.Text = chinese ? "重试重连" : "Retry rejoin";
                }
            };

            rejoin.AddChild(timer);
            buttons.AddChild(rejoin);
            var multiplayer = buttons.GetNodeOrNull<Control>("MultiplayerButton");
            if (multiplayer != null)
            {
                buttons.MoveChild(rejoin, multiplayer.GetIndex() + 1);
            }
        }

        internal static void TryPress(NMainMenu? menu, bool staged = false, int index = 0, bool forget = false)
        {
            string name = forget ? StagedForgetButtonName : (staged ? StagedButtonName : ButtonName);
            if ((staged || forget) && menu?.GetNodeOrNull<OptionButton>($"{ButtonsPath}/{StagedSelectorName}") is { } selector &&
                index >= 0 && index < selector.ItemCount) selector.Select(index);
            if (menu?.GetNodeOrNull<Button>($"{ButtonsPath}/{name}") is { Disabled: false } button &&
                button.IsVisibleInTree())
            {
                button.EmitSignal(BaseButton.SignalName.Pressed);
            }
        }
    }
}
