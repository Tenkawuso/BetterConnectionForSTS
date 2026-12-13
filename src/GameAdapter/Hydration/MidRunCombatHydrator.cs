using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using BetterConnection.GameAdapter.Diagnostics;
using BetterConnection.GameAdapter.UI;
using BetterConnection.GameAdapter.Wire;
using BetterConnection.Session;
using HarmonyLib;
using MegaCrit.Sts2.Core.Assets;
using MegaCrit.Sts2.Core.CardSelection;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.UI;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.MonsterMoves.MonsterMoveStateMachine;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Game.PeerInput;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Game;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Lobby;
using MegaCrit.Sts2.Core.Multiplayer.Transport.ENet;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Cards;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Random;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;

namespace BetterConnection.GameAdapter.Hydration
{
    /// <summary>
    /// Hydrates a rejoining client into an active multiplayer run and active combat room
    /// without re-running room entry draws or start-of-turn RNG.
    /// </summary>
    internal static class MidRunCombatHydrator
    {
        public static async Task HydrateRunningGameAsync(
            NetClientGameService clientService,
            ClientRejoinResponseMessage rejoin)
        {
            try
            {
                if (!M0LiveCoordinator.CanUseClientConnection(clientService))
                {
                    if (clientService.IsConnected) clientService.Disconnect(NetError.Quit, false);
                    return;
                }
                if (!clientService.IsConnected)
                {
                    M0LiveCoordinator.OnClientLocalDisconnected(NetError.Timeout, clientService);
                    return;
                }
                M0LiveDiagnostics.UpdateRole("client");
                bool isLan = clientService.NetClient is ENetClient;
                if (isLan) RecoveryBanner.Show(RecoveryBanner.Phase.Synchronizing);
                NModalContainer.Instance?.Clear();
                M0RejoinSyncPayload? sync = await WaitForSidebandSyncAsync(clientService, timeoutMs: 2500);
                if (!M0LiveCoordinator.CanUseClientConnection(clientService)) return;
                if (isLan && (sync == null || !clientService.IsConnected))
                {
                    M0LiveDiagnostics.WriteLine("Hydration.LanSyncUnavailable");
                    if (clientService.IsConnected) clientService.Disconnect(NetError.Timeout, now: false);
                    M0LiveCoordinator.OnClientLocalDisconnected(NetError.Timeout, clientService);
                    return;
                }
                M0LiveDiagnostics.WriteLine(
                    $"Hydration.Begin netId={clientService.NetId} hasSideband={sync != null} " +
                    $"combatInProgress={sync?.IsCombatInProgress ?? false} encounter={sync?.EncounterModelId ?? "none"}");

                if (sync is { IdentityVerified: false })
                {
                    M0LiveDiagnostics.WriteLine($"Hydration.RejectedByHostIdentity target={clientService.NetId}");
                    if (clientService.NetClient is ENetClient) RecoveryBanner.ShowFailure(NetError.InvalidJoin);
                    clientService.Disconnect(NetError.Quit, now: false);
                    return;
                }

                if (sync is { RoomTransitionInProgress: true })
                {
                    M0LiveDiagnostics.WriteLine("Hydration.RoomTransitionDeferred");
                    clientService.Disconnect(NetError.Timeout, now: false);
                    M0LiveCoordinator.OnClientLocalDisconnected(NetError.Timeout, clientService);
                    return;
                }

                if (sync is { IsCombatInProgress: true, CanResumePlayerTurn: false })
                {
                    M0LiveDiagnostics.WriteLine($"Hydration.UnsupportedTurnBoundary round={sync.RoundNumber} side={(CombatSide)sync.CurrentSide}");
                    DeferRecovery(clientService);
                    return;
                }

                if (sync is { IsMerchantRoom: true, MerchantRoom: null })
                {
                    M0LiveDiagnostics.WriteLine("Shop.HydrationDeferred no verified room snapshot");
                    DeferRecovery(clientService);
                    return;
                }

                if (sync is { IsRewardRoom: true, RewardRoom: null })
                {
                    M0LiveDiagnostics.WriteLine("Rewards.HydrationDeferred no verified reward snapshot");
                    DeferRecovery(clientService);
                    return;
                }

                if (sync is { IsRestSite: true, RestSite: null })
                {
                    M0LiveDiagnostics.WriteLine("RestSite.HydrationDeferred no verified rest snapshot");
                    DeferRecovery(clientService);
                    return;
                }

                if (sync is { IsMapRoom: true, MapRoom: null })
                {
                    M0LiveDiagnostics.WriteLine("Map.HydrationDeferred no verified map snapshot");
                    DeferRecovery(clientService);
                    return;
                }

                if (sync is { IsEventRoom: true, EventRoom: null })
                {
                    M0LiveDiagnostics.WriteLine("Event.HydrationDeferred no verified initial event snapshot");
                    DeferRecovery(clientService);
                    return;
                }

                if (sync is { IsCombatInProgress: false, MerchantRoom: null, RewardRoom: null, RestSite: null, MapRoom: null, EventRoom: null })
                {
                    M0LiveDiagnostics.WriteLine("Hydration.UnsupportedRoom missing authoritative room state");
                    DeferRecovery(clientService);
                    return;
                }

                RunManager runManager = RunManager.Instance;
                if (runManager.DebugOnlyGetState() != null)
                {
                    runManager.CleanUp(false);
                }

                RunState runState = RunState.FromSerializable(rejoin.serializableRun);
                var lobbyPlayers = runState.Players
                    .Select(p => new RunLobbyPlayer { id = p.NetId, isModded = true })
                    .ToList();

                AccessTools.PropertySetter(typeof(RunManager), "State")?.Invoke(runManager, new object[] { runState });

                var inputSync = new PeerInputSynchronizer(clientService);
                AccessTools.Method(typeof(RunManager), "InitializeShared")?.Invoke(
                    runManager,
                    new object?[]
                    {
                        clientService,
                        inputSync,
                        true,
                        rejoin.serializableRun.DailyTime,
                        rejoin.serializableRun.StartTime,
                        rejoin.serializableRun.RunTime,
                        rejoin.serializableRun.WinTime,
                        rejoin.serializableRun.NumReloads
                    });

                AccessTools.Method(typeof(RunManager), "InitializeRunLobby")?.Invoke(
                    runManager,
                    new object[] { clientService, runState, lobbyPlayers });

                AccessTools.Method(typeof(RunManager), "InitializeSavedRun")?.Invoke(
                    runManager,
                    new object[] { rejoin.serializableRun });

                if (sync?.ActTransition is { } actTransition)
                {
                    ActTransitionRecovery.Restore(runManager, runState, actTransition);
                }

                await PreloadManager.LoadRunAssets(runState.Players.Select(p => p.Character));
                await PreloadManager.LoadActAssets(runState.Act);

                EncounterModel? encounterModel = null;
                if (sync is { IsCombatInProgress: true } && !string.IsNullOrEmpty(sync.EncounterModelId))
                {
                    encounterModel = ModelDb.GetById<EncounterModel>(ModelId.Deserialize(sync.EncounterModelId)).ToMutable();
                    encounterModel.GenerateMonstersWithSlots(runState);
                    await PreloadManager.LoadRoomCombatAssets(encounterModel, runState);
                }

                runManager.Launch();
                NRun runNode = NRun.Create(runState);
                NGame game = NGame.Instance ?? throw new InvalidOperationException("Game root is unavailable during rejoin.");
                game.RootSceneContainer.SetCurrentScene(runNode);
                await runManager.GenerateMap();
                if (sync?.HostMapGeneration is int generation)
                {
                    MapRoomRecovery.RestoreMapGeneration(runManager.MapSelectionSynchronizer, generation);
                }

                if (sync != null && sync.IsCombatInProgress && encounterModel != null)
                {
                    HydrateActiveCombat(clientService, runManager, runState, runNode, encounterModel, rejoin, sync);
                }
                else if (sync is { MerchantRoom: { } merchant })
                {
                    RestoreRoomWatermarks(runManager, sync, rejoin.combatState);
                    string digest = await MerchantRoomRecovery.RestoreAsync(runManager, runState, runNode, merchant);
                    CompleteClientHydration(clientService, sync, runState.GetPlayer(clientService.NetId), false, digest, "Shop");
                }
                else if (sync is { RewardRoom: { } rewards })
                {
                    RestoreRoomWatermarks(runManager, sync, rejoin.combatState, restoreRewardIds: false);
                    string digest = await RewardRoomRecovery.RestoreAsync(runManager, runState, rewards, clientService, sync.ConnectionGeneration);
                    CompleteClientHydration(clientService, sync, runState.GetPlayer(clientService.NetId), false, digest, "Rewards");
                }
                else if (sync is { RestSite: { } rest })
                {
                    RestoreRoomWatermarks(runManager, sync, rejoin.combatState);
                    string digest = await RestSiteRecovery.RestoreAsync(runManager, runState, rest, clientService.NetId);
                    CompleteClientHydration(clientService, sync, runState.GetPlayer(clientService.NetId), false, digest, "RestSite");
                }
                else if (sync is { MapRoom: { } map })
                {
                    RestoreRoomWatermarks(runManager, sync, rejoin.combatState);
                    string digest = await MapRoomRecovery.RestoreAsync(runManager, runState, map);
                    CompleteClientHydration(clientService, sync, runState.GetPlayer(clientService.NetId), false, digest, "Map");
                }
                else if (sync is { EventRoom: { } currentEvent })
                {
                    RestoreRoomWatermarks(runManager, sync, rejoin.combatState);
                    string digest = await EventRoomRecovery.RestoreAsync(runManager, runState, currentEvent);
                    CompleteClientHydration(clientService, sync, runState.GetPlayer(clientService.NetId), false, digest, "Event");
                }
                else
                {
                    AbstractRoom? fallbackRoom = rejoin.serializableRun.PreFinishedRoom != null
                        ? AbstractRoom.FromSerializable(rejoin.serializableRun.PreFinishedRoom, runState)
                        : null;
                    await runManager.LoadIntoLatestMapCoord(fallbackRoom);
                    RestorePlayerCombatWatermarks(runState, sync);
                }
            }
            catch (Exception ex)
            {
                M0LiveDiagnostics.WriteLine($"Hydration.Error {ex.GetType().Name}: {ex}");
                if (clientService.NetClient is ENetClient) RecoveryBanner.Show(RecoveryBanner.Phase.Failed);
                if (clientService.IsConnected)
                {
                    clientService.Disconnect(NetError.RunInProgress, now: false);
                }
            }
            finally
            {
                M0LiveCoordinator.IsHydratingClientCombat = false;
            }
        }

