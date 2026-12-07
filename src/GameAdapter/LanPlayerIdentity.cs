using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json;
using BetterConnection.GameAdapter.Diagnostics;
using BetterConnection.GameAdapter.UI;
using BetterConnection.GameAdapter.Wire;
using HarmonyLib;
using MegaCrit.Sts2.addons.mega_text;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Transport;
using MegaCrit.Sts2.Core.Multiplayer.Transport.ENet;
using MegaCrit.Sts2.Core.Nodes.Multiplayer;
using MegaCrit.Sts2.Core.Platform;
using MegaCrit.Sts2.Core.Platform.Steam;
using MegaCrit.Sts2.Core.Runs;
using Steamworks;

namespace BetterConnection.GameAdapter;

internal static class LanPlayerIdentity
{
    public const int MaxNameLength = 32;
    private const int MaxRosterSize = 8;
    private static readonly string NamePath = Path.Combine(M0LiveDiagnostics.DataDirectory, "lan-display-name.txt");
    private static string? _customName;

    // Name messages use the same reliable channel as the native lobby messages that consume them.
    private static readonly int LobbyChannel = NetTransferMode.Reliable.ToChannelId();
    private static INetGameService? _service;
    private static Dictionary<ulong, string> _names = new();
    private static readonly Dictionary<ulong, string> PendingNames = new();

    public static string? GetSteamDisplayName()
    {
        if (!SteamInitializer.Initialized) return null;
        try
        {
            if (!SteamUser.GetSteamID().IsValid()) return null;
            string name = NormalizeName(SteamFriends.GetPersonaName());
            return name.Length > 0 && name != "[unknown]" ? name : null;
        }
        catch (Exception ex) when (ex is InvalidOperationException or DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }

    public static string GetCustomName()
    {
        if (_customName != null) return _customName;
        try
        {
            using var file = File.OpenText(NamePath);
            char[] buffer = new char[MaxNameLength * 4];
            _customName = NormalizeName(new string(buffer, 0, file.ReadBlock(buffer, 0, buffer.Length)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _customName = string.Empty;
        }
        return _customName;
    }

    public static bool SaveCustomName(string name)
    {
        name = NormalizeName(name);
        if (name == GetCustomName()) return true;
        try
        {
            Directory.CreateDirectory(M0LiveDiagnostics.DataDirectory);
            File.WriteAllText(NamePath + ".tmp", name);
            File.Move(NamePath + ".tmp", NamePath, overwrite: true);
            _customName = name;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public static void StartHost(NetHostGameService service)
    {
        Activate(service, LanLobbyMenu.Text("局域网房主", "LAN host"));
        service.ClientDisconnected += (id, _) =>
        {
            if (!ReferenceEquals(_service, service)) return;
            PendingNames.Remove(id);
            if (!ReferenceEquals(RunManager.Instance?.NetService, service)) _names.Remove(id);
        };
    }

    public static string? GetKnownName(NetHostGameService host, ulong playerId) =>
        ReferenceEquals(_service, host) && _names.TryGetValue(playerId, out var name) ? name : null;

    public static void SendLocalName(NetClientGameService service)
    {
        if (service.NetClient is not ENetClient || !service.IsConnected) return;
        if (!ReferenceEquals(_service, service)) Activate(service, LanLobbyMenu.Text("局域网玩家", "LAN player"));
        M0SidebandChannel.SendToHost(service, M0SidebandKind.LanPlayerName, _names[service.NetId], LobbyChannel);
    }

    private static void Activate(INetGameService service, string defaultName)
    {
        string name = GetSteamDisplayName() ?? GetCustomName();
        _service = service;
        PendingNames.Clear();
        _names = new Dictionary<ulong, string> { [service.NetId] = name.Length == 0 ? defaultName : name };
    }

    public static void ReceiveName(NetHostGameService host, ulong senderId, string json)
    {
        if (!ReferenceEquals(_service, host) || json.Length > 512 || !host.GetVersionInfoForPeer(senderId).HasValue ||
            senderId == host.NetId || PendingNames.ContainsKey(senderId)) return;
        try
        {
            string name = NormalizeName(M0SidebandChannel.DeserializePayload<string>(json));
            if (name.Length > 0) PendingNames.Add(senderId, name);
        }
        catch (JsonException) { }
    }

    public static void AdmitPeer(NetHostGameService host, ulong playerId)
    {
        if (!ReferenceEquals(_service, host) || !PendingNames.Remove(playerId, out string? name)) return;
        _names[playerId] = name;
        foreach (ulong id in _names.Keys)
        {
            if (id != host.NetId && host.GetVersionInfoForPeer(id).HasValue)
                M0SidebandChannel.SendToClient(host, id, M0SidebandKind.LanNameRoster, _names, LobbyChannel);
        }
    }

    public static void ReceiveRoster(NetClientGameService client, string json)
    {
        if (!ReferenceEquals(_service, client) || json.Length > 4096) return;
        try
        {
            var received = M0SidebandChannel.DeserializePayload<Dictionary<ulong, string>>(json);
            if (received == null || received.Count > MaxRosterSize) return;
            var names = new Dictionary<ulong, string> { [client.NetId] = _names[client.NetId] };
            foreach (var pair in received)
            {
                string name = NormalizeName(pair.Value);
                if (pair.Key != 0 && name.Length > 0) names.TryAdd(pair.Key, name);
            }
            _names = names;
        }
        catch (JsonException) { }
    }

    private static string NormalizeName(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        var name = new System.Text.StringBuilder();
        var elements = StringInfo.GetTextElementEnumerator(value.Trim());
        while (elements.MoveNext())
        {
            string element = elements.GetTextElement();
            if (element.Length > MaxNameLength - name.Length) break;
            if (element.IndexOfAny(['\r', '\n', '\t', '\u2028', '\u2029']) < 0 && !char.IsControl(element[0]))
                name.Append(element);
        }
        return name.ToString().Trim();
    }

    private static bool TryGetLanName(PlatformType platform, ulong playerId, out string? name)
    {
        name = null;
        return platform == PlatformType.None && _service?.IsConnected == true && _names.TryGetValue(playerId, out name);
    }

    [HarmonyPatch(typeof(PlatformUtil), nameof(PlatformUtil.GetPlayerNameRaw))]
    private static class LanPlayerNamePatch
    {
        private static bool Prefix(PlatformType __0, ulong __1, ref string __result)
        {
            if (!TryGetLanName(__0, __1, out string? name)) return true;
            __result = name!;
            return false;
        }
    }

    // A saved lobby creates nameplates for disconnected seats before their names arrive.
    [HarmonyPatch(typeof(NRemoteLobbyPlayer), "RefreshVisuals")]
    private static class RefreshLobbyNamePatch
    {
        private static void Postfix(PlatformType ____platform, ulong ____playerId, bool ____isSingleplayer,
            MegaLabel ____nameplateLabel)
        {
            if (!____isSingleplayer && TryGetLanName(____platform, ____playerId, out string? name) &&
                ____nameplateLabel.Text != name)
                ____nameplateLabel.SetTextAutoSize(name!);
        }
    }
}
