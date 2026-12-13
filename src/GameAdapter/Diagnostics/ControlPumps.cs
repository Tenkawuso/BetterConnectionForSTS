using System;
using System.Linq;
using System.Threading.Tasks;
using BetterConnection.GameAdapter.Hooks;
using BetterConnection.GameAdapter.Hydration;
using BetterConnection.GameAdapter.UI;
using BetterConnection.Party;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.DevConsole;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Merchant;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Encounters;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Connection;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Cards.Holders;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Nodes.Screens.CardSelection;
using MegaCrit.Sts2.Core.Nodes.Screens.CharacterSelect;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;

namespace BetterConnection.GameAdapter.Diagnostics
{
    /// <summary>
    /// Polls M0 test control commands (if present) on Host/Client main-loop updates so
    /// dual-instance verification can arm faults, snapshot state, disconnect, or drive actions deterministically.
    /// </summary>
    internal static class HostControlPump
    {
        public static void Poll()
        {
            if (M0LiveDiagnostics.Role != "host") return;

            while (M0LiveDiagnostics.TryDequeueControlCommand(out string cmd))
            {
                string[] parts = cmd.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length == 0) continue;
                M0LiveDiagnostics.WriteLine($"Control.HostExec cmd={parts[0]}");

                switch (parts[0].ToLowerInvariant())
                {
                    case "lobby_seed":
                        if (parts.Length > 1 && LobbyRejoinPatches.ActiveStartRunLobby != null && NGame.Instance is { } game)
                        {
                            game.DebugSeedOverride = parts[1];
                        }
                        break;
                    case "arm_drop_after_accept":
                        M0LiveDiagnostics.ArmDropAfterAcceptOnce = true;
                        break;
                    case "arm_omit_rejoin_sync":
                        M0LiveDiagnostics.ArmOmitRejoinSyncOnce = true;
                        M0LiveDiagnostics.WriteLine("Control.RejoinSyncOmissionArmed");
                        break;
                    case "arm_missing_event_recovery":
                        M0LiveDiagnostics.ArmMissingEventRecoveryOnce = true;
                        M0LiveDiagnostics.WriteLine("Control.MissingEventRecoveryArmed");
                        break;
                    case "disconnect_client":
                        if (RunManager.Instance?.NetService is NetHostGameService hostSvc)
                        {
                            ulong target = parts.Length > 1 && ulong.TryParse(parts[1], out ulong parsed) ? parsed : 1000UL;
                            hostSvc.DisconnectClient(target, NetError.Timeout, false);
                        }
                        break;
                    case "save_checkpoint":
                        M0LiveCoordinator.SaveHostRoomCheckpoint(RunManager.Instance, "ManualCheckpoint");
                        break;
                    case "resume_host_checkpoint":
                        HostCheckpointReload.TryOpen(NGame.Instance?.RootSceneContainer.CurrentScene as NMainMenu);
                        break;
                    case "max_players":
                        if (parts.Length > 1 && int.TryParse(parts[1], out int cap))
                        {
                            int updated = HostCapacitySettings.SetCapacity(cap);
                            M0LiveDiagnostics.WriteLine($"Host.CapacityConfigured maxPlayers={updated} source=Control");
                        }
                        break;
                    default:
                        SharedControlActions.ExecuteCommonCommand(parts);
                        break;
                }
            }
        }

    }

    internal static class ClientControlPump
    {
        public static void Poll()
        {
            if (M0LiveDiagnostics.Role != "client") return;

            while (M0LiveDiagnostics.TryDequeueControlCommand(out string cmd))
            {
                string[] parts = cmd.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length == 0) continue;
                M0LiveDiagnostics.WriteLine($"Control.ClientExec cmd={parts[0]}");

                switch (parts[0].ToLowerInvariant())
                {
                    case "arm_drop_before_accept":
                        M0LiveDiagnostics.ArmDropBeforeAcceptOnce = true;
                        break;
                    case "arm_bad_claim":
                        M0LiveDiagnostics.ArmBadSeatClaimOnce = true;
                        break;
                    case "arm_omit_first_seat_ticket":
                        M0LiveDiagnostics.ArmOmitFirstSeatTicketOnce = true;
                        M0LiveDiagnostics.WriteLine("Control.FirstSeatTicketOmissionArmed");
                        break;
                    case "skip_lan_seat_commit":
                        M0LiveDiagnostics.SkipLanSeatCommit = true;
                        M0LiveDiagnostics.WriteLine("Control.LanSeatCommitSkipped");
                        break;
                    case "skip_lan_seat_confirmation":
                    {
                        bool skip = parts.Length <= 1 || !string.Equals(parts[1], "off", StringComparison.OrdinalIgnoreCase);
                        M0LiveDiagnostics.SkipLanSeatConfirmation = skip;
                        M0LiveDiagnostics.WriteLine(skip ? "Control.LanSeatConfirmationSkipped" : "Control.LanSeatConfirmationResumed");
                        break;
                    }
                    case "arm_reject_recovery_snapshot":
                        M0LiveDiagnostics.ArmRejectRecoverySnapshotOnce = true;
                        M0LiveDiagnostics.WriteLine("Control.RecoverySnapshotRejectionArmed");
                        break;
                    case "bad_claim_on":
                        M0LiveDiagnostics.ForceBadSeatClaim = true;
                        break;
                    case "bad_claim_off":
                        M0LiveDiagnostics.ForceBadSeatClaim = false;
                        M0LiveDiagnostics.ArmBadSeatClaimOnce = false;
                        break;
                    case "disconnect":
                        M0LiveCoordinator.SuppressNextAutoReconnect();
                        if (RunManager.Instance?.NetService is NetClientGameService clientSvc)
                        {
                            clientSvc.NetClient?.DisconnectFromHost(NetError.Timeout, false);
                        }
                        break;
                    case "auto_reconnect":
                        M0LiveDiagnostics.AutoReconnectEnabled = parts.Length <= 1 ||
                            !string.Equals(parts[1], "off", StringComparison.OrdinalIgnoreCase);
                        M0LiveDiagnostics.WriteLine($"Control.AutoReconnectSet enabled={M0LiveDiagnostics.AutoReconnectEnabled}");
                        break;
                    case "rejoin_enet":
                    {
                        ulong nid = parts.Length > 1 && ulong.TryParse(parts[1], out ulong parsedId) ? parsedId : 1000UL;
                        ushort? port = parts.Length > 2 && ushort.TryParse(parts[2], out ushort parsedPort) ? parsedPort : null;
                        TriggerRejoinENet(nid, port);
                        break;
                    }
                    case "rejoin_last":
                        M0LiveCoordinator.TryRejoinLast("RejoinLastBookmark");
                        break;
                    case "press_rejoin_button":
                        RejoinMenuButton.TryPress(NGame.Instance?.RootSceneContainer.CurrentScene as NMainMenu,
                            staged: parts.Length > 1 && parts[1] == "staged",
                            index: parts.Length > 2 && int.TryParse(parts[2], out int index) ? index : 0,
                            forget: parts.Length > 1 && parts[1] == "forget");
                        break;
                    case "play_card":
                        if (parts.Length > 1)
                        {
                            int enemyIndex = parts.Length > 2 && int.TryParse(parts[2], out int parsedIdx) ? parsedIdx : 0;
                            SharedControlActions.TryPlayCardByEntry(parts[1], enemyIndex);
                        }
                        break;
                    case "select_hand_card":
                        if (parts.Length > 1 && int.TryParse(parts[1], out int idx))
                        {
                            TrySelectHandCard(idx);
                        }
                        break;
                    case "send_stale_action_envelope":
                        if (M0LiveDiagnostics.M3TestEnabled && RunManager.Instance?.NetService is NetClientGameService staleClient)
                        {
                            M0LiveCoordinator.SendStaleActionEnvelopeProbe(staleClient);
                        }
                        break;
                    default:
                        SharedControlActions.ExecuteCommonCommand(parts);
                        break;
                }
            }
        }

        private static void TriggerRejoinENet(ulong clientId, ushort? explicitPort = null)
        {
            string targetIp = M0LiveDiagnostics.ForcedENetIp ?? "127.0.0.1";
            ushort targetPort = M0LiveDiagnostics.ForcedENetPort ?? explicitPort ?? 33771;
            M0LiveDiagnostics.WriteLine($"Control.TriggerRejoinENet clientId={clientId} port={targetPort}");
            var init = new ENetClientConnectionInitializer(clientId, targetIp, targetPort);
            M0LiveCoordinator.TryTriggerSingleFlightJoin(init, "ManualENet");
        }

        private static void TrySelectHandCard(int candidateIndex)
        {
            var hand = NPlayerHand.Instance;
            if (hand == null || !hand.IsInCardSelection)
            {
                M0LiveDiagnostics.WriteLine("Control.SelectHandCardSkipped notInSelection");
                return;
            }

            var holders = hand.ActiveHolders.Where(h => h.Visible).ToList();
            if (candidateIndex < 0 || candidateIndex >= holders.Count)
            {
                M0LiveDiagnostics.WriteLine($"Control.SelectHandCardOutOfRange idx={candidateIndex} count={holders.Count}");
                return;
            }

            var holder = holders[candidateIndex];
            AccessTools.Method(typeof(NPlayerHand), "OnHolderPressed")?.Invoke(hand, new object[] { holder });
            if (hand.IsInCardSelection)
            {
                AccessTools.Method(typeof(NPlayerHand), "CheckIfSelectionComplete")?.Invoke(hand, Array.Empty<object>());
            }
            if (hand.IsInCardSelection)
            {
                AccessTools.Method(typeof(NPlayerHand), "OnSelectModeConfirmButtonPressed")?.Invoke(hand, new object?[] { null });
            }
        }
    }

    internal static class SharedControlActions
    {
        private static TaskCompletionSource<bool>? _fixturePurchase;
        public static void ExecuteCommonCommand(string[] parts)
        {
            switch (parts[0].ToLowerInvariant())
            {
                case "m4_menu":
                    LanLobbyMenu.DriveTestMenu(parts);
                    break;
                case "check_latency":
                    PeerLatencyDisplay.VerifyRenderedLatency();
                    break;
#if BC_M5
                case "check_relay_latency":
                    M5.RelayLatencyDisplay.LogTestState();
                    break;
#endif
                case "check_recovery_banner":
                    RecoveryBanner.LogTestState();
                    break;
                case "m4_return_to_menu":
                    if (NGame.Instance is { } game && NRun.Instance != null)
                        _ = TaskHelper.RunSafely(game.ReturnToMainMenu());
                    break;
                case "m4_resume":
                    HostCheckpointReload.DriveTestMenu(parts);
                    break;
                case "checkpoint_lobby_ready":
                    if (NGame.Instance?.RootSceneContainer.CurrentScene is NMainMenu menu &&
                        menu.SubmenuStack.Peek() is NMultiplayerLoadGameScreen loadScreen &&
                        AccessTools.Field(typeof(NMultiplayerLoadGameScreen), "_runLobby").GetValue(loadScreen) is LoadRunLobby loadedLobby)
                    {
                        loadedLobby.SetReady(true);
                        M0LiveDiagnostics.WriteLine($"Control.CheckpointLobbyReady players={loadedLobby.PlayerCount}");
                    }
                    break;
                case "dump_state":
                {
                    ulong focusId = parts.Length > 1 && ulong.TryParse(parts[1], out ulong parsedFocus)
                        ? parsedFocus
                        : (RunManager.Instance?.NetService?.NetId ?? 0);
                    M0LiveDiagnostics.LogCombatSnapshot("ManualDump", focusId);
                    break;
                }
                case "trace_reward_fixture":
                    RewardFixtureDiagnostics.Enabled = true;
                    break;
                case "dump_reward_fixture":
                    RewardFixtureDiagnostics.DumpRoom();
                    break;
                case "claim_gold_fixture":
                    RewardFixtureDiagnostics.ClaimReward(gold: true);
                    break;
                case "claim_card_fixture":
                    RewardFixtureDiagnostics.ClaimReward(gold: false);
                    break;
                case "choose_reward_card_fixture":
                    if (parts.Length == 2 && int.TryParse(parts[1], out int rewardIndex)) RewardFixtureDiagnostics.ChooseCard(rewardIndex);
                    break;
                case "finish_combat_fixture":
                    if (RunManager.Instance is { NetService: NetHostGameService } host &&
                        CombatManager.Instance.IsInProgress && LocalContext.GetMe(host.DebugOnlyGetState()) is { } owner)
                    {
                        host.ActionQueueSynchronizer.RequestEnqueue(new ConsoleCmdGameAction(owner, "kill all", true));
                    }
                    break;
                case "console_win_fixture":
                    new DevConsole(true).ProcessCommand("win");
                    break;
                case "vote_shop_fixture":
                case "enter_shop_fixture":
                case "enter_boss_fixture":
                case "enter_rest_fixture":
                case "enter_fabricator_fixture":
                {
                    RunManager manager = RunManager.Instance;
                    var (roomType, pointType) = parts[0].ToLowerInvariant() switch
                    {
                        "vote_shop_fixture" or "enter_shop_fixture" => (RoomType.Shop, MapPointType.Shop),
                        "enter_rest_fixture" => (RoomType.RestSite, MapPointType.RestSite),
                        "enter_fabricator_fixture" => (RoomType.Monster, MapPointType.Monster),
                        _ => (RoomType.Boss, MapPointType.Boss)
                    };
                    var map = manager.DebugOnlyGetState()?.Map;
                    MapPoint? destination = pointType == MapPointType.Boss
                        ? map?.BossMapPoint
                        : map?.GetAllMapPoints().Where(point => point.PointType == pointType)
                            .OrderBy(point => point.coord.row).ThenBy(point => point.coord.col).FirstOrDefault();
                    if (destination != null)
                    {
                        M0LiveDiagnostics.WriteLine($"Control.{roomType}Fixture coord={destination.coord}");
                        if (parts[0] == "vote_shop_fixture")
                        {
                            manager.MapSelectionSynchronizer.OnLocalPlayerVotedFor(destination.coord);
                            break;
                        }
                        EncounterModel? encounter = roomType == RoomType.Monster ? ModelDb.Encounter<FabricatorNormal>().ToMutable() : null;
                        _ = TaskHelper.RunSafely(manager.EnterMapCoordDebug(destination.coord, roomType, pointType, encounter, false));
                    }
                    break;
                }
                case "dump_creature_ids_fixture":
                    if (CombatManager.Instance.DebugOnlyGetState() is { } creatures)
                    {
                        uint nextId = (uint)AccessTools.Field(typeof(CombatState), "_nextCreatureId").GetValue(creatures)!;
                        string enemyIds = string.Join(",", creatures.Enemies.OrderBy(enemy => enemy.CombatId)
                            .Select(enemy => $"{enemy.Monster?.Id}/{enemy.CombatId}/{enemy.CurrentHp}"));
                        M0LiveDiagnostics.WriteLine($"Creatures.FixtureState round={creatures.RoundNumber} side={creatures.CurrentSide} next={nextId} enemies={enemyIds}");
                    }
                    break;
                case "rest_fixture_hp":
                    if (parts.Length == 3 && ulong.TryParse(parts[1], out ulong restPlayerId) && int.TryParse(parts[2], out int hp) && hp > 0 &&
                        RunManager.Instance?.DebugOnlyGetState()?.GetPlayer(restPlayerId) is { } restPlayer)
                    {
                        restPlayer.Creature.SetCurrentHpInternal(hp);
                    }
                    break;
                    case "choose_rest_fixture":
                        if (parts.Length == 2 && int.TryParse(parts[1], out int restOption) && RunManager.Instance?.DebugOnlyGetState()?.CurrentRoom is RestSiteRoom)
                        {
                            _ = TaskHelper.RunSafely(RunManager.Instance.RestSiteSynchronizer.ChooseLocalOption(restOption));
                        }
                        break;
                    case "rest_smith_cancel_fixture":
                        _ = TaskHelper.RunSafely(TestSmithOptionAsync(cancelSelection: true));
                        break;
                    case "rest_smith_upgrade_fixture":
                        _ = TaskHelper.RunSafely(TestSmithOptionAsync(cancelSelection: false));
                        break;
                case "shop_hold_fixture":
                    if (RunManager.Instance.NetService is NetHostGameService && _fixturePurchase == null)
                    {
                        _fixturePurchase = new();
                        MerchantPurchases.TrackNativePurchase(RunManager.Instance.MerchantSynchronizer, _fixturePurchase.Task);
                        M0LiveDiagnostics.WriteLine("Shop.FixturePurchaseHeld");
                    }
                    break;
                case "shop_release_fixture":
                    _fixturePurchase?.TrySetResult(false);
                    _fixturePurchase = null;
                    break;
                case "shop_exit_ui":
                    if (NMerchantRoom.Instance?.ProceedButton is { IsEnabled: true } proceed)
                    {
                        M0LiveDiagnostics.WriteLine("Shop.ExitClick");
                        proceed.ForceClick();
                    }
                    break;
                case "map_click_ui":
                case "map_probe":
                {
                    var manager = RunManager.Instance;
                    if (manager?.DebugOnlyGetState() is not { } current || NMapScreen.Instance is not { } screen) break;
                    var sync = manager.MapSelectionSynchronizer;
                    var points = AccessTools.Field(typeof(NMapScreen), "_mapPointDictionary").GetValue(screen) as System.Collections.IDictionary;
                    var click = points?.Values.OfType<NMapPoint>()
                        .Where(p => AccessTools.PropertyGetter(typeof(NMapPoint), "IsTravelable").Invoke(p, null) is true)
                        .OrderBy(p => p.Point.coord.col).FirstOrDefault();
                    var allowed = click != null && AccessTools.Method(typeof(NMapPoint), "IsInputAllowed").Invoke(click, null) is true;
                    var counts = MapRoomRecovery.GetVotes(sync).Count(vote => vote.HasValue);
                    M0LiveDiagnostics.WriteLine($"Map.Probe coord={current.CurrentMapCoord} gen={sync.MapGenerationCount} open={screen.IsOpen} travel={screen.IsTravelEnabled} allowed={allowed} votes={counts} target={click?.Point.coord}");
                    if (parts[0] == "map_click_ui" && screen.IsOpen && allowed) click!.ForceClick();
                    break;
                }
                    case "dump_map_travel_fixture":
                    {
                        NMapScreen? mapScreen = NMapScreen.Instance;
                        if (parts.Length > 1 && string.Equals(parts[1], "open", StringComparison.OrdinalIgnoreCase))
                        {
                            mapScreen?.Open(true);
                        }
                        int travelable = CountTravelableMapPoints(mapScreen);
                        M0LiveDiagnostics.WriteLine(
                            $"Map.TravelState open={mapScreen?.IsOpen ?? false} travelEnabled={mapScreen?.IsTravelEnabled ?? false} " +
                            $"travelablePoints={travelable} proceedEnabled={NRestSiteRoom.Instance?.ProceedButton?.IsEnabled ?? false}");
                        break;
                    }
                    case "dump_rest_fixture":
                    if (RunManager.Instance?.DebugOnlyGetState() is { } restRun && RestSiteRecovery.Capture(RunManager.Instance, restRun) is { } rest)
                    {
                        M0LiveDiagnostics.WriteLine($"RestSite.FixtureDigest value={RestSiteRecovery.Digest(rest)}");
                        foreach (var seat in rest.Seats)
                        {
                            M0LiveDiagnostics.WriteLine($"RestSite.FixtureSeat player={seat.NetId} hp={seat.CurrentHp} chosen={seat.Chosen} complete={seat.Complete} options={string.Join(",", seat.Options)}");
                        }
                    }
                    break;
                case "act_vote_fixture":
                    RunManager.Instance?.ActChangeSynchronizer.SetLocalPlayerReady();
                    break;
                case "dump_act_fixture":
                    if (RunManager.Instance?.DebugOnlyGetState() is { } actRun)
                    {
                        var snapshot = ActTransitionRecovery.Capture(RunManager.Instance, actRun);
                        M0LiveDiagnostics.WriteLine($"Control.ActState act={snapshot.ActIndex} ready={string.Join(",", snapshot.ReadyPlayerIds)} room={actRun.CurrentRoom?.RoomType}");
                    }
                    break;
                case "dump_shop":
                {
                    RunManager manager = RunManager.Instance;
                    if (manager.DebugOnlyGetState() is { } state && MerchantRoomRecovery.Capture(manager, state) is { } shop)
                    {
                        M0LiveDiagnostics.WriteLine($"Control.ShopDigest value={MerchantRoomRecovery.Digest(shop)}");
                        foreach (MerchantSeatSnapshot player in shop.Seats)
                        {
                            string potions = string.Join(",", player.PotionOffers.Select(offer => $"{offer.Id}/{offer.Cost}/{offer.Item ?? "sold"}"));
                            M0LiveDiagnostics.WriteLine($"Control.ShopSeat player={player.NetId} gold={player.Gold} deck={player.Deck.Length} potions={potions}");
                        }
                    }
                    break;
                }
                case "shop_fixture_gold":
                {
                    if (parts.Length == 3 && ulong.TryParse(parts[1], out ulong playerId) &&
                        int.TryParse(parts[2], out int gold) && gold >= 0 &&
                        RunManager.Instance?.DebugOnlyGetState() is { CurrentRoom: MerchantRoom } run && run.GetPlayer(playerId) is { } player)
                    {
                        player.Gold = gold;
                        M0LiveDiagnostics.WriteLine($"Control.ShopFixtureGold player={playerId} gold={gold}");
                    }
                    break;
                }
                case "buy_shop_item":
                {
                    RunManager manager = RunManager.Instance;
                    if (parts.Length > 1 && uint.TryParse(parts[1], out uint id) && NMerchantRoom.Instance is { } shop &&
                        manager.MerchantSynchronizer.GetLocalInventory().AllEntries.FirstOrDefault(entry => entry.Id == id) is MerchantEntry item)
                    {
                        shop.OpenInventory();
                        _ = TaskHelper.RunSafely(manager.MerchantSynchronizer.PurchaseLocalEntry(item));
                    }
                    break;
                }
                case "lobby_ready":
                {
                    var lobby = LobbyRejoinPatches.ActiveStartRunLobby;
                    if (lobby == null)
                    {
                        M0LiveDiagnostics.WriteLine("Control.LobbyReadySkipped noActiveStartRunLobby");
                        return;
                    }
                    if (parts.Length > 1)
                    {
                        CharacterModel? ch = ModelDb.AllCharacters.FirstOrDefault(
                            c => string.Equals(c.Id.Entry, parts[1], StringComparison.OrdinalIgnoreCase));
                        if (ch != null)
                        {
                            lobby.SetLocalCharacter(ch, false);
                        }
                    }
                    lobby.SetReady(true);
                    M0LiveDiagnostics.WriteLine($"Control.LobbyReadySent players={lobby.Players.Count}");
                    break;
                }
                case "dump_lobby":
                {
                    if (LobbyRejoinPatches.ActiveStartRunLobby is { } lobby)
                    {
                        LobbyRejoinPatches.LogLobbyRoster(lobby, "ControlDumpLobby");
                    }
                    if (RunManager.Instance?.DebugOnlyGetState() is { } runState)
                    {
                        string runPlayers = string.Join(",", runState.Players.Select((p, idx) => $"{p.NetId}:{idx}"));
                        M0LiveDiagnostics.WriteLine($"Run.Roster count={runState.Players.Count} room={runState.CurrentRoom?.RoomType} players=[{runPlayers}]");
                    }
                    break;
                }
                case "event_choose":
                {
                    int optionIdx = parts.Length > 1 && int.TryParse(parts[1], out int parsed) ? parsed : 0;
                    RunManager.Instance?.EventSynchronizer?.ChooseLocalOption(optionIdx);
                    M0LiveDiagnostics.WriteLine($"Control.EventOptionChosen idx={optionIdx}");
                    break;
                }
                case "dump_event_fixture":
                    EventRoomRecovery.TraceCurrentEvent(RunManager.Instance);
                    break;
                case "event_choose_fixture":
                    if (parts.Length == 2 && int.TryParse(parts[1], out int eventOption) && eventOption >= 0 &&
                        RunManager.Instance?.DebugOnlyGetState()?.CurrentRoom is EventRoom eventRoom &&
                        eventRoom.LocalMutableEvent is { } model && eventOption < model.CurrentOptions.Count && NEventRoom.Instance is { } eventView)
                    {
                        AccessTools.Method(typeof(NEventRoom), "OptionButtonClicked")
                            .Invoke(eventView, new object[] { model.CurrentOptions[eventOption], eventOption });
                    }
                    break;
                case "map_pick_combat":
                {
                    var runState = RunManager.Instance?.DebugOnlyGetState();
                    if (runState?.Map == null)
                    {
                        M0LiveDiagnostics.WriteLine("Control.MapPickSkipped noMap");
                        return;
                    }
                    MapPoint? pt = runState.Map.startMapPoints
                                       .Where(p => p.PointType == MapPointType.Monster)
                                       .OrderBy(p => p.coord.row)
                                       .FirstOrDefault()
                                   ?? runState.Map.startMapPoints.OrderBy(p => p.coord.row).FirstOrDefault()
                                   ?? runState.Map.StartingMapPoint?.Children?.FirstOrDefault(p => p.PointType == MapPointType.Monster)
                                   ?? runState.Map.GetAllMapPoints()
                                       .Where(p => p.PointType == MapPointType.Monster)
                                       .OrderBy(p => p.coord.row)
                                       .FirstOrDefault();
                    if (pt == null)
                    {
                        M0LiveDiagnostics.WriteLine(
                            $"Control.MapPickSkipped noPoint rows={runState.Map.GetRowCount()} total={runState.Map.GetAllMapPoints().Count()}");
                        return;
                    }
                    RunManager.Instance?.MapSelectionSynchronizer?.OnLocalPlayerVotedFor(pt.coord);
                    M0LiveDiagnostics.WriteLine($"Control.MapVoted coord=({pt.coord.col},{pt.coord.row}) type={pt.PointType}");
                    break;
                }
                case "map_pick_start_fixture":
                    if (RunManager.Instance?.DebugOnlyGetState()?.Map.StartingMapPoint is { } start)
                    {
                        RunManager.Instance.MapSelectionSynchronizer.OnLocalPlayerVotedFor(start.coord);
                        M0LiveDiagnostics.WriteLine($"Control.MapStartVoted coord={start.coord} type={start.PointType}");
                    }
                    break;
                case "proceed":
                    RunManager.Instance?.Proceed();
                    break;
                case "end_turn":
                {
                    var me = LocalContext.GetMe(RunManager.Instance?.DebugOnlyGetState());
                    if (me?.PlayerCombatState != null)
                    {
                        RunManager.Instance?.ActionQueueSynchronizer?.RequestEnqueue(
                            new EndPlayerTurnAction(me, me.PlayerCombatState.TurnNumber));
                        M0LiveDiagnostics.WriteLine($"Control.EndTurnEnqueued turn={me.PlayerCombatState.TurnNumber}");
                    }
                    break;
                }
                case "play_card":
                    if (parts.Length > 1)
                    {
                        int enemyIndex = parts.Length > 2 && int.TryParse(parts[2], out int parsedIdx) ? parsedIdx : 0;
                        TryPlayCardByEntry(parts[1], enemyIndex);
                    }
                    break;
                case "play_card_ui":
                    if (parts.Length > 1)
                    {
                        int enemyIndex = parts.Length > 2 && int.TryParse(parts[2], out int parsedIdx) ? parsedIdx : 0;
                        _ = TaskHelper.RunSafely(TryPlayCardViaUiAsync(parts[1], enemyIndex));
                    }
                    break;
                case "add_card_fixture":
                    if (parts.Length > 1 &&
                        RunManager.Instance is { } cardRm &&
                        LocalContext.GetMe(cardRm.DebugOnlyGetState()) is { } cardOwner)
                    {
                        CardModel? matched = ModelDb.AllCards.FirstOrDefault(c =>
                            string.Equals(c.Id.Entry, parts[1], StringComparison.OrdinalIgnoreCase));
                        string entryName = matched?.Id.Entry ?? parts[1].ToUpperInvariant();
                        cardRm.ActionQueueSynchronizer?.RequestEnqueue(
                            new ConsoleCmdGameAction(cardOwner, $"card {entryName} Hand", true));
                        M0LiveDiagnostics.WriteLine($"Control.AddCardFixture entry={entryName}");
                    }
                    break;
                case "dump_b2_ui":
                    M2UiVerification.DumpCurrentUiState();
                    break;
                case "enter_debug_room":
                    if (parts.Length > 1)
                    {
                        M2UiVerification.EnterDebugRoom(parts[1]);
                    }
                    break;
                case "probe_treasure_relics":
                {
                    int relicCount = parts.Length > 1 && int.TryParse(parts[1], out int parsedCount) ? parsedCount : 8;
                    M2UiVerification.TestTreasureRelicLayoutCounts(relicCount);
                    break;
                }
                case "probe_treasure_round2":
                    M2UiVerification.TestTreasureRoundTwoNavigation();
                    break;
                case "dump_run_progress":
                    ContinuousRunDriver.DumpProgress();
                    break;
                case "map_pick_next":
                    ContinuousRunDriver.VoteNextReachableMapPoint();
                    break;
                case "advance_step":
                {
                    bool playCards = parts.Length <= 1 || !string.Equals(parts[1], "no_play", StringComparison.OrdinalIgnoreCase);
                    ContinuousRunDriver.AdvanceStep(playCards);
                    break;
                }
            }
        }

        internal static void TryPlayCardByEntry(string cardEntry, int enemyIndex = 0)
        {
            var runState = RunManager.Instance?.DebugOnlyGetState();
            var combatState = CombatManager.Instance?.DebugOnlyGetState();
            var me = LocalContext.GetMe(runState);
            if (me?.PlayerCombatState?.Hand == null || combatState == null)
            {
                M0LiveDiagnostics.WriteLine("Control.PlayCardSkipped noHand/combat");
                return;
            }

            CardModel? card = me.PlayerCombatState.Hand.Cards
                .FirstOrDefault(c => string.Equals(c.Id.Entry, cardEntry, StringComparison.OrdinalIgnoreCase));
            if (card == null)
            {
                M0LiveDiagnostics.WriteLine($"Control.PlayCardNotFound entry={cardEntry}");
                return;
            }

            var livingEnemies = combatState.Enemies.Where(e => e.IsAlive).ToList();
            var target = card.TargetType == TargetType.AnyEnemy
                ? (enemyIndex >= 0 && enemyIndex < livingEnemies.Count ? livingEnemies[enemyIndex] : livingEnemies.FirstOrDefault())
                : null;
            RunManager.Instance?.ActionQueueSynchronizer?.RequestEnqueue(new PlayCardAction(card, target));
        }

        internal static async Task TryPlayCardViaUiAsync(string cardEntry, int enemyIndex = 0)
        {
            var runState = RunManager.Instance?.DebugOnlyGetState();
            var combatState = CombatManager.Instance?.DebugOnlyGetState();
            var combatRoom = NCombatRoom.Instance;
            var hand = NPlayerHand.Instance;
            var viewport = hand?.GetViewport();
            if (runState == null || combatState == null || hand == null || !GodotObject.IsInstanceValid(hand) || viewport == null)
            {
                M0LiveDiagnostics.WriteLine($"Control.UiPlayCardBlocked entry={cardEntry} reason=noHandOrCombat");
                return;
            }

            NHandCardHolder? holder = hand.ActiveHolders.FirstOrDefault(h =>
                GodotObject.IsInstanceValid(h) &&
                string.Equals(h.CardModel?.Id.Entry, cardEntry, StringComparison.OrdinalIgnoreCase));
            if (holder == null || holder.Hitbox == null || !GodotObject.IsInstanceValid(holder.Hitbox) || holder.CardModel is not { } card)
            {
                M0LiveDiagnostics.WriteLine($"Control.UiPlayCardNotFound entry={cardEntry}");
                return;
            }

            NCreature? targetNode = null;
            if (card.TargetType == TargetType.AnyEnemy)
            {
                var livingEnemies = combatRoom?.CreatureNodes
                    .Where(n => GodotObject.IsInstanceValid(n) && n.Entity is { IsAlive: true, IsEnemy: true })
                    .ToList() ?? [];
                targetNode = enemyIndex >= 0 && enemyIndex < livingEnemies.Count ? livingEnemies[enemyIndex] : livingEnemies.FirstOrDefault();
                if (targetNode == null || targetNode.Hitbox == null || !GodotObject.IsInstanceValid(targetNode.Hitbox))
                {
                    M0LiveDiagnostics.WriteLine($"Control.UiPlayCardBlocked entry={card.Id.Entry} reason=noEnemyHitbox");
                    return;
                }
            }

            Vector2 holderCenter = GetViewportCenter(holder.Hitbox);
            Rect2 visibleRect = viewport.GetVisibleRect();
            Vector2 enemyCenter = targetNode != null
                ? GetViewportCenter(targetNode.Hitbox)
                : new Vector2(visibleRect.Size.X * 0.5f, visibleRect.Size.Y * 0.35f);
            Vector2 playZonePos = enemyCenter.Y >= visibleRect.Size.Y * 0.55f
                ? new Vector2(enemyCenter.X, visibleRect.Size.Y * 0.35f)
                : enemyCenter;

            // 1. Move cursor onto the rendered card holder hitbox and click left mouse button cleanly.
            PushMouseMotion(viewport, holderCenter, (MouseButtonMask)0);
            await WaitProcessFramesAsync(viewport, 2);
            PushMouseButton(viewport, holderCenter, MouseButton.Left, pressed: true, MouseButtonMask.Left);

            for (int frame = 0; frame < 20 && !hand.InCardPlay; frame++)
            {
                await WaitProcessFramesAsync(viewport, 1);
            }

            if (!hand.InCardPlay)
            {
                PushMouseButton(viewport, holderCenter, MouseButton.Left, pressed: false, (MouseButtonMask)0);
                Control? hovered = viewport.GuiGetHoveredControl();
                bool canPlay = AccessTools.Method(typeof(NPlayerHand), "CanPlayCards")?.Invoke(hand, null) as bool? ?? false;
                M0LiveDiagnostics.WriteLine(
                    $"Control.UiPlayCardBlocked entry={card.Id.Entry} reason=holderClickDidNotStartCardPlay " +
                    $"overlays={NOverlayStack.Instance?.ScreenCount ?? 0} mode={hand.CurrentMode} canPlay={canPlay} actionsDisabled={CombatManager.Instance?.PlayerActionsDisabled} " +
                    $"hitboxType={holder.Hitbox.GetType().Name} hitboxEnabled={holder.Hitbox.IsEnabled} hitboxFilter={holder.Hitbox.MouseFilter} hitboxVisible={holder.Hitbox.IsVisibleInTree()} " +
                    $"holderRect={holder.Hitbox.GetGlobalRect()} holderCenter={holderCenter} vpRect={visibleRect} mousePos={viewport.GetMousePosition()} guiHovered={hovered?.GetPath()}");
                return;
            }

            // 2. Drag the selected card up into the play zone through NMouseCardPlay.
            PushMouseMotion(viewport, playZonePos, MouseButtonMask.Left);

            bool targetHovered = targetNode == null;
            if (targetNode != null)
            {
                for (int frame = 0; frame < 45 && !(NTargetManager.Instance?.IsInSelection ?? false); frame++)
                {
                    await WaitProcessFramesAsync(viewport, 1);
                    PushMouseMotion(viewport, playZonePos, MouseButtonMask.Left);
                }

                var hoveredGetter = AccessTools.PropertyGetter(typeof(NTargetManager), "HoveredNode");
                for (int frame = 0; frame < 30; frame++)
                {
                    enemyCenter = GetViewportCenter(targetNode.Hitbox);
                    PushMouseMotion(viewport, enemyCenter, MouseButtonMask.Left);
                    await WaitProcessFramesAsync(viewport, 1);
                    if (NTargetManager.Instance is { } tm && ReferenceEquals(hoveredGetter?.Invoke(tm, null), targetNode))
                    {
                        targetHovered = true;
                        break;
                    }
                }
                playZonePos = enemyCenter;
                if (!targetHovered)
                {
                    Control? guiHover = viewport.GuiGetHoveredControl();
                    M0LiveDiagnostics.WriteLine(
                        $"Control.UiTargetMiss entry={card.Id.Entry} inSelection={NTargetManager.Instance?.IsInSelection} " +
                        $"vpRect={visibleRect} holderCenter={holderCenter} enemyCenter={enemyCenter} enemyRect={targetNode.Hitbox.GetGlobalRect()} " +
                        $"enemyFilter={targetNode.Hitbox.MouseFilter} enemyInteractable={targetNode.IsInteractable} guiHovered={guiHover?.GetPath()} vpMouse={viewport.GetMousePosition()}");
                }
            }
            else
            {
                for (int frame = 0; frame < 6 && hand.InCardPlay; frame++)
                {
                    await WaitProcessFramesAsync(viewport, 1);
                }
            }

            // 3. Release left mouse button to confirm play/targeting through NTargetManager / NMouseCardPlay.
            PushMouseButton(viewport, playZonePos, MouseButton.Left, pressed: false, (MouseButtonMask)0);
            for (int frame = 0; frame < 15 && hand.InCardPlay; frame++)
            {
                await WaitProcessFramesAsync(viewport, 1);
            }

            if (hand.InCardPlay)
            {
                PushMouseButton(viewport, playZonePos, MouseButton.Left, pressed: true, MouseButtonMask.Left);
                await WaitProcessFramesAsync(viewport, 1);
                PushMouseButton(viewport, playZonePos, MouseButton.Left, pressed: false, (MouseButtonMask)0);
                for (int frame = 0; frame < 15 && hand.InCardPlay; frame++)
                {
                    await WaitProcessFramesAsync(viewport, 1);
                }
            }

            bool settled = false;
            for (int frame = 0; frame < 30; frame++)
            {
                bool stillActive = hand.ActiveHolders.Any(h => GodotObject.IsInstanceValid(h) && ReferenceEquals(h.CardModel, card));
                bool stillAwaiting = GodotObject.IsInstanceValid(holder) && hand.IsAwaitingPlay(holder);
                settled = targetHovered && !hand.InCardPlay && !stillActive && !stillAwaiting;
                if (settled)
                {
                    break;
                }
                await WaitProcessFramesAsync(viewport, 1);
            }

            M0LiveDiagnostics.WriteLine(
                $"Control.UiPlayCard entry={card.Id.Entry} played={settled} via=NativeHandClick hoveredTarget={targetHovered} inCardPlay={hand.InCardPlay}");
        }

        private static Vector2 GetViewportCenter(Control control) =>
            control.GetGlobalTransformWithCanvas() * (control.Size * 0.5f);

        private static void PushMouseMotion(Viewport viewport, Vector2 position, MouseButtonMask buttonMask)
        {
            Vector2 screenPos = viewport.GetScreenTransform() * position;
            var motion = new InputEventMouseMotion
            {
                Position = screenPos,
                GlobalPosition = screenPos,
                ButtonMask = buttonMask
            };
            Input.ParseInputEvent(motion);
        }

        private static void PushMouseButton(Viewport viewport, Vector2 position, MouseButton button, bool pressed, MouseButtonMask buttonMask)
        {
            Vector2 screenPos = viewport.GetScreenTransform() * position;
            var ev = new InputEventMouseButton
            {
                ButtonIndex = button,
                Pressed = pressed,
                ButtonMask = buttonMask,
                Position = screenPos,
                GlobalPosition = screenPos
            };
            Input.ParseInputEvent(ev);
        }

        private static async Task WaitProcessFramesAsync(Viewport viewport, int frames)
        {
            SceneTree? tree = viewport.GetTree();
            for (int i = 0; i < frames; i++)
            {
                if (tree != null)
                {
                    await viewport.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
                }
                else
                {
                    await Task.Delay(16);
                }
            }
        }

        private static async Task TestSmithOptionAsync(bool cancelSelection)
        {
            var manager = RunManager.Instance;
            if (manager?.DebugOnlyGetState() is not { CurrentRoom: RestSiteRoom } run ||
                manager.RestSiteSynchronizer is not { } sync ||
                LocalContext.GetMe(run) is not { } me)
            {
                M0LiveDiagnostics.WriteLine($"RestSite.SmithFixtureSkipped cancel={cancelSelection} reason=notRestSite");
                return;
            }

            var options = sync.GetLocalOptions();
            int smithIdx = -1;
            for (int i = 0; i < options.Count; i++)
            {
                if (string.Equals(options[i].OptionId, "SMITH", StringComparison.OrdinalIgnoreCase))
                {
                    smithIdx = i;
                    break;
                }
            }
            if (smithIdx < 0)
            {
                M0LiveDiagnostics.WriteLine($"RestSite.SmithFixtureSkipped cancel={cancelSelection} reason=noSmithOption");
                return;
            }

            var smithOption = options[smithIdx];
            Task<bool> selectTask = sync.ChooseLocalOption(smithIdx);
            NDeckUpgradeSelectScreen? upgradeScreen = null;
            for (int i = 0; i < 120 && !selectTask.IsCompleted; i++)
            {
                if (NOverlayStack.Instance?.Peek() is NDeckUpgradeSelectScreen screen)
                {
                    upgradeScreen = screen;
                    break;
                }
                await Task.Delay(25);
            }

            if (upgradeScreen != null)
            {
                if (cancelSelection)
                {
                    AccessTools.Method(typeof(NDeckUpgradeSelectScreen), "CloseSelection")?.Invoke(upgradeScreen, new object?[] { null });
                }
                else
                {
                    CardModel? candidate = me.Deck.Cards.FirstOrDefault(c => c.IsUpgradable);
                    if (candidate != null)
                    {
                        AccessTools.Method(typeof(NDeckUpgradeSelectScreen), "OnCardClicked")?.Invoke(upgradeScreen, new object[] { candidate });
                        AccessTools.Method(typeof(NDeckUpgradeSelectScreen), "ConfirmSelection")?.Invoke(upgradeScreen, new object?[] { null });
                    }
                    else
                    {
                        AccessTools.Method(typeof(NDeckUpgradeSelectScreen), "CloseSelection")?.Invoke(upgradeScreen, new object?[] { null });
                    }
                }
            }

            bool result = await selectTask;
            if (cancelSelection)
            {
                int remaining = sync.GetLocalOptions().Count;
                M0LiveDiagnostics.WriteLine($"RestSite.SmithCancelTest result={result} remainingOptions={remaining}");
                return;
            }

            // NRestSiteButton invokes AfterSelectingOption after ChooseLocalOption returns true.
            if (result && NRestSiteRoom.Instance is { } room)
            {
                room.AfterSelectingOption(smithOption);
            }

            for (int i = 0; i < 160; i++)
            {
                bool proceed = NRestSiteRoom.Instance?.ProceedButton?.IsEnabled ?? false;
                bool travel = NMapScreen.Instance?.IsTravelEnabled ?? false;
                if (proceed && travel) break;
                await Task.Delay(25);
            }

            int travelable = CountTravelableMapPoints(NMapScreen.Instance);
            M0LiveDiagnostics.WriteLine(
                $"RestSite.SmithCompleteTest result={result} remainingOptions={sync.GetLocalOptions().Count} " +
                $"proceedEnabled={NRestSiteRoom.Instance?.ProceedButton?.IsEnabled ?? false} " +
                $"mapTravelEnabled={NMapScreen.Instance?.IsTravelEnabled ?? false} travelablePoints={travelable}");
        }

        private static int CountTravelableMapPoints(NMapScreen? mapScreen)
        {
            if (mapScreen == null) return 0;
            var dict = AccessTools.Field(typeof(NMapScreen), "_mapPointDictionary")?.GetValue(mapScreen) as System.Collections.IDictionary;
            if (dict == null) return 0;
            var isTravelableGetter = AccessTools.PropertyGetter(typeof(NMapPoint), "IsTravelable");
            int count = 0;
            foreach (var entry in dict.Values)
            {
                if (entry is NMapPoint pt && isTravelableGetter?.Invoke(pt, null) is true) count++;
            }
            return count;
        }
    }
}