        private static void DeferRecovery(NetClientGameService clientService)
        {
            if (clientService.NetClient is ENetClient) RecoveryBanner.ShowFailure(NetError.RunInProgress);
            clientService.Disconnect(NetError.RunInProgress, now: false);
        }

        private static void HydrateActiveCombat(
            NetClientGameService clientService,
            RunManager runManager,
            RunState runState,
            NRun runNode,
            EncounterModel encounter,
            ClientRejoinResponseMessage rejoin,
            M0RejoinSyncPayload sync)
        {
            NetFullCombatState netCombat = rejoin.combatState
                ?? throw new InvalidOperationException("The host did not send the active combat state.");
            runState.Rng.LoadFromSerializable(netCombat.Rng);

            var combatState = new CombatState(
                encounter,
                runState,
                runState.Modifiers,
                runState.BadgeModels,
                runState.RunModels,
                runState.Dominion);

            combatState.RoundNumber = sync.RoundNumber;
            combatState.CurrentSide = (CombatSide)sync.CurrentSide;

            foreach (Player player in runState.Players)
            {
                player.ResetCombatState();
                combatState.AddPlayer(player);
                if (sync.PlayerCreatureIds.TryGetValue(player.NetId, out uint creatureId)) player.Creature.CombatId = creatureId;

                var ps = netCombat.Players.FirstOrDefault(p => p.playerId == player.NetId);
                var cs = netCombat.Creatures.FirstOrDefault(c => c.playerId == player.NetId);

                if (cs.playerId.HasValue)
                {
                    player.Creature.SetMaxHpInternal(cs.maxHp);
                    player.Creature.SetCurrentHpInternal(cs.currentHp);
                    if (cs.block > 0)
                    {
                        player.Creature.GainBlockInternal(cs.block);
                    }
                }

                if (ps.playerId == player.NetId)
                {
                    PlayerCombatState playerCombat = player.PlayerCombatState
                        ?? throw new InvalidOperationException($"Combat state was not initialized for player {player.NetId}.");
                    playerCombat.Energy = ps.energy;
                    playerCombat.Stars = ps.stars;
                    playerCombat.Phase = ps.phase;
                    AccessTools.PropertySetter(typeof(PlayerCombatState), "TurnNumber")?.Invoke(
                        playerCombat,
                        new object[] { ps.turnNumber });
                    player.PlayerRng.LoadFromSerializable(ps.rngSet);
                    RestorePlayerOrbQueue(player, playerCombat, sync);

                    foreach (var cps in ps.piles)
                    {
                        CardPile pile = CardPile.Get(cps.pileType, player)
                            ?? throw new InvalidOperationException($"Cannot restore combat pile {cps.pileType}.");
                        pile.Clear(true);
                        for (int idx = 0; idx < cps.cards.Count; idx++)
                        {
                            CardModel card = runState.LoadCard(cps.cards[idx].card, player);
                            AccessTools.Method(typeof(CombatState), "AddCard", new[] { typeof(CardModel) })
                                ?.Invoke(combatState, new object[] { card });
                            pile.AddInternal(card, -1, true);
                        }
                    }
                }
            }

            foreach (var es in sync.EnemySnapshots)
            {
                MonsterModel monster = ModelDb.GetById<MonsterModel>(ModelId.Deserialize(es.MonsterModelId)).ToMutable();
                monster.RunRng = runState.Rng;
                if (es.MonsterRng is { } rng)
                {
                    monster.Rng = new Rng(new SerializableRng
                    {
                        counter = rng.Counter,
                        state0 = rng.State0,
                        state1 = rng.State1,
                        state2 = rng.State2,
                        state3 = rng.State3
                    });
                }
                var npc = new Creature(
                    monster,
                    es.IsAllySide ? CombatSide.Player : CombatSide.Enemy,
                    string.IsNullOrEmpty(es.SlotName) ? null : es.SlotName);
                monster.SetUpForCombat();
                AccessTools.Method(typeof(CombatState), "AttachCreature")?.Invoke(combatState, new object[] { npc });
                npc.CombatId = es.CombatId;
                npc.SetMaxHpInternal(es.MaxHp);
                npc.SetCurrentHpInternal(es.CurrentHp);
                if (es.Block > 0)
                {
                    npc.GainBlockInternal(es.Block);
                }
                if (es.IsAllySide &&
                    es.PetOwnerNetId is ulong petOwnerNetId &&
                    runState.GetPlayer(petOwnerNetId)?.PlayerCombatState is { } ownerCombat)
                {
                    ownerCombat.AddPetInternal(npc);
                }
                combatState.AddCreature(npc);
                encounter.OnCreatureSpawned(npc);
                RestoreMonsterIntent(monster, es);
            }

            RestoreSpawnedEnemies(encounter, sync.SpawnedEnemyIds);

            RestoreCreaturePowers(combatState, sync.CreaturePowers);

            if (sync.NextCreatureId > 0)
            {
                AccessTools.Field(typeof(CombatState), "_nextCreatureId")?.SetValue(combatState, sync.NextCreatureId);
            }

            // Initialize NetCombatCardDb subscriptions first, then force-align every card's uint CombatCardIndex to Host.
            NetCombatCardDb.Instance.StartCombat(combatState.Players);
            AlignNetCombatCardIds(combatState, sync.CardMappings);

            // Fast-forward action & choice synchronizers before entering room UI.
            runManager.ActionQueueSet.SetUpForCombat();
            uint targetNextActionId = Math.Max(
                netCombat.lastExecutedActionId.HasValue ? netCombat.lastExecutedActionId.Value + 1 : 0U,
                sync.HostNextActionId);
            if (targetNextActionId > 0)
            {
                runManager.ActionQueueSet.FastForwardNextActionId(targetNextActionId);
            }
            runManager.ActionQueueSynchronizer.SetCombatState(ActionSynchronizerCombatState.PlayPhase);
            if (netCombat.lastExecutedHookId.HasValue)
            {
                runManager.ActionQueueSynchronizer.FastForwardHookId(netCombat.lastExecutedHookId.Value + 1);
            }
            runManager.PlayerChoiceSynchronizer.FastForwardChoiceIds(netCombat.nextChoiceIds);
            runManager.RewardsSetSynchronizer.FastForwardRewardIds(netCombat.nextRewardIds);
            RestoreChecksumWatermark(runManager, sync.NextChecksumId);
            runManager.CombatReplayWriter?.RecordInitialState(rejoin.serializableRun);

            var combatRoom = new CombatRoom(combatState);
            // Match the host so queued actions and the next room use the same identifiers after hydration.
            AccessTools.PropertySetter(typeof(AbstractRoom), "Id")?.Invoke(combatRoom, new object?[] { sync.ActiveCombatRoomId ?? 0 });
            runState.PushRoom(combatRoom);
            if (sync.ActiveCombatNextRoomId is int nextRoomId)
                AccessTools.PropertySetter(typeof(RunState), nameof(RunState.NextRoomId))?.Invoke(runState, new object[] { nextRoomId });
            AccessTools.Method(typeof(RunLocationTargetedMessageBuffer), "OnLocationChanged")?
                .Invoke(runManager.RunLocationTargetedBuffer, new object[] { runState.RunLocation });

            var combatManager = CombatManager.Instance;
            Type? turnStateType = AccessTools.TypeByName("MegaCrit.Sts2.Core.Combat.CombatTurnState");
            object? turnState = turnStateType != null
                ? Activator.CreateInstance(turnStateType, combatState)
                : null;
            if (turnState != null)
            {
                AccessTools.PropertySetter(turnStateType, "IsInProgress")?.Invoke(turnState, new object[] { true });
                AccessTools.PropertySetter(turnStateType, "IsStarting")?.Invoke(turnState, new object[] { false });
            }
            foreach (var runModel in combatState.RunModels)
            {
                runModel.OnCombatEntered(combatState);
            }

            combatManager.StateTracker.SetState(combatState);

            var combatRoomNode = NCombatRoom.Create(combatRoom, CombatRoomMode.ActiveCombat)
                ?? throw new InvalidOperationException("The restored combat room could not be created.");
            // SetCurrentRoom triggers _Ready and OnActiveScreenUpdated while CombatManager.IsInProgress is still false;
            // assign _turnState immediately afterward and run OnCombatSetUp so NCombatUi._state is active before Enable().
            runNode.SetCurrentRoom(combatRoomNode);
            if (turnState != null)
            {
                AccessTools.Field(typeof(CombatManager), "_turnState")?.SetValue(combatManager, turnState);
            }
            AccessTools.Method(typeof(NCombatRoom), "OnCombatSetUp")?.Invoke(combatRoomNode, new object[] { combatState });
            RestoreOrbManagerVisuals(combatRoomNode, combatState);
            combatRoomNode.Ui?.Enable();

            // Materialize UI NCard nodes directly in NPlayerHand for every hydrated card in hand.
            Player? me = LocalContext.GetMe(runState);
            if (me?.PlayerCombatState?.Hand != null && NPlayerHand.Instance != null)
            {
                foreach (CardModel handCard in me.PlayerCombatState.Hand.Cards)
                {
                    if (NPlayerHand.Instance.GetCard(handCard) == null)
                    {
                        NCard cardNode = NCard.Create(handCard, ModelVisibility.Visible)
                            ?? throw new InvalidOperationException($"The restored hand card {handCard.Id} could not be created.");
                        NPlayerHand.Instance.Add(cardNode, -1);
                    }
                }
            }

            runManager.ActionExecutor.Unpause();
            combatManager.Unpause();
            if (turnState != null && combatState.CurrentSide == CombatSide.Player)
            {
                RestoredCombatTurnLoop.Start(combatManager, combatState, turnState);
                // Restore readiness locally after the room subscribes to the native UI events.
                foreach (ulong netId in sync.ReadyToEndTurnNetIds)
                {
                    if (runState.GetPlayer(netId) is { } readyPlayer)
                    {
                        PlayerCmd.EndTurn(readyPlayer, !sync.CannotUndoEndTurnNetIds.Contains(netId), null);
                    }
                }
            }

            M0LiveDiagnostics.LogCombatSnapshot("Client.AfterHydration", clientService.NetId);

            if (sync.PendingChoice == null)
            {
                CompleteClientHydration(clientService, sync, me, pendingChoiceRestored: false);
            }
            else if (me != null)
            {
                _ = TaskHelper.RunSafely(ReopenPendingHandChoiceAsync(clientService, me, sync));
            }
        }

