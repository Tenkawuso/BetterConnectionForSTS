using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BetterConnection.GameAdapter.Diagnostics;
using BetterConnection.Party;
using BetterConnection.Transport;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Connection;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.Multiplayer;
using MegaCrit.Sts2.Core.Nodes.Screens.CharacterSelect;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
#if BC_M5
using BetterConnection.GameAdapter.M5;
#endif

namespace BetterConnection.GameAdapter.UI;

[HarmonyPatch(typeof(NMultiplayerSubmenu), nameof(NMultiplayerSubmenu._Ready))]
internal static class LanLobbyMenu
{
    private const string PanelName = "BetterConnectionLanMenu";
    private static readonly System.Reflection.FieldInfo? MenuButtonLabel = AccessTools.Field(typeof(NMainMenuTextButton), "label");

    internal static string Text(string zh, string en) =>
        LocManager.Instance.CultureInfo.TwoLetterISOLanguageName == "zh" ? zh : en;

    private static void Postfix(NMultiplayerSubmenu __instance)
    {
        var panel = new PanelContainer
        {
            Name = PanelName,
            AnchorLeft = 1, AnchorRight = 1, AnchorTop = 0.5f, AnchorBottom = 0.5f,
            OffsetLeft = -550, OffsetRight = -70, OffsetTop = -245,
        };
        var fields = new VBoxContainer { Name = "Fields" };
        fields.AddThemeConstantOverride("separation", 12);
        var margin = new MarginContainer { Name = "MarginContainer" };
        foreach (string side in new[] { "left", "right", "top", "bottom" })
            margin.AddThemeConstantOverride("margin_" + side, 20);
        panel.AddChild(margin);
        margin.AddChild(fields);
        __instance.AddChild(panel);
        ApplyLobbyTheme(panel);

        var title = new Label { Text = Text("局域网联机", "Local network") };
        title.AddThemeFontSizeOverride("font_size", 28);
        fields.AddChild(title);

        var playerName = new LineEdit
        {
            Name = "PlayerName", MaxLength = LanPlayerIdentity.MaxNameLength,
            PlaceholderText = Text("输入自定义名称", "Enter a custom name"),
        };
        var playerNameLabel = new Label();
        var bind = new OptionButton { Name = "BindAddress" };
        var port = new LineEdit { Name = "HostPort", Text = LanEndpoint.DefaultPort.ToString(), MaxLength = 5 };
        var capacity = new Button { Name = "Capacity" };
        var create = new Button { Name = "Create", Text = Text("创建局域网房间", "Host LAN game") };
        var address = new LineEdit { Name = "Address", PlaceholderText = Text("局域网地址或穿透域名:外部端口", "LAN address or tunnel host:public port"), MaxLength = 260 };
        var join = new Button { Name = "Join", Text = Text("通过地址加入", "Join by address") };
        var status = new Label { Name = "Status", AutowrapMode = TextServer.AutowrapMode.WordSmart };
        fields.AddChild(playerNameLabel);
        fields.AddChild(playerName);
        fields.AddChild(new Label { Text = Text("监听地址", "Listen address") });
        fields.AddChild(bind);
        fields.AddChild(new Label { Text = Text("本地 UDP 端口", "Local UDP port") });
        fields.AddChild(port);
        fields.AddChild(capacity);
        fields.AddChild(create);
        fields.AddChild(new HSeparator());
        fields.AddChild(new Label { Text = Text("加入地址", "Join address") });
        fields.AddChild(address);
        fields.AddChild(join);
        fields.AddChild(status);

        void RefreshPlayerName()
        {
            string? steamName = LanPlayerIdentity.GetSteamDisplayName();
            playerNameLabel.Text = steamName != null ? Text("Steam 昵称", "Steam display name") : Text("局域网显示名称", "LAN display name");
            playerName.Editable = steamName == null;
            playerName.Text = steamName ?? LanPlayerIdentity.GetCustomName();
        }
        bool SavePlayerName()
        {
            if (!playerName.Editable || LanPlayerIdentity.SaveCustomName(playerName.Text)) return true;
            status.Text = Text("无法保存局域网显示名称，请重试。", "Could not save your LAN display name. Try again.");
            return false;
        }
        playerName.FocusExited += () => SavePlayerName();
        playerName.TextSubmitted += _ => SavePlayerName();

        void RefreshCapacity() => capacity.Text = Text($"人数上限：{HostCapacitySettings.ConfiguredCapacity}",
            $"Capacity: {HostCapacitySettings.ConfiguredCapacity}");
        void RefreshBindAddresses()
        {
            string selected = GetSelectedBindAddress(bind);
            bind.Clear();
            bind.AddItem(Text("本机（自动 · 所有 IPv4）", "This PC (automatic · all IPv4)"));
            bind.SetItemMetadata(0, LanEndpoint.AutomaticBindAddress);
            bind.Select(0);
            foreach (string ip in GetLocalIPv4Addresses())
            {
                bind.AddItem(ip == LanEndpoint.LoopbackAddress ? Text("127.0.0.1（仅本机）", "127.0.0.1 (loopback only)") : ip);
                int index = bind.ItemCount - 1;
                bind.SetItemMetadata(index, ip);
                if (ip == selected) bind.Select(index);
            }
        }
        RefreshPlayerName();
        RefreshCapacity();
        RefreshBindAddresses();
        __instance.VisibilityChanged += RefreshCapacity;
        __instance.VisibilityChanged += () =>
        {
            if (!__instance.Visible) return;
            RefreshPlayerName();
            RefreshBindAddresses();
        };
        capacity.Pressed += () => { HostCapacitySettings.CycleNextCapacity(); RefreshCapacity(); };
        if (M0LiveDiagnostics.TestControlsEnabled)
            M0LiveDiagnostics.WriteLine($"M4.LanMenuDefaults port={port.Text} automatic={GetSelectedBindAddress(bind) == LanEndpoint.AutomaticBindAddress}");

        create.Pressed += () =>
        {
            status.Text = string.Empty;
            if (!LanEndpoint.TryParsePort(port.Text, out ushort hostPort))
            {
                status.Text = Text("端口须为 1 至 65535。", "Enter a port from 1 to 65535.");
                return;
            }
            if (!LanEndpoint.TryResolveBindAddress(GetSelectedBindAddress(bind), GetLocalIPv4Addresses(), out string bindAddress))
            {
                status.Text = Text("这个地址已不在本机。请重新选择监听地址。", "This address is no longer on this PC. Select another listen address.");
                return;
            }
            if (GetMenu(__instance) is { } menu && SavePlayerName())
                StartHost(menu, hostPort, bindAddress, error => status.Text = error);
        };

        join.Pressed += () =>
        {
            status.Text = string.Empty;
            if (!LanEndpoint.TryParse(address.Text, out string host, out ushort joinPort))
            {
                status.Text = Text("请输入有效的房主地址，端口可写在冒号后。", "Enter a valid host address with an optional port after a colon.");
                return;
            }
            if (GetMenu(__instance) is { } menu && !M0LiveCoordinator.IsClientJoinInProgress && SavePlayerName())
                _ = TaskHelper.RunSafely(JoinAsync(menu, __instance, host, joinPort, status, create, join));
        };
        address.TextSubmitted += _ => { if (!join.Disabled) join.EmitSignal(BaseButton.SignalName.Pressed); };

#if BC_M5
        if (M5LobbyRuntime.Enabled)
        {
            M5LobbyMenu.Attach(margin, fields, __instance,
                (directory, room, publishKey, seats, report) =>
                {
                    if (GetMenu(__instance) is not { } menu || !SavePlayerName()) return;
                    if (!LanEndpoint.TryParsePort(port.Text, out ushort hostPort))
                    {
                        report(Text("请输入有效的本地 UDP 端口。", "Enter a valid local UDP port."));
                        return;
                    }
                    StartHost(menu, hostPort, LanEndpoint.LoopbackAddress, report,
                        (service, lobby) => M5LobbyMenu.AddHostControls(lobby, service, directory, room, publishKey, seats), seats);
                },
                (joinPort, guestId, statusLabel, openButton, joinButton, accepted, token) =>
                    GetMenu(__instance) is { } menu && SavePlayerName()
                        ? JoinAsync(menu, __instance, LanEndpoint.LoopbackAddress, joinPort, statusLabel,
                            openButton, joinButton, accepted, token, guestId)
                        : Task.FromResult(false));
        }
#endif

        if (AccessTools.Field(typeof(NMultiplayerSubmenu), "_hostButton").GetValue(__instance) is Control nativeHost)
        {
            nativeHost.FocusNeighborRight = nativeHost.GetPathTo(playerName.Editable ? playerName : bind);
            playerName.FocusNeighborLeft = playerName.GetPathTo(nativeHost);
            bind.FocusNeighborLeft = bind.GetPathTo(nativeHost);
            __instance.VisibilityChanged += () =>
            {
                if (!M0LiveDiagnostics.TestControlsEnabled || !__instance.Visible) return;
                Callable.From(() => M0LiveDiagnostics.WriteLine($"M4.LanMenuLayout panel={panel.GetGlobalRect()} nativeHost={nativeHost.GetGlobalRect()}")).CallDeferred();
            };
        }
    }

