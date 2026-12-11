#if BC_M5
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BetterConnection.GameAdapter.Diagnostics;
using BetterConnection.GameAdapter.UI;
using BetterConnection.M5Relay;
using Godot;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Nodes.Screens.CharacterSelect;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;

namespace BetterConnection.GameAdapter.M5;

internal static class M5LobbyMenu
{
    private static string Text(string zh, string en) => LanLobbyMenu.Text(zh, en);

    public static void Attach(MarginContainer margin, VBoxContainer lan, NMultiplayerSubmenu screen,
        Action<Uri, string, string, Action<string>> host,
        Func<ushort, Label, Button, Button, Action<NetClientGameService>, CancellationToken, Task<bool>> join)
    {
        var open = new Button { Name = "M5Open", Text = Text("房间列表", "Room directory") };
        lan.AddChild(open);
        var panel = new VBoxContainer { Name = "M5Fields", Visible = false };
        panel.AddThemeConstantOverride("separation", 12);
        margin.AddChild(panel);
        var api = new LineEdit { Name = "M5Service", Text = "http://127.0.0.1:25568", MaxLength = 260 };
        var roomName = new LineEdit { Name = "M5Name", Text = Text("双人房", "Two-player room"), MaxLength = 48 };
        var publishKey = new LineEdit { Name = "M5PublishKey", MaxLength = 64, Secret = true,
            PlaceholderText = Text("房主发布授权码", "Host publish key") };
        var list = new ItemList { Name = "M5Rooms", CustomMinimumSize = new Vector2(0, 142) };
        var status = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart };
        var refresh = new Button { Name = "M5Refresh", Text = Text("刷新房间", "Refresh rooms") };
        var enter = new Button { Name = "M5Join", Text = Text("加入选中房间", "Join selected room"), Disabled = true };
        var publish = new Button { Name = "M5Publish", Text = Text("建房并发布", "Host and publish") };
        var back = new Button { Name = "M5Back", Text = Text("返回局域网联机", "Back to local network") };
        foreach (Control item in new Control[]
                 {
                     new Label { Text = Text("房间目录", "Room directory") }, api, refresh, list, enter,
                     new HSeparator(), roomName, publishKey, publish, status, back
                 }) panel.AddChild(item);