        private static void CompleteClientHydration(NetClientGameService clientService, M0RejoinSyncPayload sync,
            Player? me, bool pendingChoiceRestored, string? roomDigest = null, string? roomLabel = null)
        {
            RunManager manager = RunManager.Instance;
            ActTransitionSnapshot? act = null;
            if (roomLabel != null && manager.DebugOnlyGetState() is { } state)
            {
                if (!sync.IsCombatInProgress)
                {
                    RestorePlayerCombatWatermarks(state, sync);
                }
                string location = RecoveryPacket.Write(state.RunLocation.Serialize);
                RoomInputGate.ApplyClientState(clientService, new RoomInput(roomLabel, location, sync.ConnectionGeneration, true));
                act = ActTransitionRecovery.Capture(manager, state);
            }

            if (clientService.NetClient is ENetClient) RecoveryBanner.Show(RecoveryBanner.Phase.Waiting, owner: clientService);
            var ready = new M0HydrationReadyPayload
            {
                ClientNetId = clientService.NetId,
                SeatId = sync.SeatId,
                ConnectionGeneration = sync.ConnectionGeneration,
                ReconnectToken = sync.ReconnectToken,
                ClientEnergyAfterHydration = me?.PlayerCombatState?.Energy ?? -1,
                ClientHandCount = me?.PlayerCombatState?.Hand?.Cards?.Count ?? 0,
                PendingChoiceRestored = pendingChoiceRestored,
                RoomDigest = roomDigest,
                SupportsShopVotes = roomLabel == "Shop",
                CreatureIdentityDigest = sync.IsCombatInProgress && CombatManager.Instance.DebugOnlyGetState() is { } combat
                    ? CombatStateSnapshotMapper.CaptureCreatureIdentityDigest(combat)
                    : null,
                ActTransition = act
            };
            if (M0LiveDiagnostics.TestControlsEnabled && M0LiveDiagnostics.ArmRejectRecoverySnapshotOnce)
            {
                M0LiveDiagnostics.ArmRejectRecoverySnapshotOnce = false;
                ready.CreatureIdentityDigest = null;
            }
            M0SidebandChannel.SendToHost(clientService, M0SidebandKind.HydrationReady, ready);

            M0LiveCoordinator.ResetClientBackoff();
            M0LiveCoordinator.ReconcileClientOutboxAfterHydration(clientService, sync);
        }

