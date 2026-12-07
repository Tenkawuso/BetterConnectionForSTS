"""Exercise LAN lobby switching and recovery through the ship-ready Windows menu."""

import argparse
from contextlib import contextmanager
import ctypes
from ctypes import wintypes
import json
from pathlib import Path
import time

from run_m4_menu_smoke import (
    Seat, UdpRelay, configure_display_name, count_mod_errors, open_lobby, pulse_until, start_combat, wait_for,
)


def count(seat, marker):
    return seat.log().count(marker)


def send_and_wait(seat, command, marker):
    before = count(seat, marker)
    seat.send(command)
    wait_for(marker, lambda: count(seat, marker) > before)


def read_bookmark(path):
    return json.loads(json.loads(path.read_text(encoding='utf-8-sig'))['PayloadJson'])


@contextmanager
def lock_bookmark_for_replacement(path):
    kernel = ctypes.WinDLL('kernel32', use_last_error=True)
    create_file = kernel.CreateFileW
    create_file.argtypes = (wintypes.LPCWSTR, wintypes.DWORD, wintypes.DWORD, wintypes.LPVOID,
                            wintypes.DWORD, wintypes.DWORD, wintypes.HANDLE)
    create_file.restype = wintypes.HANDLE
    kernel.CloseHandle.argtypes = (wintypes.HANDLE,)
    handle = create_file(str(path), 0x80000000, 1, None, 3, 0, None)  # Read access, share reads, open existing.
    if handle == ctypes.c_void_p(-1).value:
        raise ctypes.WinError(ctypes.get_last_error())
    try:
        yield
    finally:
        kernel.CloseHandle(handle)


def rejoin(seat, host, port, net_id, during_join=None):
    admitted_before = count(host, 'Host.ReceivedHydrationReady')
    releases_before = count(seat, 'M4.LanRecoveryStatus paused=False')
    send_and_wait(seat, 'press_rejoin_button', f'Client.JoinStart source=MainMenuRejoinLast onMenu=True port={port}')
    if during_join is not None:
        during_join()
    wait_for('original host verifies recovery', lambda: count(host, 'Host.ReceivedHydrationReady') > admitted_before)
    wait_for('host releases the returning seat', lambda: count(seat, 'M4.LanRecoveryStatus paused=False') > releases_before)
    offset = len(host.log())
    seat.send('play_card STRIKE_SILENT')
    wait_for('host accepts a Strike from the recovered seat', lambda: host.match(
        rf'Host\.HandleRemoteAction sender={net_id} .*kind=PlayCard card=CARD\.STRIKE_SILENT', offset))
    wait_for('host settles the Strike and spends one energy', lambda: host.match(
        r'PlayCardAction\.Finish .*energyBefore=3 energyAfter=2', offset))


def verify_banner(host, phase, visible):
    marker = f'M4.Banner phase={phase} visible={visible}'
    before = count(host, marker)
    pulse_until(marker, [host], 'check_recovery_banner', lambda: count(host, marker) > before)


def verify_lobby_ui(host, description, pattern):
    offset = len(host.log())
    pulse_until(description, [host], 'm4_menu check_lobby_ui', lambda: host.match(pattern, offset))