    private static NMainMenu? GetMenu(NMultiplayerSubmenu screen) =>
        NGame.Instance?.RootSceneContainer.CurrentScene is NMainMenu menu && menu.SubmenuStack.Peek() == screen ? menu : null;

    private static void StartHost(NMainMenu menu, ushort port, string bindAddress, Action<string> displayError,
        Action<NetHostGameService, NCharacterSelectScreen>? opened = null, int? lobbyCapacity = null)
    {
        if (M0LiveCoordinator.IsClientJoinInProgress)
        {
            displayError(Text("正在恢复对局，请稍候。", "Wait for the run to finish reconnecting."));
            M0LiveDiagnostics.WriteLine("M4.LanHostBlocked recoveryInProgress=True");
            return;
        }
        if (SaveManager.Instance.HasMultiplayerRunSave)
        {
            displayError(HostCheckpointReload.ExistingSaveDescription() + " " + Text("确认要开新局时，请先在多人菜单结束原对局。",
                "To start a new run, first abandon the old one in the multiplayer menu."));
            M0LiveDiagnostics.WriteLine("M4.LanHostBlocked unfinishedMultiplayerSave=True");
            return;
        }
        var service = new NetHostGameService(PeerVersionInfo.LocalDefault());
        int capacity = lobbyCapacity ?? HostCapacitySettings.ConfiguredCapacity;
        if (LanLobbyConnection.StartHost(service, port, bindAddress, capacity) is { } error)
        {
            displayError(Text($"无法监听 UDP {port}。请检查所选地址和端口占用。",
                $"Could not listen on UDP {port}. Check the selected address and whether the port is in use."));
            M0LiveDiagnostics.WriteLine($"M4.LanHostFailed port={port} reason={error.GetReason()}");
            return;
        }

        try
        {
            var lobby = menu.SubmenuStack.GetSubmenuType<NCharacterSelectScreen>();
            lobby.InitializeMultiplayerAsHost(service, capacity);
            LanSeatStartGate.Enable(service, lobby);
            menu.SubmenuStack.Push(lobby);
            M0LiveDiagnostics.UpdateRole("host");
            M0LiveCoordinator.BeginNewLanSession();
            M0LiveDiagnostics.WriteLine($"M4.LanHostOpened port={port} capacity={capacity}");
            opened?.Invoke(service, lobby);
        }
        catch (Exception ex)
        {
            service.Disconnect(NetError.InternalError, false);
            displayError(Text("无法打开局域网大厅，请重试。", "Could not open the LAN lobby. Try again."));
            M0LiveDiagnostics.WriteLine($"M4.LanHostFailed port={port} exception={ex.GetType().Name}");
        }
    }