        private static void RestorePlayerCombatWatermarks(RunState runState, M0RejoinSyncPayload? sync)
        {
            if (sync == null || sync.PlayerCombatWatermarks.Count == 0)
            {
                return;
            }

            var turnSetter = AccessTools.PropertySetter(typeof(PlayerCombatState), "TurnNumber");
            foreach (Player player in runState.Players)
            {
                if (player.PlayerCombatState is { } pcs &&
                    sync.PlayerCombatWatermarks.TryGetValue(player.NetId, out var wm))
                {
                    pcs.Energy = wm.Energy;
                    pcs.Stars = wm.Stars;
                    turnSetter?.Invoke(pcs, new object[] { wm.TurnNumber });
                }
            }
        }

        private static void RestoreChecksumWatermark(RunManager manager, uint nextChecksumId)
        {
            if (manager.ChecksumTracker != null && nextChecksumId > 0)
            {
                AccessTools.PropertySetter(typeof(ChecksumTracker), "NextId")?.Invoke(manager.ChecksumTracker, new object[] { nextChecksumId });
            }
        }

        private static void RestoreRoomWatermarks(RunManager manager, M0RejoinSyncPayload sync, NetFullCombatState? native, bool restoreRewardIds = true)
        {
            if (sync.HostNextActionId > 0) manager.ActionQueueSet.FastForwardNextActionId(sync.HostNextActionId);
            if (native != null)
            {
                manager.PlayerChoiceSynchronizer.FastForwardChoiceIds(native.nextChoiceIds);
                if (restoreRewardIds) manager.RewardsSetSynchronizer.FastForwardRewardIds(native.nextRewardIds);
            }
            RestoreChecksumWatermark(manager, sync.NextChecksumId);
        }