        RoomListing[] rooms = [];
        Uri? fetchedFrom = null;
        CancellationTokenSource? request = null;
        bool busy = false;
        bool Active() => GodotObject.IsInstanceValid(panel) && panel.IsVisibleInTree();
        void Close()
        {
            request?.Cancel();
            panel.Hide();
            lan.Show();
        }
        void ClearRooms()
        {
            list.Clear();
            rooms = [];
            fetchedFrom = null;
            enter.Disabled = true;
        }
        void UpdateSelected()
        {
            int i = list.GetSelectedItems().FirstOrDefault(-1);
            enter.Disabled = busy || i < 0 || rooms[i].Players >= rooms[i].Capacity || !M5LobbyRuntime.IsCompatible(rooms[i]);
        }
        async Task Work(Func<Uri, CancellationToken, Task> operation)
        {
            if (busy || !Active()) return;
            using var current = new CancellationTokenSource();
            request = current;
            busy = true;
            refresh.Disabled = publish.Disabled = enter.Disabled = true;
            try { await operation(M5LobbyRuntime.ParseService(api.Text), current.Token); }
            catch (OperationCanceledException) when (current.IsCancellationRequested) { }
            catch (Exception ex)
            {
                if (Active() && !current.IsCancellationRequested) status.Text = Text("无法连接房间目录或中继，请核对地址、版本和房间状态。",
                    "Directory or relay unavailable. Check the address, version, and room status.");
                M0LiveDiagnostics.WriteLine($"M5.MenuRequestFailed type={ex.GetType().Name}");
            }
            finally
            {
                request = null;
                busy = false;
                if (GodotObject.IsInstanceValid(panel)) { refresh.Disabled = publish.Disabled = false; UpdateSelected(); }
            }
        }
        open.Pressed += () => { lan.Hide(); panel.Show(); refresh.EmitSignal(BaseButton.SignalName.Pressed); };
        back.Pressed += Close;
        screen.VisibilityChanged += () => { if (!screen.IsVisibleInTree()) Close(); };
        api.TextChanged += _ =>
        {
            request?.Cancel();
            ClearRooms();
            status.Text = "";
        };
        list.ItemSelected += _ => UpdateSelected();
        refresh.Pressed += () => _ = Work(async (service, token) =>
        {
            ClearRooms();
            RoomListing[] fetched = await M5LobbyRuntime.ListAsync(service, token);
            if (!Active() || token.IsCancellationRequested) return;
            rooms = fetched;
            fetchedFrom = service;
            foreach (var room in rooms)
            {
                bool compatible = M5LobbyRuntime.IsCompatible(room);
                list.AddItem($"{room.Name}  {room.Players}/{room.Capacity}" +
                    (compatible ? "" : Text(" · 版本不兼容", " · incompatible")));
            }
            status.Text = rooms.Length == 0 ? Text("暂无公开房间", "No listed rooms") : "";
            M0LiveDiagnostics.WriteLine($"M5.ListLoaded count={rooms.Length}");
        });
        enter.Pressed += () => _ = Work(async (service, token) =>
        {
            int selected = list.GetSelectedItems().FirstOrDefault(-1);
            if (selected < 0 || fetchedFrom != service) return;
            if (M0LiveCoordinator.IsClientJoinInProgress)
            {
                status.Text = Text("正在重连上一局，请稍后重试。", "Rejoining the previous run. Try again shortly.");
                return;
            }
            await M5LobbyRuntime.JoinListedRoomAsync(service, rooms[selected], (port, accepted) =>
                Active() && !token.IsCancellationRequested
                    ? join(port, status, publish, enter, accepted, token) : Task.FromResult(false), token);
        });
        publish.Pressed += () => _ = Work((service, _) =>
        {
            string name = roomName.Text.Trim();
            string key = publishKey.Text.Trim();
            if (name.Length == 0) status.Text = Text("请输入房间名称。", "Enter a room name.");
            else if (key.Length != 64 || !key.All(Uri.IsHexDigit))
                status.Text = Text("请输入服务端发给房主的发布授权码。", "Enter the publish key from your server operator.");
            else host(service, name, key, error => status.Text = error);
            return Task.CompletedTask;
        });
    }

    public static void AddHostControls(NCharacterSelectScreen lobby, NetHostGameService service, Uri directory, string name, string publishKey)
    {
        if (lobby.GetNodeOrNull<PanelContainer>("M5HostControls") is { } old)
        {
            lobby.RemoveChild(old);
            old.QueueFree();
        }
        var panel = new PanelContainer
        {
            Name = "M5HostControls", AnchorLeft = 1, AnchorRight = 1,
            OffsetLeft = -380, OffsetRight = -48, OffsetTop = 150
        };
        var rows = new VBoxContainer { Name = "Rows" };
        var status = new Label { Text = Text("正在准备中继…", "Preparing relay…"), AutowrapMode = TextServer.AutowrapMode.WordSmart };
        var withdraw = new Button { Name = "M5Withdraw", Text = Text("从列表撤下", "Unlist room") };
        rows.AddChild(status);
        rows.AddChild(withdraw);
        panel.AddChild(rows);
        lobby.AddChild(panel);
        LanLobbyMenu.ApplyLobbyTheme(panel);
        void RemoveControls()
        {
            if (lobby.IsVisibleInTree()) return;
            lobby.VisibilityChanged -= RemoveControls;
            panel.QueueFree();
        }
        lobby.VisibilityChanged += RemoveControls;
        M5LobbyRuntime.BeginHost(service, directory, name, publishKey, withdraw, status,
            () => GodotObject.IsInstanceValid(lobby) ? lobby.Lobby?.Players.Count ?? 1 : 1);
    }

    internal static void DriveTestMenu(NMainMenu menu, string[] args)
    {
        if (!M5LobbyRuntime.Enabled) return;
        if (args[1] == "m5_drop_bridge")
        {
            M5LobbyRuntime.StopHostBridgeForTest();
            return;
        }
        if (args[1] == "m5_withdraw" && menu.SubmenuStack.Peek() is NCharacterSelectScreen lobby)
        {
            Press(lobby.GetNodeOrNull<Button>("M5HostControls/Rows/M5Withdraw"));
            return;
        }
        var screen = menu.SubmenuStack.Peek() as NMultiplayerSubmenu ?? menu.OpenMultiplayerSubmenu();
        var margin = screen.GetNode("BetterConnectionLanMenu/MarginContainer");
        var fields = margin.GetNode("M5Fields");
        switch (args[1])
        {
            case "m5_open": Press(margin.GetNode<Button>("Fields/M5Open")); break;
            case "m5_service": if (args.Length == 3) fields.GetNode<LineEdit>("M5Service").Text = args[2]; break;
            case "m5_publish_key": if (args.Length == 3) fields.GetNode<LineEdit>("M5PublishKey").Text = args[2]; break;
            case "m5_port": if (args.Length == 3) margin.GetNode<LineEdit>("Fields/HostPort").Text = args[2]; break;
            case "m5_refresh": Press(fields.GetNode<Button>("M5Refresh")); break;
            case "m5_publish": Press(fields.GetNode<Button>("M5Publish")); break;
            case "m5_join":
                var list = fields.GetNode<ItemList>("M5Rooms");
                if (list.ItemCount == 0) return;
                list.Select(0);
                list.EmitSignal(ItemList.SignalName.ItemSelected, 0);
                Press(fields.GetNode<Button>("M5Join"));
                break;
        }

        static void Press(Button? button)
        {
            if (button is { Disabled: false }) button.EmitSignal(BaseButton.SignalName.Pressed);
        }
    }
}
#endif
