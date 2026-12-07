using System;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using BetterConnection.GameAdapter.Diagnostics;
using BetterConnection.GameAdapter.UI;
using BetterConnection.GameAdapter.Wire;
using BetterConnection.Transport;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Lobby;
using MegaCrit.Sts2.Core.Nodes.GodotExtensions;
using MegaCrit.Sts2.Core.Nodes.Screens.CharacterSelect;

namespace BetterConnection.GameAdapter;

internal sealed class LanSeatStartGate(StartRunLobby lobby, NCharacterSelectScreen screen)
{
    private readonly StartRunLobby _lobby = lobby;
    private readonly NCharacterSelectScreen _screen = screen;
    private sealed class Offer(M0SeatTicketPayload ticket)
    {
        public M0SeatTicketPayload Ticket { get; } = ticket;
        public bool Confirmed { get; set; }
    }

    private static readonly ConditionalWeakTable<NetHostGameService, LanSeatStartGate> Gates = new();
    private static readonly MethodInfo CheckReady =
        AccessTools.Method(typeof(StartRunLobby), "BeginRunForAllPlayersIfAllReady");
    private static readonly FieldInfo? ReadyAndWaitingField =
        AccessTools.Field(typeof(NCharacterSelectScreen), "_readyAndWaitingContainer");
    private static readonly FieldInfo? UnreadyButtonField =
        AccessTools.Field(typeof(NCharacterSelectScreen), "_unreadyButton");
    private static readonly FieldInfo? BackButtonField =
        AccessTools.Field(typeof(NCharacterSelectScreen), "_backButton");
    private static readonly FieldInfo? EmbarkButtonField =
        AccessTools.Field(typeof(NCharacterSelectScreen), "_embarkButton");
    private static readonly FieldInfo? CharButtonContainerField =
        AccessTools.Field(typeof(NCharacterSelectScreen), "_charButtonContainer");
    private static readonly FieldInfo? IsBeginningRunField =
        AccessTools.Field(typeof(StartRunLobby), "_isBeginningRun");

    private Offer[] _offers = [];
    private Label? _waitingLabel;
    private bool _waiting;
    private bool _retryScheduled;
    private int _waitEpoch;
    private bool _started;

    public static void Enable(NetHostGameService host, NCharacterSelectScreen screen)
    {
        var lobby = screen.Lobby;
        var gate = new LanSeatStartGate(lobby, screen);
        Gates.Add(host, gate);
        lobby.PlayerDisconnected += _ =>
        {
            gate._offers = [];
            gate.CancelWaiting();
        };
    }

    private bool IsActive(NetHostGameService host) =>
        !_started && host.IsConnected && GodotObject.IsInstanceValid(_screen) &&
        ReferenceEquals(_screen.Lobby, _lobby) && _screen.IsVisibleInTree();

    private bool Prepare(NetHostGameService host)
    {
        ulong[] guests = _lobby.Players.Select(player => player.id).Where(id => id != host.NetId).OrderBy(id => id).ToArray();
        if (!_offers.Select(offer => offer.Ticket.NetId).SequenceEqual(guests))
        {
            _offers = guests.Select((id, index) => new Offer(new M0SeatTicketPayload
            {
                NetId = id,
                SeatId = index + 1,
                ConnectionGeneration = 1,
                ReconnectToken = DualTransportSeatVerifier.IssueLanSeatToken().RawToken,
            })).ToArray();
        }

        if (_offers.All(offer => offer.Confirmed))
        {
            M0LiveCoordinator.EnsureHostSessionInitialized(host, guests,
                _offers.ToDictionary(offer => offer.Ticket.NetId, offer => offer.Ticket.ReconnectToken));
            _waiting = false;
            _retryScheduled = false;
            _waitEpoch++;
            _started = true;
            ClearWaitingLabel();
            M0LiveDiagnostics.WriteLine($"Host.LanSeatCredentialsConfirmed count={guests.Length}");
            return true;
        }

        _waiting = true;
        if (_waitingLabel == null)
        {
            _waitingLabel = new Label
            {
                Text = LanLobbyMenu.Text("正在等待队友保存重连凭据…", "Waiting for guests to save their reconnect credentials…"),
                AnchorRight = 1,
                AnchorTop = 1,
                AnchorBottom = 1,
                OffsetTop = -150,
                OffsetBottom = -110,
                HorizontalAlignment = HorizontalAlignment.Center,
                MouseFilter = Control.MouseFilterEnum.Ignore,
            };
            _screen.AddChild(_waitingLabel);
        }
        _waitingLabel.Show();
        if (_retryScheduled) return false;
        foreach (Offer offer in _offers.Where(offer => !offer.Confirmed))
            M0SidebandChannel.SendToClient(host, offer.Ticket.NetId, M0SidebandKind.StageSeatTicket, offer.Ticket);

        ScheduleRetry(host);
        return false;
    }

