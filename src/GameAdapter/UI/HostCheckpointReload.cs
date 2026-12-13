using System;
using System.IO;
using System.Linq;
using BetterConnection.GameAdapter.Diagnostics;
using BetterConnection.Party;
using BetterConnection.Session;
using BetterConnection.Transport;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Multiplayer.Transport.ENet;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Screens.CharacterSelect;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Saves.Managers;

namespace BetterConnection.GameAdapter.UI
{
    internal static class HostCheckpointReload
    {
        private static SerializableRun? _selectedRun;
        private static HostSessionCheckpoint? _selectedCheckpoint;
        private sealed record ResumeCandidate(HostSessionCheckpoint Checkpoint, SerializableRun Run, bool UsedBackup);
        private static readonly System.Reflection.FieldInfo RunSaveManagerField = AccessTools.Field(typeof(SaveManager), "_runSaveManager");
        private static readonly System.Reflection.FieldInfo SaveStoreField = AccessTools.Field(typeof(RunSaveManager), "_saveStore");
        private static readonly System.Reflection.MethodInfo NativeSavePath = AccessTools.PropertyGetter(typeof(RunSaveManager), "CurrentMultiplayerRunSavePath");

        private static SerializableRun? ReadCurrentRun()
        {
            if (RunSaveManagerField.GetValue(SaveManager.Instance) is not RunSaveManager manager ||
                SaveStoreField.GetValue(manager) is not ISaveStore store || NativeSavePath.Invoke(manager, null) is not string path)
                return null;

            return Read(path) ?? Read(path + ".backup");

            SerializableRun? Read(string candidate)
            {
                try
                {
                    if (!store.FileExists(candidate) || store.ReadFile(candidate) is not { Length: > 0 } json) return null;
                    var result = SaveManager.FromJson<SerializableRun>(json);
                    return result.Success && result.SaveData is { SerializableRng: not null, Players.Count: > 0 } run
                        ? run : null;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
            }
        }

        private static ResumeCandidate? LoadCandidate(SerializableRun? current)
        {
            if (current == null) return null;
            return Match(backup: false) ?? Match(backup: true);

            ResumeCandidate? Match(bool backup)
            {
                if (M0LiveCoordinator.LoadHostRoomCheckpoint(backup) is not { } checkpoint || !IsLanCheckpoint(checkpoint) ||
                    string.IsNullOrEmpty(checkpoint.SerializedRunJson)) return null;

                var decoded = SaveManager.FromJson<SerializableRun>(checkpoint.SerializedRunJson);
                if (!decoded.Success || decoded.SaveData is not { SerializableRng: not null, Players.Count: > 0 } run ||
                    !MatchesRun(run, checkpoint) ||
                    current.StartTime != run.StartTime || current.PlatformType != run.PlatformType ||
                    !string.Equals(current.SerializableRng.Seed, run.SerializableRng.Seed, StringComparison.Ordinal) ||
                    !PlayerIds(current).SequenceEqual(PlayerIds(run))) return null;

                return new ResumeCandidate(checkpoint, run, backup);
            }
        }

        internal static string ExistingSaveDescription()
        {
            var current = ReadCurrentRun();
            if (LoadCandidate(current) != null)
                return LanLobbyMenu.Text("已有未完成的局域网对局。请从主菜单选择「从检查点重新开房」。",
                    "An unfinished LAN run exists. Choose Host from checkpoint in the main menu.");
            if (current?.PlatformType == MegaCrit.Sts2.Core.Platform.PlatformType.Steam)
                return LanLobbyMenu.Text("已有未完成的 Steam 对局。请在原版多人菜单继续。",
                    "An unfinished Steam run exists. Choose Continue in the multiplayer menu.");
            if (current == null)
            {
                M0LiveDiagnostics.WriteLine("M4.ResumeUnavailable reason=nativeUnreadable");
                return LanLobbyMenu.Text("无法读取多人存档或备份。请核对原存档和游戏档位，暂勿结束对局。",
                    "Cannot read the multiplayer save or backup. Check the original profile and saves before abandoning the run.");
            }
#if BC_M5
            if (M5.M5LobbyRuntime.Enabled && M5.M5LobbyRuntime.LastGuestWithRoute() is { } guest)
            {
                bool inRoster = PlayerIds(current).Contains(guest);
                M0LiveDiagnostics.WriteLine($"M4.ResumeUnavailable reason=noMatchingHostCheckpoint lastGuestInRoster={inRoster}");
                return inRoster
                    ? LanLobbyMenu.Text("此存档包含上次的客机席位。本机没有匹配的房主检查点。请等原房主重开，再选「重返上一局」。",
                        "This save includes your last guest seat. No matching host checkpoint here. Wait for the original host to reopen, then rejoin.")
                    : LanLobbyMenu.Text("此存档不含上次的客机席位。请核对游戏档位。要回上次的房间，请等原房主重开，再选「重返上一局」。",
                        "This save lacks your last guest seat. Check your profile. To rejoin the last room, wait for the original host to reopen it.");
            }
#endif
            M0LiveDiagnostics.WriteLine("M4.ResumeUnavailable reason=noMatchingHostCheckpoint");
            return LanLobbyMenu.Text("多人存档仍在，但没有匹配的房主检查点。请核对原房主电脑和游戏档位。客机请等房主重开后重返。",
                "Save found, but no matching host checkpoint. Check the original host PC and profile. Guests should wait for the host to reopen.");
        }

        public static void AddEntry(NMainMenu menu, Container buttons, bool chinese)
        {
            if (LoadCandidate(ReadCurrentRun()) == null)
            {
                return;
            }

            var resume = new Button
            {
                Name = "BetterConnectionResumeHostCheckpoint",
                Text = chinese ? "从检查点重新开房" : "Host from checkpoint",
                TooltipText = chinese ? "从最近保存的房间入口继续。" : "Continue from the last saved room entrance."
            };
            resume.Pressed += () =>
            {
                if (LoadCandidate(ReadCurrentRun()) is { UsedBackup: true, Checkpoint: var checkpoint })
                {
                    string location = chinese
                        ? $"第 {checkpoint.ActIndex + 1} 幕，地图格 ({checkpoint.MapCol},{checkpoint.MapRow})"
                        : $"Act {checkpoint.ActIndex + 1}, map node ({checkpoint.MapCol},{checkpoint.MapRow})";
                    var dialog = new ConfirmationDialog
                    {
                        Name = "BetterConnectionBackupConfirmation",
                        Title = chinese ? "从备份检查点继续" : "Continue from backup",
                        DialogText = chinese ? $"将从匹配的备用检查点回到{location}。"
                            : $"The room will reopen from the matching backup at {location}.",
                    };
                    dialog.Confirmed += () => { OpenOrReport(); dialog.QueueFree(); };
                    dialog.Canceled += dialog.QueueFree;
                    menu.AddChild(dialog);
                    dialog.PopupCentered();
                    M0LiveDiagnostics.WriteLine("M4.LanBackupConfirmationShown");
                    return;
                }

                OpenOrReport();

                void OpenOrReport()
                {
                    string? error = null;
                    if (!TryOpen(menu, message => error = message))
                        resume.Text = error ?? (chinese ? "检查点不可用" : "Checkpoint unavailable");
                }
            };
            buttons.AddChild(resume);
            var multiplayer = buttons.GetNodeOrNull<Control>("MultiplayerButton");
            if (multiplayer != null)
            {
                buttons.MoveChild(resume, multiplayer.GetIndex() + 1);
            }
            M0LiveDiagnostics.WriteLine("Host.CheckpointButtonAvailable");
        }

        public static bool TryOpen(NMainMenu? menu, Action<string>? displayError = null)
        {
            if (M0LiveCoordinator.IsClientJoinInProgress)
            {
                displayError?.Invoke(LanLobbyMenu.Text("正在恢复对局，请稍候。", "Wait for the run to finish reconnecting."));
                return false;
            }
            if (menu == null || menu.SubmenuStack.SubmenusOpen)
            {
                return false;
            }

            if (LoadCandidate(ReadCurrentRun()) is not { } candidate)
            {
                displayError?.Invoke(LanLobbyMenu.Text("当前存档没有匹配的局域网检查点", "No LAN checkpoint matches the current save"));
                M0LiveDiagnostics.WriteLine("Host.CheckpointReloadUnavailable noMatchingCheckpoint");
                return false;
            }
            var (checkpoint, run, usedBackup) = candidate;

            ushort port = checkpoint.LanHostPort == 0 ? LanEndpoint.LegacyPort : checkpoint.LanHostPort;
            if (!LanEndpoint.TryResolveBindAddress(checkpoint.LanBindAddress, LanLobbyMenu.GetLocalIPv4Addresses(), out string bindAddress))
            {
                displayError?.Invoke(LanLobbyMenu.Text("检查点的监听地址已不在本机", "The checkpoint's listen address is no longer on this PC"));
                M0LiveDiagnostics.WriteLine("Host.CheckpointReloadUnavailable bindAddressUnavailable");
                return false;
            }
            var service = new NetHostGameService(PeerVersionInfo.LocalDefault());
            if (LanLobbyConnection.StartHost(service, port, bindAddress, HostCapacitySettings.ResolveForSavedRun(run.Players.Count)) is { } error)
            {
                displayError?.Invoke(LanLobbyMenu.Text($"无法监听 UDP {port}，请检查端口占用", $"Could not listen on UDP {port}. Check for a port conflict"));
                M0LiveDiagnostics.WriteLine($"Host.CheckpointReloadUnavailable port={port} reason={error.GetReason()}");
                return false;
            }
            if (!checkpoint.Seats.Any(seat => seat.SeatId == 0 && seat.PlatformUserId == service.NetId))
            {
                service.Disconnect(NetError.InvalidJoin, false);
                M0LiveDiagnostics.WriteLine("Host.CheckpointReloadUnavailable hostIdentityMismatch");
                return false;
            }

            try
            {
                _selectedRun = run;
                _selectedCheckpoint = checkpoint;
                var screen = menu.SubmenuStack.GetSubmenuType<NMultiplayerLoadGameScreen>();
                screen.InitializeAsHost(service, run);
                menu.OpenMultiplayerSubmenu();
                menu.SubmenuStack.Push(screen);
                M0LiveCoordinator.BeginNewLanSession();
                M0LiveDiagnostics.UpdateRole("host");
#if BC_M5
                M5.M5LobbyRuntime.RestoreHost(service, run);
#endif
                M0LiveDiagnostics.WriteLine(
                    $"Host.CheckpointReloadOpened seq={checkpoint.CheckpointSeq} usedBackup={usedBackup} act={checkpoint.ActIndex} coord=({checkpoint.MapCol},{checkpoint.MapRow}) port={port}");
                return true;
            }
            catch (Exception ex)
            {
                _selectedRun = null;
                _selectedCheckpoint = null;
                service.Disconnect(NetError.InternalError, false);
                M0LiveDiagnostics.WriteLine($"Host.CheckpointReloadUnavailable exception={ex.GetType().Name}");
                return false;
            }
        }

        private static bool IsLanCheckpoint(HostSessionCheckpoint checkpoint) =>
            checkpoint.Seats.Any(seat => seat.SeatId == 0 && seat.Transport == TransportKind.ENet);

        internal static void DriveTestMenu(string[] command)
        {
            if (NGame.Instance?.RootSceneContainer.CurrentScene is not NMainMenu menu) return;
            if (command.Length > 1 && command[1] == "confirm" &&
                menu.GetNodeOrNull<ConfirmationDialog>("BetterConnectionBackupConfirmation") is { Visible: true } dialog)
            {
                dialog.EmitSignal(AcceptDialog.SignalName.Confirmed);
                return;
            }
            if (menu.GetNodeOrNull<Button>("MainMenuTextButtons/BetterConnectionResumeHostCheckpoint") is { } button)
                button.EmitSignal(BaseButton.SignalName.Pressed);
        }

        internal static HostSessionCheckpoint? GetSelectedCheckpoint(LoadRunLobby lobby)
        {
            if (ReferenceEquals(lobby.Run, _selectedRun))
            {
                return _selectedCheckpoint;
            }

            if (lobby.NetService is not NetHostGameService { NetHost: ENetHost })
            {
                return null;
            }

            return LoadCandidate(lobby.Run) is { Checkpoint: var checkpoint } && MatchesRun(lobby.Run, checkpoint)
                ? checkpoint
                : null;
        }

        internal static bool MatchesRun(SerializableRun run, HostSessionCheckpoint checkpoint)
        {
            var coord = run.VisitedMapCoords.Count > 0 ? run.VisitedMapCoords[^1] : (MegaCrit.Sts2.Core.Map.MapCoord?)null;
            return run.CurrentActIndex == checkpoint.ActIndex &&
                (coord?.col ?? -1) == checkpoint.MapCol && (coord?.row ?? -1) == checkpoint.MapRow &&
                string.Equals(run.SerializableRng.Seed, checkpoint.RunSeed, StringComparison.Ordinal) &&
                PlayerIds(run)
                    .SequenceEqual(checkpoint.Seats.Select(seat => seat.PlatformUserId).OrderBy(id => id));
        }

        private static System.Collections.Generic.IEnumerable<ulong> PlayerIds(SerializableRun run) =>
            run.Players.Select(player => player.NetId).OrderBy(id => id);
    }
}