        private static async Task ReopenPendingHandChoiceAsync(
            NetClientGameService clientService,
            Player localPlayer,
            M0RejoinSyncPayload sync)
        {
            PendingChoiceSnapshot pendingChoice = sync.PendingChoice!;
            await Task.Delay(50);
            if (NPlayerHand.Instance is not { } hand || localPlayer.PlayerCombatState?.Hand is not { } handPile)
            {
                M0LiveDiagnostics.WriteLine($"Hydration.PendingChoiceUnavailable choiceId={pendingChoice.ChoiceId} reason=hand");
                return;
            }

            var candidateIds = new HashSet<uint>(pendingChoice.Candidates.Select(c => c.CombatCardId));
            var db = NetCombatCardDb.Instance;

            bool Filter(CardModel card) => db.TryGetCardId(card, out uint cid) && candidateIds.Contains(cid);

            if (!db.TryGetCard(pendingChoice.SourceCardCombatId, out var sourceCard) || sourceCard == null ||
                sourceCard.Pile?.Type != PileType.Play || sourceCard.Id.ToString() != pendingChoice.SourceModelId ||
                handPile.Cards.Count(Filter) != pendingChoice.Candidates.Count)
            {
                M0LiveDiagnostics.WriteLine($"Hydration.PendingChoiceUnavailable choiceId={pendingChoice.ChoiceId} reason=cardIds");
                return;
            }

            LocString prompt = CardSelectorPrefs.DiscardSelectionPrompt;
            var prefs = new CardSelectorPrefs(prompt, pendingChoice.MinSelect, pendingChoice.MaxSelect)
            {
                RequireManualConfirmation = pendingChoice.RequireManualConfirmation,
                Cancelable = false
            };

            var selection = hand.SelectCards(
                prefs,
                Filter,
                sourceCard,
                NPlayerHand.Mode.SimpleSelect);
            if (!hand.IsInCardSelection)
            {
                await selection;
                M0LiveDiagnostics.WriteLine($"Hydration.PendingChoiceUnavailable choiceId={pendingChoice.ChoiceId} reason=screen");
                return;
            }

            M0LiveDiagnostics.WriteLine(
                $"Hydration.ReopenPendingChoice choiceId={pendingChoice.ChoiceId} " +
                $"candidates={pendingChoice.Candidates.Count} min={pendingChoice.MinSelect} max={pendingChoice.MaxSelect}");
            CompleteClientHydration(clientService, sync, localPlayer, pendingChoiceRestored: true);

            var chosenList = (await selection).ToList();
            M0LiveDiagnostics.WriteLine(
                $"Hydration.PendingChoiceCompleted choiceId={pendingChoice.ChoiceId} " +
                $"chosen=[{string.Join(",", chosenList.Select(c => c.Id.Entry))}]");

            RunManager runManager = RunManager.Instance;
            ActionQueueSet queue = runManager.ActionQueueSet;
            uint suspendedActionId = sync.PendingChoiceHostActionId;
            var resumed = new TaskCompletionSource<uint>(TaskCreationOptions.RunContinuationsAsynchronously);

            // The vanilla resume broadcasts the old ID and allocates the next ID on both queues.
            // ActionResumed fires immediately before that allocation.
            void OnActionResumed(uint oldActionId)
            {
                if (oldActionId == suspendedActionId)
                {
                    resumed.TrySetResult(queue.NextActionId);
                }
            }

            uint completedActionId;
            queue.ActionResumed += OnActionResumed;
            try
            {
                runManager.PlayerChoiceSynchronizer.SyncLocalChoice(
                    localPlayer,
                    pendingChoice.ChoiceId,
                    PlayerChoiceResult.FromMutableCombatCards(chosenList));
                clientService.SendMessage(new RequestResumeActionAfterPlayerChoiceMessage
                {
                    actionId = suspendedActionId,
                    location = runManager.RunLocationTargetedBuffer.CurrentLocation
                });
                completedActionId = await resumed.Task.WaitAsync(TimeSpan.FromSeconds(10));
            }
            catch (TimeoutException)
            {
                M0LiveDiagnostics.WriteLine($"Hydration.ResumeActionTimedOut actionId={suspendedActionId}");
                return;
            }
            finally
            {
                queue.ActionResumed -= OnActionResumed;
            }

            // Mirror completion of the already-started card play on Client (discard chosen card + move source card from Play -> Discard).
            await CardCmd.Discard(new ThrowingPlayerChoiceContext(), chosenList);
            if (sourceCard != null && sourceCard.Pile?.Type == PileType.Play)
            {
                await CardPileCmd.Add(sourceCard, PileType.Discard);
            }

            if (sourceCard != null)
            {
                var syntheticCompleted = new PlayCardAction(sourceCard, null);
                AccessTools.PropertySetter(typeof(GameAction), "Id")?.Invoke(
                    syntheticCompleted,
                    new object?[] { completedActionId });
                runManager.ChecksumTracker?.GenerateChecksum(
                    $"finished action execution PlayCardAction {sourceCard.Id.Entry} (hydrated)",
                    syntheticCompleted);
            }
            M0LiveDiagnostics.WriteLine(
                $"Hydration.ChoiceActionResumed oldActionId={suspendedActionId} actionId={completedActionId} nextActionId={queue.NextActionId}");
            M0LiveDiagnostics.LogCombatSnapshot("Client.AfterChoiceResolved", localPlayer.NetId);
        }