    private static async Task<bool> JoinAsync(NMainMenu menu, NMultiplayerSubmenu screen, string host, ushort port,
        Label status, Button create, Button join, Action<NetClientGameService>? accepted = null,
        CancellationToken cancellation = default, ulong? guestId = null)
    {
        if (M0LiveCoordinator.IsClientJoinInProgress)
        {
            status.Text = Text("正在重连上一局，请稍后重试。", "Rejoining the previous run. Try again shortly.");
            return false;
        }
        create.Disabled = join.Disabled = true;
        status.Text = Text("正在连接…", "Connecting…");
        var initializer = LanLobbyConnection.CreateFirstJoin(host, port, guestId);
        var service = new NetClientGameService(PeerVersionInfo.LocalDefault());
        var flow = new JoinFlow(service, initializer);
        using var cancelNative = cancellation.Register(() => flow.CancelToken.Cancel());
        void CancelIfClosed()
        {
            if (!screen.IsVisibleInTree()) flow.CancelToken.Cancel();
        }
        screen.VisibilityChanged += CancelIfClosed;
        try
        {
            var result = await flow.Begin(screen.GetTree());
            if (cancellation.IsCancellationRequested)
            {
                if (service.IsConnected) service.Disconnect(NetError.CancelledJoin, false);
                return false;
            }
            if (GetMenu(screen) == null || result.gameMode != GameMode.Standard || result.isCustom ||
                result.joinResponse is not { } joinResponse)
            {
                service.Disconnect(NetError.InvalidJoin, false);
                if (IsInstanceValid(status))
                    status.Text = Text("此入口用于加入尚未开局的标准局。要返回原座位，请使用重返上一局。",
                        "Join a standard room before it starts. Use Rejoin last run to return to your seat.");
                return false;
            }

            var lobby = menu.SubmenuStack.GetSubmenuType<NCharacterSelectScreen>();
            lobby.InitializeMultiplayerAsClient(service, joinResponse);
            cancelNative.Dispose();
            accepted?.Invoke(service);
            screen.VisibilityChanged -= CancelIfClosed;
            menu.SubmenuStack.Push(lobby);
            M0LiveCoordinator.AcceptNewLanLobby(service, initializer);
            M0LiveDiagnostics.UpdateRole("client");
            status.Text = string.Empty;
            M0LiveDiagnostics.WriteLine($"M4.LanClientOpened port={port}");
            return true;
        }
        catch (ClientConnectionFailedException ex)
        {
            if (!cancellation.IsCancellationRequested && GetMenu(screen) != null)
            {
                status.Text = Text("连接失败。请核对地址、端口和两端的模组版本。",
                    "Connection failed. Check the address, port and mod version on both computers.");
                var popup = NErrorPopup.Create(ex.info);
                if (popup != null) NModalContainer.Instance?.Add(popup);
            }
            M0LiveDiagnostics.WriteLine($"M4.LanJoinFailed port={port} reason={ex.info.GetReason()}");
        }
        catch (Exception ex)
        {
            if (service.IsConnected) service.Disconnect(NetError.InternalError, false);
            if (!cancellation.IsCancellationRequested && IsInstanceValid(status))
                status.Text = Text("无法加入房间，请重试。", "Could not join the room. Try again.");
            M0LiveDiagnostics.WriteLine($"M4.LanJoinFailed port={port} exception={ex.GetType().Name}");
        }
        finally
        {
            if (IsInstanceValid(screen)) screen.VisibilityChanged -= CancelIfClosed;
            if (IsInstanceValid(join)) create.Disabled = join.Disabled = false;
        }
        return false;
    }

