using System;
using System.Reflection;
using BetterConnection.GameAdapter.Diagnostics;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.addons.mega_text;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Multiplayer;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Platform;
using MegaCrit.Sts2.Core.Runs;

namespace BetterConnection.GameAdapter.UI;

internal static class PeerLatencyDisplay
{
    internal const string Separator = " · ";
    internal const string Unavailable = "— ms";
    private const ulong SampleTimeoutMsec = 2000;
    private static readonly FieldInfo StartLobbyField = AccessTools.Field(typeof(NRemoteLobbyPlayerContainer), "_lobby");
    private static readonly FieldInfo LoadLobbyField = AccessTools.Field(typeof(NRemoteLoadLobbyPlayerContainer), "_lobby");

    private static INetGameService? FindLobbyService(Node node)
    {
        for (Node? parent = node.GetParent(); parent != null; parent = parent.GetParent())
        {
            if (parent is NRemoteLobbyPlayerContainer starting)
                return (StartLobbyField.GetValue(starting) as StartRunLobby)?.NetService;
            if (parent is NRemoteLoadLobbyPlayerContainer loading)
                return (LoadLobbyField.GetValue(loading) as LoadRunLobby)?.NetService;
        }
        return null;
    }

    private static void Attach(MegaLabel label, Func<INetGameService?> getService, Func<ulong> getPeerId)
    {
        var timer = new Timer { WaitTime = 1, Autostart = true, ProcessMode = Node.ProcessModeEnum.Always, IgnoreTimeScale = true };
        string? peerName = null;
        timer.Timeout += () =>
        {
            if (!label.IsVisibleInTree()) return;
            INetGameService? service = getService();
            if (service?.IsConnected != true)
            {
                if (peerName != null) UpdateLabel(peerName, Unavailable);
                return;
            }
            ulong peerId = getPeerId();
            if (peerId == service.NetId ||
                (service is not NetHostGameService && !(service is NetClientGameService client && client.HostNetId == peerId)))
                return;

            var stats = service.GetStatsForPeer(peerId);
            string latency = Unavailable;
            if (stats is { LastReceivedTime: { } received, RemoteIsLoading: false } &&
                Time.GetTicksMsec() - received <= SampleTimeoutMsec && float.IsFinite(stats.PingMsec))
            {
                latency = $"{Math.Max(0, Math.Round(stats.PingMsec))} ms";
            }
            peerName = PlatformUtil.GetPlayerNameRaw(service.Platform, peerId);
            UpdateLabel(peerName, latency);
        };
        label.AddChild(timer);

        void UpdateLabel(string name, string latency)
        {
            string text = name + Separator + latency;
            if (label.Text != text) label.SetTextAutoSize(text);
        }
    }

    internal static void VerifyRenderedLatency()
    {
        if (NGame.Instance?.RootSceneContainer.CurrentScene is not { } scene) return;
        int samples = 0;
        int unavailable = 0;
        int max = 0;
        foreach (Node node in scene.FindChildren("*", owned: false))
        {
            if (node is not (NRemoteLobbyPlayer or NMultiplayerPlayerState) || node is not Control row ||
                !row.IsVisibleInTree() || row.GetNodeOrNull<MegaLabel>("%NameplateLabel") is not { } label) continue;
            string text = label.Text;
            int separator = text.LastIndexOf(Separator, StringComparison.Ordinal);
            if (separator < 0 || !text.EndsWith(" ms", StringComparison.Ordinal)) continue;
            string suffix = text[(separator + Separator.Length)..];
            if (suffix == Unavailable) unavailable++;
            else if (int.TryParse(suffix.AsSpan(0, suffix.Length - 3), out int value))
            {
                samples++;
                max = Math.Max(max, value);
            }
        }
        string scope = scene is NMainMenu ? "lobby" : "run";
        M0LiveDiagnostics.WriteLine($"Latency.UI scope={scope} samples={samples} unavailable={unavailable} max={max}");
    }

    [HarmonyPatch(typeof(NRemoteLobbyPlayer), nameof(NRemoteLobbyPlayer._Ready))]
    private static class LobbyLatencyPatch
    {
        private static void Postfix(NRemoteLobbyPlayer __instance, bool ____isSingleplayer, MegaLabel ____nameplateLabel)
        {
            if (!____isSingleplayer)
                Attach(____nameplateLabel, () => FindLobbyService(__instance), () => __instance.PlayerId);
        }
    }

    [HarmonyPatch(typeof(NMultiplayerPlayerState), nameof(NMultiplayerPlayerState._Ready))]
    private static class RunLatencyPatch
    {
        private static void Postfix(NMultiplayerPlayerState __instance, MegaLabel ____nameplateLabel) =>
            Attach(____nameplateLabel, () => RunManager.Instance?.NetService, () => __instance.Player.NetId);
    }
}