def exercise(old_host, new_host, replacement_host, unready_host, client, old_port, new_port, relay, report):
    address = '127.0.0.1'
    missing_port = 33846
    new_endpoint = f'{address}:{relay.port}'
    open_lobby(old_host, client, old_port, address, address, old_port, report, False)
    start_combat(old_host, [client])
    path = client.data / 'runtime/bookmark_last.json'
    old = wait_for('old run bookmark with a seat ticket',
                   lambda: path.read_bytes() if path.exists() and read_bookmark(path)['ReconnectToken'] else None)
    assert read_bookmark(path)['HostPort'] == old_port
    assert read_bookmark(path)['NetId'] != 0

    send_and_wait(client, 'disconnect', 'Client.RejoinButtonAvailable')
    send_and_wait(client, f'm4_menu join {address}:{missing_port}', f'M4.LanJoinFailed port={missing_port}')
    client.send('m4_menu dismiss')
    send_and_wait(client, 'm4_menu leave', 'M4.LeftLobbyToMenu')
    assert path.read_bytes() == old, 'A failed join overwrote the old run bookmark'
    report['failedJoinPreservedBookmark'] = True

    send_and_wait(new_host, f'm4_menu host {new_port} 4 {address}', f'M4.LanHostOpened port={new_port}')
    scheduled_before = count(client, 'Client.AutoReconnectScheduled')
    waits_before = count(client, 'Client.AutoReconnectWaitingForJoin')
    auto_starts = count(client, 'Client.JoinStart source=AutoBackoff')
    send_and_wait(client, f'm4_menu join_with_retry_pending {new_endpoint}', f'M4.LanClientOpened port={relay.port}')
    assert count(client, 'Client.AutoReconnectScheduled') > scheduled_before, 'Old auto retry was never armed'
    assert count(client, 'Client.AutoReconnectWaitingForJoin') > waits_before, 'Old retry did not reach the join wait'
    time.sleep(2.25)
    assert path.read_bytes() == old, 'An unstarted lobby overwrote the old run bookmark'
    assert count(client, 'Client.JoinStart source=AutoBackoff') == auto_starts, 'Old auto retry escaped into the new lobby'
    send_and_wait(client, 'm4_menu leave', 'M4.LeftLobbyToMenu')
    time.sleep(1.5)
    assert count(client, 'Client.JoinStart source=AutoBackoff') == auto_starts, 'Old retry resumed after leaving the new lobby'
    assert path.read_bytes() == old
    relay.delay_seconds = 0
    rejoin(client, old_host, old_port, read_bookmark(path)['NetId'])
    report['unstartedLobbyPreservedOldMenuRejoin'] = True
    report['oldAutoRetryReachedJoinWait'] = True
    report['oldAutoRetryCancelledOnLobbyAcceptance'] = True

    send_and_wait(client, 'disconnect', 'Client.RejoinButtonAvailable')
    verify_banner(old_host, 'Waiting', True)
    send_and_wait(old_host, 'm4_return_to_menu', 'M4.LanMenuAvailable')
    verify_banner(old_host, 'Idle', False)
    send_and_wait(old_host, 'm4_resume', 'Host.CheckpointReloadOpened')
    verify_banner(old_host, 'Idle', False)
    report['oldHostBannerClearedOnMenuAndReload'] = True

    before_start = path.read_bytes()
    send_and_wait(client, 'arm_omit_first_seat_ticket', 'Control.FirstSeatTicketOmissionArmed')
    send_and_wait(client, 'skip_lan_seat_commit', 'Control.LanSeatCommitSkipped')
    send_and_wait(client, f'm4_menu join {new_endpoint}', f'M4.LanClientOpened port={relay.port}')
    start_combat(new_host, [client])
    assert count(new_host, 'Sideband.SendToClient kind=StageSeatTicket') >= 2, 'The host started without retrying the missing credential'
    assert count(client, 'FaultInjection.FirstSeatTicketOmitted') == 1
    stage_dir = client.data / 'runtime/pending_lan_seats'
    staged_path, = stage_dir.glob('*.json')
    staged_id = read_bookmark(staged_path)['NetId']
    assert read_bookmark(staged_path)['HostPort'] == relay.port
    assert path.read_bytes() == before_start, 'Staging a credential changed the previous bookmark'
    assert new_host.log().index('Host.LanSeatCredentialsConfirmed count=1') < new_host.log().index('Sideband.SendToClient kind=SeatTicket')
    report['hostWaitedForDurableLanCredential'] = True
    before = count(client, 'Client.RejoinButtonAvailable')
    new_host.send(f'disconnect_client {staged_id}')
    wait_for('guest can still manually return to its old run', lambda: count(client, 'Client.RejoinButtonAvailable') > before)
    time.sleep(2)
    assert path.read_bytes() == before_start
    assert count(client, 'Client.JoinStart source=AutoBackoff') == auto_starts
    report['primedRunDidNotAutoRejoinOldHost'] = True

    abandoned_port = 33848
    replacement_host.start()
    configure_display_name(replacement_host)
    send_and_wait(replacement_host, f'm4_menu host {abandoned_port} 4 {address}', f'M4.LanHostOpened port={abandoned_port}')
    send_and_wait(client, 'skip_lan_seat_confirmation', 'Control.LanSeatConfirmationSkipped')
    send_and_wait(client, f'm4_menu join {address}:{abandoned_port}', f'M4.LanClientOpened port={abandoned_port}')
    send_and_wait(client, 'm4_menu lobby_select IRONCLAD', 'M4.LobbyButtonClicked button=character:IRONCLAD enabled=True')
    send_and_wait(client, 'm4_menu lobby_embark', 'M4.LobbyButtonClicked button=embark enabled=True')
    roster_offset = len(replacement_host.log())
    pulse_until('host sees guest ready first', [replacement_host], 'dump_lobby',
                lambda: replacement_host.match(r'Lobby\.Roster .*seats=\[1:0:False,\d+:1:True\]', roster_offset))
    send_and_wait(replacement_host, 'm4_menu lobby_embark', 'Host.LanWaitingUnreadyEnabled')
    wait_for('the unstarted lobby has its own durable seat', lambda: len(list(stage_dir.glob('*.json'))) == 2)
    assert count(replacement_host, 'Host.LanSeatCredentialsConfirmed') == 0
    verify_lobby_ui(
        replacement_host,
        'waiting host keeps unready enabled',
        r'M4\.LobbyUiState embark=False unready=True back=False waitingContainer=True waitingLabel=True charsEnabled=0/\d+ ready=True')
    send_and_wait(replacement_host, 'm4_menu lobby_unready', 'Host.LanWaitingCancelled')
    verify_lobby_ui(
        replacement_host,
        'unready restores character select and back button',
        r'M4\.LobbyUiState embark=True unready=False back=True waitingContainer=False waitingLabel=False charsEnabled=[1-9]\d*/\d+ ready=False')
    send_and_wait(replacement_host, 'm4_menu lobby_select IRONCLAD', 'M4.LobbyButtonClicked button=character:IRONCLAD enabled=True')
    send_and_wait(client, 'm4_menu leave', 'M4.LeftLobbyToMenu')
    wait_for('the existing menu offers both pending rooms without restarting', lambda: count(client, 'Client.StagedLanRejoinButtonAvailable count=2'))
    send_and_wait(replacement_host, 'm4_menu lobby_back', 'M4.LobbyButtonClicked button=back enabled=True')
    send_and_wait(replacement_host, f'm4_menu host {abandoned_port + 2} 4 {address}', f'M4.LanHostOpened port={abandoned_port + 2}')
    verify_lobby_ui(
        replacement_host,
        'new lobby does not inherit credential waiting state',
        r'M4\.LobbyUiState embark=True unready=False back=True waitingContainer=False waitingLabel=False charsEnabled=[1-9]\d*/\d+ ready=False')
    replacement_host.stop()
    assert path.read_bytes() == before_start and read_bookmark(staged_path)['NetId'] == staged_id
    report['unstartedLobbyPreservedAnotherStagedSeat'] = True
    report['hostUnreadyWhileWaitingVerified'] = True

    client.stop()
    client.start()
    wait_for('staged guest recovery entry survives a process restart', lambda: count(client, 'Client.StagedLanRejoinButtonAvailable'))
    send_and_wait(new_host, 'arm_omit_rejoin_sync', 'Control.RejoinSyncOmissionArmed')
    staged_command = 'press_rejoin_button staged 1'
    join_marker = f'Client.JoinStart source=MainMenuRejoinStartingLanRun onMenu=True port={relay.port}'
    with lock_bookmark_for_replacement(path):
        send_and_wait(client, staged_command, join_marker)
        wait_for('staged guest retries the original staged endpoint when sync is lost', lambda: client.match(
            rf'Client\.JoinStart source=AutoBackoff#\d+ onMenu=True port={relay.port}\b'))
        assert not client.match(rf'Client\.JoinStart source=AutoBackoff#\d+ onMenu=True port={old_port}\b')
        wait_for('the locked bookmark prevented promotion', lambda: client.match(
            r'Client\.LanSeatCommitFailed error=(?:IOException|UnauthorizedAccessException)'))
        wait_for('host releases the guest on its original seat', lambda: client.match(r'M4\.LanRecoveryStatus paused=False'))
        offset = len(new_host.log())
        client.send('play_card STRIKE_SILENT')
        wait_for('host settles a card while the bookmark remains locked', lambda: new_host.match(
            r'PlayCardAction\.Finish .*energyBefore=3 energyAfter=2', offset))
        assert path.read_bytes() == before_start and staged_path.exists()

    report['lockedBookmarkPreservedLiveRecoveryAndStagedSeat'] = True
    send_and_wait(client, 'disconnect', 'Client.RejoinButtonAvailable')
    releases_before = count(client, 'M4.LanRecoveryStatus paused=False')
    send_and_wait(client, staged_command, join_marker)
    wait_for('guest rejoins after the bookmark is unlocked',
             lambda: count(client, 'M4.LanRecoveryStatus paused=False') > releases_before)
    assert read_bookmark(path)['NetId'] == staged_id and read_bookmark(path)['HostPort'] == relay.port
    assert not staged_path.exists()
    report['stagedCredentialRestoredOriginalSeatAfterRestart'] = True
    report['missingStagedSyncRetriedSameEndpoint'] = True
    auto_starts = count(client, 'Client.JoinStart source=AutoBackoff')
    send_and_wait(client, 'disconnect', 'Client.RejoinButtonAvailable')
    assert len(list(stage_dir.glob('*.json'))) == 1
    send_and_wait(client, 'press_rejoin_button forget 0', 'Client.StagedLanSeatForgotten')
    assert not list(stage_dir.glob('*.json'))
    report['abandonedStagedSeatForgotten'] = True

    send_and_wait(new_host, 'm4_return_to_menu', 'M4.LanMenuAvailable')
    save = wait_for('native multiplayer save exists', lambda: next(new_host.appdata.rglob('current_run_mp.save'), None))
    saved = save.read_bytes()
    send_and_wait(new_host, f'm4_menu host {new_port} 4 {address}', 'M4.LanHostBlocked unfinishedMultiplayerSave=True')
    assert save.read_bytes() == saved
    report['unfinishedMultiplayerSaveProtected'] = True
    old_checkpoint = old_host.data / 'runtime/host_checkpoint.json'
    new_checkpoint = new_host.data / 'runtime/host_checkpoint.json'
    matching_checkpoint = new_checkpoint.read_bytes()
    checkpoint_backup = new_checkpoint.with_suffix('.json.bak')
    checkpoint_backup.write_bytes(old_checkpoint.read_bytes())
    new_checkpoint.write_text('{synthetic corrupt checkpoint', encoding='utf-8')
    send_and_wait(new_host, 'm4_menu leave', 'M4.LeftLobbyToMenu')
    send_and_wait(new_host, 'm4_resume', 'Host.CheckpointReloadUnavailable noMatchingCheckpoint')
    assert save.read_bytes() == saved and count(new_host, 'Host.CheckpointReloadOpened') == 0
    report['unrelatedBackupCheckpointRejected'] = True
    new_host.stop()
    new_checkpoint.write_bytes(old_checkpoint.read_bytes())
    checkpoint_backup.write_bytes(matching_checkpoint)
    new_host.start()
    wait_for('main menu offers the backup that matches the native save', lambda: count(new_host, 'Host.CheckpointButtonAvailable'))
    send_and_wait(new_host, 'm4_resume', 'M4.LanBackupConfirmationShown')
    send_and_wait(new_host, 'm4_resume confirm', 'usedBackup=True')
    assert save.read_bytes() == saved
    report['unrelatedValidPrimaryFellBackToMatchingBackup'] = True
    new_host.stop()
    new_host = replacement_host
    new_host.start()
    configure_display_name(new_host)
    send_and_wait(new_host, f'm4_menu host {new_port} 4 {address}', f'M4.LanHostOpened port={new_port}')
    send_and_wait(client, f'm4_menu join {new_endpoint}', f'M4.LanClientOpened port={relay.port}')
    start_combat(new_host, [client])
    wait_for('new seat ticket is saved against the new address',
             lambda: read_bookmark(path)['HostPort'] == relay.port and read_bookmark(path)['ReconnectToken'])
    send_and_wait(client, 'disconnect', 'Client.RejoinButtonAvailable')
    verify_banner(new_host, 'Waiting', True)
    send_and_wait(new_host, 'arm_missing_event_recovery', 'Control.MissingEventRecoveryArmed')
    send_and_wait(client, 'press_rejoin_button', 'Event.HydrationDeferred')
    verify_banner(client, 'Failed', True)
    report['missingSnapshotClearedSynchronizingBanner'] = True

    send_and_wait(client, 'arm_reject_recovery_snapshot', 'Control.RecoverySnapshotRejectionArmed')
    send_and_wait(client, 'press_rejoin_button', 'M4.LanRecoveryStatus paused=True rejected=True')
    verify_banner(client, 'Failed', True)
    verify_banner(new_host, 'Waiting', True)
    send_and_wait(client, 'disconnect', 'Client.RejoinButtonAvailable')
    report['rejectedSnapshotNotifiedWithoutReleasingTeam'] = True

    send_and_wait(new_host, 'arm_omit_rejoin_sync', 'Control.RejoinSyncOmissionArmed')
    admitted_before = count(new_host, 'Host.ReceivedHydrationReady')
    sync_unavailable_before = count(client, 'Hydration.LanSyncUnavailable')

    def check_hosting_during_recovery():
        wait_for('host withheld the first recovery payload', lambda: count(new_host, 'FaultInjection.RejoinSyncOmitted'))
        send_and_wait(client, f'm4_menu host {missing_port} 4 {address}', 'M4.LanHostBlocked recoveryInProgress=True')
        send_and_wait(client, 'm4_menu leave', 'M4.LeftLobbyToMenu')

    rejoin(client, new_host, relay.port, read_bookmark(path)['NetId'], check_hosting_during_recovery)
    assert count(new_host, 'FaultInjection.RejoinSyncOmitted') == 1
    assert count(client, 'Hydration.LanSyncUnavailable') == sync_unavailable_before + 1
    assert count(client, 'Client.JoinStart source=AutoBackoff') == auto_starts + 1
    assert count(new_host, 'Host.ReceivedHydrationReady') == admitted_before + 1
    report['newRunTicketPromotedAddressAndRejoined'] = True
    report['missingSyncRetriedBeforeHydration'] = True
    report['hostingBlockedDuringRecovery'] = True

    send_and_wait(client, 'disconnect', 'Client.RejoinButtonAvailable')
    unready_port = 33849
    unready_host.start()
    configure_display_name(unready_host)
    send_and_wait(unready_host, f'm4_menu host {unready_port} 4 {address}', f'M4.LanHostOpened port={unready_port}')
    send_and_wait(client, 'skip_lan_seat_confirmation', 'Control.LanSeatConfirmationSkipped')
    send_and_wait(client, f'm4_menu join {address}:{unready_port}', f'M4.LanClientOpened port={unready_port}')
    send_and_wait(client, 'm4_menu lobby_select IRONCLAD', 'M4.LobbyButtonClicked button=character:IRONCLAD enabled=True')
    send_and_wait(client, 'm4_menu lobby_embark', 'M4.LobbyButtonClicked button=embark enabled=True')
    roster_offset = len(unready_host.log())
    pulse_until('host sees guest ready before final embark', [unready_host], 'dump_lobby',
                lambda: unready_host.match(r'Lobby\.Roster .*seats=\[1:0:False,\d+:1:True\]', roster_offset))
    send_and_wait(unready_host, 'm4_menu lobby_embark', 'Host.LanWaitingUnreadyEnabled')
    assert count(unready_host, 'Host.LanSeatCredentialsConfirmed') == 0
    verify_lobby_ui(
        unready_host,
        'waiting host can unready when readying last',
        r'M4\.LobbyUiState embark=False unready=True back=False waitingContainer=True waitingLabel=True charsEnabled=0/\d+ ready=True')
    send_and_wait(unready_host, 'm4_menu lobby_unready', 'Host.LanWaitingCancelled')
    verify_lobby_ui(
        unready_host,
        'unready enables character selection and back control',
        r'M4\.LobbyUiState embark=True unready=False back=True waitingContainer=False waitingLabel=False charsEnabled=[1-9]\d*/\d+ ready=False')
    send_and_wait(unready_host, 'm4_menu lobby_select IRONCLAD', 'M4.LobbyButtonClicked button=character:IRONCLAD enabled=True')
    send_and_wait(client, 'm4_menu lobby_unready', 'M4.LobbyButtonClicked button=unready enabled=True')
    roster_offset = len(client.log())
    send_and_wait(unready_host, 'm4_menu lobby_embark', 'M4.LobbyButtonClicked button=embark enabled=True')
    pulse_until('guest sees host ready first', [client], 'dump_lobby',
                lambda: client.match(r'Lobby\.Roster .*seats=\[1:0:True,\d+:1:False\]', roster_offset))
    send_and_wait(client, 'm4_menu lobby_embark', 'Client.LanWaitingUnreadyEnabled')
    verify_lobby_ui(
        client,
        'waiting guest can unready when readying last',
        r'M4\.LobbyUiState embark=False unready=True back=False waitingContainer=True waitingLabel=False charsEnabled=0/\d+ ready=True')
    send_and_wait(client, 'm4_menu lobby_unready', 'M4.LobbyButtonClicked button=unready enabled=True')
    verify_lobby_ui(
        client,
        'guest unready restores character selection and back control',
        r'M4\.LobbyUiState embark=True unready=False back=True waitingContainer=False waitingLabel=False charsEnabled=[1-9]\d*/\d+ ready=False')
    report['guestUnreadyWhenLastVerified'] = True
    send_and_wait(unready_host, 'm4_menu lobby_unready', 'M4.LobbyButtonClicked button=unready enabled=True')
    send_and_wait(client, 'skip_lan_seat_confirmation off', 'Control.LanSeatConfirmationResumed')
    send_and_wait(client, 'm4_menu lobby_embark', 'M4.LobbyButtonClicked button=embark enabled=True')
    roster_offset = len(unready_host.log())
    pulse_until('host sees guest re-readied', [unready_host], 'dump_lobby',
                lambda: unready_host.match(r'Lobby\.Roster .*seats=\[1:0:False,\d+:1:True\]', roster_offset))
    run_offsets = {seat: len(seat.log()) for seat in (unready_host, client)}
    send_and_wait(unready_host, 'm4_menu lobby_embark', 'Host.LanSeatCredentialsConfirmed count=1')
    pulse_until('resumed confirmation starts the run normally', [unready_host, client], 'dump_lobby',
                lambda: all(seat.match(r'Run\.Roster count=2 room=Map ', run_offsets[seat]) for seat in (unready_host, client)))
    report['hostUnreadyThenResumeStartedRun'] = True


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--game', required=True, type=Path)
    parser.add_argument('--template', required=True, type=Path)
    parser.add_argument('--out', required=True, type=Path)
    args = parser.parse_args()
    out = args.out.resolve()
    out.mkdir(parents=True)
    old_host = Seat(out / 'old-host', args.game.resolve(), args.template, 'host')
    new_host = Seat(out / 'new-host', args.game.resolve(), args.template, 'host')
    replacement_host = Seat(out / 'replacement-host', args.game.resolve(), args.template, 'host')
    unready_host = Seat(out / 'unready-host', args.game.resolve(), args.template, 'host')
    client = Seat(out / 'client', args.game.resolve(), args.template, 'client')
    report = {'realSteam': False}
    seats = (old_host, new_host, client)
    relay = UdpRelay('127.0.0.1', 33847, delay_seconds=0.25)
    try:
        for seat in seats:
            seat.start()
        for seat in seats:
            configure_display_name(seat)
        exercise(old_host, new_host, replacement_host, unready_host, client, 25565, 33847, relay, report)
    except Exception as error:
        report['error'] = str(error)
        raise
    finally:
        relay.close()
        for seat in (unready_host, replacement_host, *reversed(seats)):
            seat.stop()
        logs = [path.read_text(encoding='utf-8-sig', errors='replace') for path in out.rglob('m0_*.log')]
        report['stateDivergence'] = sum(log.count('StateDivergence') for log in logs)
        report['modErrors'] = count_mod_errors(out, logs)
        (out / 'report.json').write_text(json.dumps(report, indent=2), encoding='utf-8')
    assert report['stateDivergence'] == report['modErrors'] == 0
    print(json.dumps(report))


if __name__ == '__main__':
    main()