    internal static string[] GetLocalIPv4Addresses() =>
        IP.GetLocalAddresses().Where(value => !value.Contains(':') &&
            !value.StartsWith("127.", StringComparison.Ordinal) && LanEndpoint.TryParse(value, out _, out _))
            .Distinct().OrderBy(value => value.StartsWith("169.254.", StringComparison.Ordinal))
            .ThenBy(value => value, StringComparer.Ordinal).Append(LanEndpoint.LoopbackAddress).ToArray();

    private static string GetSelectedBindAddress(OptionButton bind) =>
        bind.Selected < 0 ? LanEndpoint.AutomaticBindAddress : bind.GetItemMetadata(bind.Selected).AsString();

    internal static void ApplyLobbyTheme(PanelContainer panel)
    {
        var theme = new Theme { DefaultFontSize = 22 };
        if (NGame.Instance?.RootSceneContainer.CurrentScene is NMainMenu menu &&
            menu.GetNodeOrNull<NMainMenuTextButton>("MainMenuTextButtons/MultiplayerButton") is { } nativeButton &&
            MenuButtonLabel?.GetValue(nativeButton) is Label nativeLabel)
        {
            theme.DefaultFont = nativeLabel.LabelSettings?.Font ?? nativeLabel.GetThemeFont("font");
        }

        var ivory = new Color("f2e3ba");
        theme.SetColor("font_color", "Label", ivory);
        theme.SetColor("font_color", "Button", ivory);
        theme.SetColor("font_color", "OptionButton", ivory);
        theme.SetColor("font_color", "LineEdit", ivory);
        theme.SetColor("font_placeholder_color", "LineEdit", new Color("c5b791"));
        var parchmentBorder = new StyleBoxFlat
        {
            BgColor = new Color(0.12f, 0.09f, 0.07f, 0.93f), BorderColor = new Color("9c7b42"),
        };
        parchmentBorder.SetBorderWidthAll(2);
        parchmentBorder.SetCornerRadiusAll(5);
        theme.SetStylebox("panel", "PanelContainer", parchmentBorder);
        panel.Theme = theme;
    }