    private void ScheduleRetry(NetHostGameService host)
    {
        _retryScheduled = true;
        int epoch = _waitEpoch;
        _screen.GetTree().CreateTimer(1.0).Timeout += () =>
        {
            if (epoch != _waitEpoch) return;
            _retryScheduled = false;
            if (!IsActive(host) || !_waiting) return;
            if (GodotObject.IsInstanceValid(_waitingLabel)) _waitingLabel!.Hide();
            CheckReady.Invoke(_lobby, null);
            if (!IsActive(host) || !_waiting || _retryScheduled) return;
            if (_lobby.Players.Count > 1 && _lobby.Players.All(player => player.isReady))
            {
                if (GodotObject.IsInstanceValid(_waitingLabel)) _waitingLabel!.Show();
                ScheduleRetry(host);
            }
            else
            {
                CancelWaiting();
            }
        };
    }

    private void CancelWaiting()
    {
        _waiting = false;
        _retryScheduled = false;
        _waitEpoch++;
        if (GodotObject.IsInstanceValid(_waitingLabel)) _waitingLabel!.Hide();
    }

    private void ClearWaitingLabel()
    {
        if (GodotObject.IsInstanceValid(_waitingLabel)) _waitingLabel!.QueueFree();
        _waitingLabel = null;
    }

    internal static bool TryDriveLobbyUi(NCharacterSelectScreen screen, string[] command)
    {
        switch (command[1])
        {
            case "check_lobby_ui":
            {
                bool embark = EmbarkButtonField?.GetValue(screen) is NClickableControl e && e.IsEnabled;
                bool unready = UnreadyButtonField?.GetValue(screen) is NClickableControl u && u.IsEnabled;
                bool back = BackButtonField?.GetValue(screen) is NClickableControl b && b.IsEnabled;
                bool waitingContainer = ReadyAndWaitingField?.GetValue(screen) is Control w && w.Visible;
                var chars = (CharButtonContainerField?.GetValue(screen) as Node)?.GetChildren().OfType<NCharacterSelectButton>().ToArray() ?? [];
                int charsEnabled = chars.Count(c => c.IsEnabled);
                bool waitingLabel = screen.Lobby?.NetService is NetHostGameService host &&
                    Gates.TryGetValue(host, out var gate) && ReferenceEquals(gate._screen, screen) &&
                    GodotObject.IsInstanceValid(gate._waitingLabel) && gate._waitingLabel!.Visible;
                bool ready = screen.Lobby?.LocalPlayer.isReady == true;
                M0LiveDiagnostics.WriteLine(
                    $"M4.LobbyUiState embark={embark} unready={unready} back={back} waitingContainer={waitingContainer} waitingLabel={waitingLabel} charsEnabled={charsEnabled}/{chars.Length} ready={ready}");
                return true;
            }
            case "lobby_embark":
                ClickIfEnabled(EmbarkButtonField?.GetValue(screen) as NClickableControl, "embark");
                return true;
            case "lobby_unready":
                ClickIfEnabled(UnreadyButtonField?.GetValue(screen) as NClickableControl, "unready");
                return true;
            case "lobby_back":
                ClickIfEnabled(BackButtonField?.GetValue(screen) as NClickableControl, "back");
                return true;
            case "lobby_select" when command.Length >= 3:
            {
                var button = (CharButtonContainerField?.GetValue(screen) as Node)?.GetChildren()
                    .OfType<NCharacterSelectButton>()
                    .FirstOrDefault(c => string.Equals(c.Character?.Id.Entry, command[2], StringComparison.OrdinalIgnoreCase));
                ClickIfEnabled(button is { IsLocked: false } ? button : null, $"character:{command[2]}");
                return true;
            }
            default:
                return false;
        }

        static void ClickIfEnabled(NClickableControl? control, string name)
        {
            bool enabled = control != null && control.IsEnabled;
            if (enabled) control!.ForceClick();
            M0LiveDiagnostics.WriteLine($"M4.LobbyButtonClicked button={name} enabled={enabled}");
        }
    }

    public static void Confirm(NetHostGameService host, ulong senderId, string json)
    {
        if (!Gates.TryGetValue(host, out var gate) || !gate.IsActive(host) ||
            gate._offers.FirstOrDefault(offer => offer.Ticket.NetId == senderId) is not { Confirmed: false } pending) return;

        M0SeatClaimPayload? claim;
        try { claim = M0SidebandChannel.DeserializePayload<M0SeatClaimPayload>(json); }
        catch (JsonException) { return; }
        if (claim == null || claim.ClientNetId != senderId || claim.SeatId != pending.Ticket.SeatId ||
            claim.ReconnectToken != pending.Ticket.ReconnectToken) return;
        pending.Confirmed = true;
        if (gate._offers.All(offer => offer.Confirmed))
        {
            Callable.From(() =>
            {
                if (gate.IsActive(host)) CheckReady.Invoke(gate._lobby, null);
            }).CallDeferred();
        }
    }