        private static void AlignNetCombatCardIds(CombatState combatState, List<M0CardMappingDto> mappings)
        {
            var db = NetCombatCardDb.Instance;
            if (db == null || mappings.Count == 0) return;

            var idToCard = AccessTools.Field(typeof(NetCombatCardDb), "_idToCard")?.GetValue(db) as Dictionary<uint, CardModel>;
            var cardToId = AccessTools.Field(typeof(NetCombatCardDb), "_cardToId")?.GetValue(db) as Dictionary<CardModel, uint>;
            if (idToCard == null || cardToId == null) return;

            idToCard.Clear();
            cardToId.Clear();
            uint maxId = 0;

            foreach (var m in mappings)
            {
                Player? p = combatState.Players.FirstOrDefault(x => x.NetId == m.OwnerNetId);
                if (p == null) continue;

                CardPile? pile = CardPile.Get((PileType)m.PileType, p);
                if (pile == null || m.Index < 0 || m.Index >= pile.Cards.Count) continue;

                CardModel card = pile.Cards[m.Index];
                idToCard[m.CombatCardId] = card;
                cardToId[card] = m.CombatCardId;
                if (m.CombatCardId > maxId) maxId = m.CombatCardId;
            }

            AccessTools.Field(typeof(NetCombatCardDb), "_nextId")?.SetValue(db, maxId + 1);
        }