    internal static void DriveTestMenu(string[] command)
    {
        if (command.Length < 2 || NGame.Instance?.RootSceneContainer.CurrentScene is not NMainMenu menu) return;
#if BC_M5
        if (command[1].StartsWith("m5_", StringComparison.Ordinal))
        {
            M5LobbyMenu.DriveTestMenu(menu, command);
            return;
        }
#endif
        if (command[1] == "dismiss")
        {
            NModalContainer.Instance?.Clear();
            return;
        }
        if (command[1] == "leave")
        {
            while (menu.SubmenuStack.SubmenusOpen) menu.SubmenuStack.Pop();
            M0LiveDiagnostics.WriteLine("M4.LeftLobbyToMenu");
            return;
        }
        if (command[1] == "check_name" && command.Length == 3)
        {
            bool found = menu.FindChildren("*", owned: false).OfType<NRemoteLobbyPlayer>()
                .Where(player => player.IsVisibleInTree())
                .Select(player => player.GetNode("%NameplateLabel").Get("text").AsString())
                .Any(text => text == command[2] || text.StartsWith(command[2] + PeerLatencyDisplay.Separator, StringComparison.Ordinal));
            M0LiveDiagnostics.WriteLine($"M4.LanNameplate found={found}");
            return;
        }
        if (menu.SubmenuStack.Peek() is NCharacterSelectScreen charSelect &&
            LanSeatStartGate.TryDriveLobbyUi(charSelect, command))
        {
            return;
        }
        NMultiplayerSubmenu screen = menu.SubmenuStack.Peek() as NMultiplayerSubmenu ?? menu.OpenMultiplayerSubmenu();
        if (command.Length < 3) return;
        var fields = screen.GetNode<Control>($"{PanelName}/MarginContainer/Fields");
        if (command[1] == "name")
        {
            var name = fields.GetNode<LineEdit>("PlayerName");
            name.Text = string.Join(' ', command.Skip(2));
            name.EmitSignal(LineEdit.SignalName.TextSubmitted, name.Text);
        }
        if (command[1] == "host")
        {
            fields.GetNode<LineEdit>("HostPort").Text = command[2];
            if (command.Length > 3 && int.TryParse(command[3], out int capacity) && capacity is >= 4 and <= 8)
            {
                var cycle = fields.GetNode<Button>("Capacity");
                while (HostCapacitySettings.ConfiguredCapacity != capacity)
                    cycle.EmitSignal(BaseButton.SignalName.Pressed);
            }
            if (command.Length > 4)
            {
                var bind = fields.GetNode<OptionButton>("BindAddress");
                int index = Enumerable.Range(0, bind.ItemCount).First(i => bind.GetItemMetadata(i).AsString() == command[4]);
                bind.Select(index);
            }
            fields.GetNode<Button>("Create").EmitSignal(BaseButton.SignalName.Pressed);
        }
        if (command[1] is "join" or "join_with_retry_pending")
        {
            if (command[1] == "join_with_retry_pending") M0LiveCoordinator.OnClientLocalDisconnected(NetError.Timeout);
            fields.GetNode<LineEdit>("Address").Text = command[2];
            fields.GetNode<Button>("Join").EmitSignal(BaseButton.SignalName.Pressed);
        }
    }

    private static bool IsInstanceValid(GodotObject obj) => GodotObject.IsInstanceValid(obj);
}
