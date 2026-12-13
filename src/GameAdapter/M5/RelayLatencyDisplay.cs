#if BC_M5
using BetterConnection.GameAdapter.Diagnostics;
using BetterConnection.GameAdapter.UI;
using Godot;
using MegaCrit.Sts2.Core.Nodes;

namespace BetterConnection.GameAdapter.M5;

internal static class RelayLatencyDisplay
{
    private static Label? _label;
    private static PanelContainer? _panel;

    public static void Install(NGame game)
    {
        var layer = new CanvasLayer { Layer = 14, ProcessMode = Node.ProcessModeEnum.Always };
        var panel = new PanelContainer
        {
            AnchorLeft = 1, AnchorRight = 1, AnchorTop = 1, AnchorBottom = 1,
            OffsetLeft = -290, OffsetRight = -32, OffsetTop = -96, OffsetBottom = -60,
            MouseFilter = Control.MouseFilterEnum.Ignore, Visible = false,
        };
        var label = new Label
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        var timer = new Timer { WaitTime = 0.25, Autostart = true, IgnoreTimeScale = true };
        timer.Timeout += () =>
        {
            panel.Visible = M5LobbyRuntime.HasGuestRelay;
            if (!panel.Visible)
            {
                label.Text = string.Empty;
                return;
            }
            int? milliseconds = M5LobbyRuntime.GuestRelayMilliseconds;
            string value = milliseconds is { } ms ? $"{ms} ms" : "— ms";
            label.Text = LanLobbyMenu.Text($"中继延迟 {value}", $"Relay latency {value}");
        };
        game.AddChild(layer);
        layer.AddChild(panel);
        panel.AddChild(label);
        LanLobbyMenu.ApplyLobbyTheme(panel);
        layer.AddChild(timer);
        _label = label;
        _panel = panel;
    }

    internal static void LogTestState()
    {
        bool visible = GodotObject.IsInstanceValid(_panel) && _panel!.IsVisibleInTree();
        M0LiveDiagnostics.WriteLine($"M5.RelayLatency visible={visible} label={(visible ? _label!.Text : string.Empty)}");
    }
}
#endif
