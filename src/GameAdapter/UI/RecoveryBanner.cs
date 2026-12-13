using System;
using BetterConnection.GameAdapter.Diagnostics;
using Godot;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Runs;

namespace BetterConnection.GameAdapter.UI;

internal static class RecoveryBanner
{
    internal enum Phase { Idle, Interrupted, Claiming, Synchronizing, Waiting, Resumed, Failed }

    private static Phase _phase;
    private static string[] _waitingPlayers = Array.Empty<string>();
    private static ulong _hideAt;
    private static string? _failure;
    private static INetGameService? _runOwner;
    private static PanelContainer? _panel;
    private static Label? _label;

    public static void Show(Phase phase, string[]? waiting = null, INetGameService? owner = null)
    {
        _phase = phase;
        _waitingPlayers = waiting ?? Array.Empty<string>();
        _hideAt = phase is Phase.Resumed or Phase.Failed ? Time.GetTicksMsec() + 6000 : 0;
        _failure = null;
        _runOwner = owner;
        if (phase == Phase.Idle && GodotObject.IsInstanceValid(_panel)) _panel!.Hide();
    }

    public static void ClearRunStatus()
    {
        if (_phase is Phase.Waiting or Phase.Resumed) Show(Phase.Idle);
    }

    public static void ShowRejected(INetGameService owner)
    {
        Show(Phase.Failed, owner: owner);
        _hideAt = 0;
        _failure = LanLobbyMenu.Text("房主无法核对你的恢复状态。请重返上一局，或由房主从检查点续局。",
            "The host could not verify your restored state. Rejoin again or have the host continue from a checkpoint.");
    }

    internal static void ShowRelayWaiting()
    {
        Show(Phase.Failed);
        _failure = LanLobbyMenu.Text("等待房主从原检查点重开。房主上线后可点「重返上一局」。",
            "Waiting for the host to open the original checkpoint. Rejoin when the host is online.");
    }

    internal static void ShowHostAuthorizationRequired()
    {
        Show(Phase.Failed);
        _failure = LanLobbyMenu.Text("续局发布未获授权。请更新大厅邀请和开房凭证后重新续局。",
            "Checkpoint publication denied. Update the lobby invitation and host ticket, then reopen the checkpoint.");
    }

    internal static void ShowRelayExpired(bool host)
    {
        Show(Phase.Failed);
        _failure = host
            ? LanLobbyMenu.Text("中继座位记录已失效，无法发布这次续局。", "The relay seat records are no longer valid for this checkpoint.")
            : LanLobbyMenu.Text("找不到有效的中继恢复记录，请与房主核对原对局。",
                "No valid relay recovery record was found. Check the original run with the host.");
    }

    public static void ShowFailure(NetError error)
    {
        Show(Phase.Failed);
        _failure = error switch
        {
            NetError.Timeout => LanLobbyMenu.Text("重连超时。请确认房主仍在线。", "Rejoin timed out. Check that the host is still online."),
            NetError.NotInSaveGame or NetError.InvalidJoin => LanLobbyMenu.Text("房间无法认领这个座位。请确认房主载入的是原来的存档。",
                "This room could not restore your seat. Check that the host opened the original save."),
            NetError.VersionMismatch or NetError.ModMismatch => LanLobbyMenu.Text("版本不匹配。请核对游戏和模组版本。",
                "Version mismatch. Check the game and mod versions on both computers."),
            NetError.RunInProgress => LanLobbyMenu.Text("当前阶段暂时无法同步，请稍后重试。",
                "This point in the run could not be synchronized. Retry in a moment."),
            _ => null,
        };
    }

    public static void Install(NGame game)
    {
        var layer = new CanvasLayer { Layer = 14, ProcessMode = Node.ProcessModeEnum.Always };
        var panel = new PanelContainer
        {
            AnchorLeft = 0.25f, AnchorRight = 0.75f, AnchorTop = 1, AnchorBottom = 1,
            OffsetTop = -112, OffsetBottom = -62,
            GrowVertical = Control.GrowDirection.Begin,
            MouseFilter = Control.MouseFilterEnum.Ignore,
            Visible = false,
        };
        _panel = panel;
        var label = new Label
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        _label = label;
        var timer = new Timer { WaitTime = 0.2, Autostart = true };
        timer.Timeout += () =>
        {
            if (_runOwner is { } owner && (!owner.IsConnected || !ReferenceEquals(owner, RunManager.Instance?.NetService)))
                Show(Phase.Idle);
            if (_hideAt != 0 && Time.GetTicksMsec() >= _hideAt) Show(Phase.Idle);
            string description = Description();
            panel.Visible = description.Length != 0;
            if (panel.Visible) label.Text = description;
        };
        game.AddChild(layer);
        layer.AddChild(panel);
        panel.AddChild(label);
        layer.AddChild(timer);
#if BC_M5
        if (M5.M5LobbyRuntime.Enabled) M5.RelayLatencyDisplay.Install(game);
#endif
    }

    internal static void LogTestState()
    {
        bool visible = GodotObject.IsInstanceValid(_panel) && _panel!.IsVisibleInTree();
        bool fits = visible && GodotObject.IsInstanceValid(_label) && _label!.Text == Description() &&
            _panel!.GetViewportRect().Encloses(_panel.GetGlobalRect()) &&
            _label.GetLineCount() == _label.GetVisibleLineCount();
        M0LiveDiagnostics.WriteLine($"M4.Banner phase={_phase} visible={visible} waiting={_waitingPlayers.Length} fits={fits}");
    }

    private static string Description()
    {
        string message = PhaseDescription();
#if BC_M5
        if (M5.M5LobbyRuntime.RetryingHostAuthorization)
        {
            string warning = LanLobbyMenu.Text("大厅授权失败，正在自动重试。请检查邀请和开房凭证。",
                "Lobby authorization failed. Retrying automatically. Check your invitation and host ticket.");
            return message.Length == 0 ? warning : message + "\n" + warning;
        }
#endif
        return message;
    }

    private static string PhaseDescription() => _phase switch
    {
        Phase.Interrupted => LanLobbyMenu.Text("连接中断，正在等待重试…", "Connection interrupted. Waiting to retry…"),
        Phase.Claiming => LanLobbyMenu.Text("正在重连并认领原座位…", "Reconnecting to your original seat…"),
        Phase.Synchronizing => LanLobbyMenu.Text("正在同步对局状态…", "Synchronizing the run…"),
        Phase.Waiting when _waitingPlayers.Length > 0 => LanLobbyMenu.Text(
            $"全队暂停，等待 {string.Join("、", _waitingPlayers)} 恢复",
            $"Run paused. Waiting for {string.Join(", ", _waitingPlayers)}."),
        Phase.Waiting => LanLobbyMenu.Text("全队暂停，等待房主确认恢复…", "Run paused. Waiting for host confirmation…"),
        Phase.Resumed => LanLobbyMenu.Text("房主已确认恢复，可以继续", "The host confirmed recovery. You can continue."),
        Phase.Failed => _failure ?? LanLobbyMenu.Text("恢复失败，可从主菜单重试。", "Recovery failed. Retry from the main menu."),
        _ => string.Empty,
    };
}