        private static void RestoreCreaturePowers(CombatState combat, Dictionary<uint, List<M0PowerDto>> powers)
        {
            foreach (Creature creature in combat.Creatures)
            {
                if (creature.CombatId is not uint id || !powers.TryGetValue(id, out var snapshots)) continue;

                foreach (M0PowerDto snapshot in snapshots)
                {
                    // ApplyInternal sets the owner before changing Amount, which sends a native creature notification.
                    PowerModel power = ModelDb.GetById<PowerModel>(ModelId.Deserialize(snapshot.ModelId)).ToMutable(0);
                    power.Applier = ResolvePowerCreature(combat, snapshot.ApplierId);
                    power.Target = ResolvePowerCreature(combat, snapshot.TargetId);
                    power.AmountOnTurnStart = snapshot.AmountOnTurnStart;
                    if (snapshot.Amount == 0)
                    {
                        AccessTools.PropertySetter(typeof(PowerModel), nameof(PowerModel.Owner)).Invoke(power, new object[] { creature });
                        creature.ApplyPowerInternal(power);
                    }
                    else
                    {
                        power.ApplyInternal(creature, snapshot.Amount, true);
                    }
                }
            }
        }

        private static Creature? ResolvePowerCreature(CombatState combat, uint? id) => id.HasValue
            ? combat.GetCreature(id) ?? throw new InvalidOperationException($"Power references missing creature {id}.")
            : null;

        private static void RestorePlayerOrbQueue(Player player, PlayerCombatState playerCombat, M0RejoinSyncPayload sync)
        {
            if (!sync.PlayerOrbQueues.TryGetValue(player.NetId, out var orbDto))
            {
                return;
            }

            var orbQueue = playerCombat.OrbQueue;
            orbQueue.Clear();
            AccessTools.PropertySetter(typeof(MegaCrit.Sts2.Core.Entities.Orbs.OrbQueue), nameof(MegaCrit.Sts2.Core.Entities.Orbs.OrbQueue.Capacity))
                ?.Invoke(orbQueue, new object[] { orbDto.Capacity });

            for (int i = 0; i < orbDto.Orbs.Count && i < orbQueue.Capacity; i++)
            {
                var item = orbDto.Orbs[i];
                OrbModel orb = ModelDb.GetById<OrbModel>(ModelId.Deserialize(item.ModelId)).ToMutable();
                AccessTools.PropertySetter(typeof(OrbModel), nameof(OrbModel.Owner))?.Invoke(orb, new object[] { player });
                if (orb is MegaCrit.Sts2.Core.Models.Orbs.DarkOrb dark && item.DarkEvokeVal.HasValue)
                {
                    AccessTools.Field(typeof(MegaCrit.Sts2.Core.Models.Orbs.DarkOrb), "_evokeVal")
                        ?.SetValue(dark, item.DarkEvokeVal.Value);
                }
                if (orb is MegaCrit.Sts2.Core.Models.Orbs.GlassOrb glass && item.GlassPassiveVal.HasValue)
                {
                    AccessTools.Field(typeof(MegaCrit.Sts2.Core.Models.Orbs.GlassOrb), "_passiveVal")
                        ?.SetValue(glass, item.GlassPassiveVal.Value);
                }
                orbQueue.Insert(i, orb);
            }
        }