    [HarmonyPatch(typeof(StartRunLobby), "BeginRunForAllPlayers")]
    private static class GateStartPatch
    {
        private static bool Prefix(StartRunLobby __instance) =>
            __instance.NetService is not NetHostGameService host || !Gates.TryGetValue(host, out var gate) ||
            (ReferenceEquals(gate._lobby, __instance) && gate.IsActive(host) && gate.Prepare(host));
    }

    [HarmonyPatch(typeof(StartRunLobby), "HandleLobbyBeginRunMessage")]
    private static class CommitSeatPatch
    {
        private static void Prefix(StartRunLobby __instance, LobbyBeginRunMessage message, ulong senderId)
        {
            if (__instance.NetService is NetClientGameService client && client.HostNetId == senderId &&
                message.playersInLobby?.Any(player => player.id == client.NetId) == true)
                M0LiveCoordinator.CommitStagedLanSeat(client);
        }
    }

    [HarmonyPatch(typeof(NCharacterSelectScreen), "OnEmbarkPressed")]
    private static class KeepUnreadyAvailableWhileWaitingPatch
    {
        private static void Postfix(NCharacterSelectScreen __instance)
        {
            if (__instance.Lobby is not { } lobby || !lobby.LocalPlayer.isReady ||
                (bool?)IsBeginningRunField?.GetValue(lobby) == true)
                return;

            bool shouldKeepUnready = lobby.NetService switch
            {
                NetHostGameService host => Gates.TryGetValue(host, out var gate) && gate.IsActive(host) && gate._waiting,
                NetClientGameService client => M0LiveCoordinator.CanUseClientConnection(client) &&
                    M0LiveCoordinator.IsFirstLanJoin(client),
                _ => false
            };
            if (!shouldKeepUnready) return;

            if (ReadyAndWaitingField?.GetValue(__instance) is Control waiting)
                waiting.Visible = true;
            if (UnreadyButtonField?.GetValue(__instance) is NClickableControl unready && !unready.IsEnabled)
                unready.Enable();
            M0LiveDiagnostics.WriteLine(lobby.NetService is NetHostGameService
                ? "Host.LanWaitingUnreadyEnabled"
                : "Client.LanWaitingUnreadyEnabled");
        }
    }

    [HarmonyPatch(typeof(NCharacterSelectScreen), nameof(NCharacterSelectScreen.OnSubmenuClosed))]
    private static class DisableUnreadyOnClosePatch
    {
        private static void Postfix(NCharacterSelectScreen __instance)
        {
            if (UnreadyButtonField?.GetValue(__instance) is NClickableControl unready && unready.IsEnabled)
                unready.Disable();
        }
    }

    [HarmonyPatch(typeof(StartRunLobby), nameof(StartRunLobby.SetReady))]
    private static class CancelGateOnUnreadyPatch
    {
        private static void Postfix(StartRunLobby __instance, bool ready)
        {
            if (ready || __instance.NetService is not NetHostGameService host ||
                !Gates.TryGetValue(host, out var gate) || !ReferenceEquals(gate._lobby, __instance) ||
                !gate._waiting)
                return;

            gate.CancelWaiting();
            M0LiveDiagnostics.WriteLine("Host.LanWaitingCancelled");
        }
    }

    [HarmonyPatch(typeof(StartRunLobby), "HandlePlayerReadyMessage")]
    private static class CancelGateOnGuestUnreadyPatch
    {
        private static void Postfix(StartRunLobby __instance, LobbyPlayerSetReadyMessage message)
        {
            if (message.ready || __instance.NetService is not NetHostGameService host ||
                !Gates.TryGetValue(host, out var gate) || !ReferenceEquals(gate._lobby, __instance) ||
                !gate._waiting || __instance.IsAboutToBeginGame())
                return;

            gate.CancelWaiting();
        }
    }

    [HarmonyPatch(typeof(StartRunLobby), nameof(StartRunLobby.CleanUp))]
    private static class CloseGatePatch
    {
        private static void Prefix(StartRunLobby __instance)
        {
            if (__instance.NetService is not NetHostGameService host || !Gates.TryGetValue(host, out var gate)) return;
            Gates.Remove(host);
            gate._started = true;
            gate.CancelWaiting();
            gate.ClearWaitingLabel();
            if (GodotObject.IsInstanceValid(gate._screen) && ReferenceEquals(gate._screen.Lobby, __instance) &&
                UnreadyButtonField?.GetValue(gate._screen) is NClickableControl unready && unready.IsEnabled)
            {
                unready.Disable();
            }
        }
    }
}