        private static void RestoreOrbManagerVisuals(NCombatRoom combatRoomNode, CombatState combatState)
        {
            var orbManagerType = typeof(MegaCrit.Sts2.Core.Nodes.Orbs.NOrbManager);
            var orbsField = AccessTools.Field(orbManagerType, "_orbs");
            var setupMethod = AccessTools.Method(orbManagerType, "OnCombatSetup", new[] { typeof(CombatState) });
            var updateVisualsMethod = AccessTools.Method(orbManagerType, "UpdateVisuals", Type.EmptyTypes);
            var replaceOrbMethod = AccessTools.Method(typeof(MegaCrit.Sts2.Core.Nodes.Orbs.NOrb), "ReplaceOrb", new[] { typeof(OrbModel) });

            foreach (Player player in combatState.Players)
            {
                if (player.PlayerCombatState is not { } pcs || pcs.OrbQueue.Capacity <= 0)
                {
                    continue;
                }

                var orbManager = combatRoomNode.GetCreatureNode(player.Creature)?.OrbManager;
                if (orbManager == null)
                {
                    continue;
                }

                if (orbsField?.GetValue(orbManager) is not List<MegaCrit.Sts2.Core.Nodes.Orbs.NOrb> existingNodes || existingNodes.Count == 0)
                {
                    setupMethod?.Invoke(orbManager, new object[] { combatState });
                }

                if (orbsField?.GetValue(orbManager) is List<MegaCrit.Sts2.Core.Nodes.Orbs.NOrb> orbNodes)
                {
                    var modelOrbs = pcs.OrbQueue.Orbs;
                    for (int i = 0; i < modelOrbs.Count && i < orbNodes.Count; i++)
                    {
                        replaceOrbMethod?.Invoke(orbNodes[i], new object[] { modelOrbs[i] });
                    }
                    if (modelOrbs.Count > 0)
                    {
                        updateVisualsMethod?.Invoke(orbManager, null);
                    }
                }
            }
        }

        private static void RestoreSpawnedEnemies(EncounterModel encounter, IReadOnlyList<string> spawnedEnemyIds)
        {
            if (spawnedEnemyIds.Count == 0)
            {
                return;
            }

            var spawnedField = AccessTools.Field(typeof(EncounterModel), "_spawnedEnemies");
            if (spawnedField == null)
            {
                return;
            }

            if (spawnedField.GetValue(encounter) is not List<MonsterModel> spawnedList)
            {
                spawnedList = new List<MonsterModel>();
                spawnedField.SetValue(encounter, spawnedList);
            }

            foreach (string rawId in spawnedEnemyIds)
            {
                if (string.IsNullOrEmpty(rawId))
                {
                    continue;
                }

                MonsterModel canonical = ModelDb.GetById<MonsterModel>(ModelId.Deserialize(rawId)).CanonicalInstance;
                if (!spawnedList.Contains(canonical))
                {
                    spawnedList.Add(canonical);
                }
            }
        }

        private static void RestoreMonsterIntent(MonsterModel monster, M0EnemySnapshotDto es)
        {
            CombatStateSnapshotMapper.RestoreLastFabricatedMonster(monster, es.LastFabricatedMonsterId);
            var moveMachine = monster.MoveStateMachine;
            if (moveMachine != null)
            {
                if (moveMachine.States.TryGetValue(es.NextMoveStateId, out var state) && state is MoveState move)
                {
                    monster.SetMoveImmediate(move, false);
                }
                moveMachine.StateLog.Clear();
                foreach (string moveId in es.MoveHistory)
                {
                    if (moveMachine.States.TryGetValue(moveId, out var pastMove))
                    {
                        moveMachine.StateLog.Add(pastMove);
                    }
                }
                AccessTools.Field(typeof(MonsterMoveStateMachine), "_performedFirstMove")
                    .SetValue(moveMachine, es.PerformedFirstMove);
            }
            AccessTools.PropertySetter(typeof(MonsterModel), "SpawnedThisTurn").Invoke(monster, new object[] { es.SpawnedThisTurn });
        }

        private static async Task<M0RejoinSyncPayload?> WaitForSidebandSyncAsync(
            NetClientGameService clientService,
            int timeoutMs)
        {
            int elapsed = 0;
            while (elapsed < timeoutMs && clientService.IsConnected && M0LiveCoordinator.CanUseClientConnection(clientService))
            {
                clientService.Update();
                M0LiveCoordinator.ProcessInboundSidebandMessages();
                if (M0LiveCoordinator.TakeRejoinSync(clientService) is { } sync)
                {
                    return sync;
                }
                await Task.Delay(15);
                elapsed += 15;
            }
            return M0LiveCoordinator.TakeRejoinSync(clientService);
        }
    }
}
