"""Exercise the M5-B game menu and M4 seat recovery in isolated Windows processes."""

import argparse
from contextlib import ExitStack
import json
from pathlib import Path
import shutil
import sys

from test_lobby import launch, request
from test_relay import new_socket
from run_game import fight_to_rewards

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / 'm4'))
from run_m4_menu_smoke import (Seat, configure_display_name, count_mod_errors, pulse_until,
                              start_combat, verify_recovered_combat_state, verify_udp_binding, wait_for)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--game', required=True, type=Path)
    parser.add_argument('--template', required=True, type=Path)
    parser.add_argument('--relay', required=True, type=Path)
    parser.add_argument('--out', required=True, type=Path)
    parser.add_argument('--uninterrupted', action='store_true')
    parser.add_argument('--checkpoint', choices=('primary', 'backup'))
    args = parser.parse_args()
    folder = args.out.resolve()
    folder.mkdir(parents=True)
    host = Seat(folder / 'host', args.game.resolve(), args.template, 'host')
    guest = Seat(folder / 'guest', args.game.resolve(), args.template, 'client')
    seats = (host, guest)
    report = {'sameWindowsMachine': True, 'ordinaryGameMenu': True, 'realSteam': False}
    try:
        with ExitStack() as cleanup:
            relay, address, _ = launch(args.relay.resolve(), folder)
            cleanup.enter_context(relay)
            with new_socket() as probe:
                game_port = probe.getsockname()[1]
            for seat in seats:
                seat.start()
                configure_display_name(seat)
                seat.send(f'm4_menu m5_service {address}')
                seat.send('m4_menu m5_open')
                wait_for(f'{seat.role} renders the directory', lambda: seat.match(r'M5\.ListLoaded count=0'))
            host.send(f'm4_menu m5_port {game_port}')
            publish_key = (folder / 'private/publish.ticket').read_text(encoding='utf-8').strip()
            host.send(f'm4_menu m5_publish_key {publish_key}')
            host.send('m4_menu m5_publish')
            wait_for('host bridge ready and publicly listed', lambda: host.match(r'M5\.RoomPublished'))
            verify_udp_binding(host, '127.0.0.1', game_port)
            listing, = request(address, '/rooms')
            assert set(listing) == {'id', 'name', 'game', 'protocol', 'players', 'capacity'}
            offset = len(host.log())
            host.send('m4_menu m5_drop_bridge')
            wait_for('host learns its active bridge stopped', lambda: host.match(r'M5\.HostBridgeStopped', offset))
            wait_for('room returns after a new host bridge is ready', lambda: host.match(r'M5\.RoomPublished', offset))
            assert host.match(r'M5\.HostRouteReady', offset) and request(address, '/rooms')[0]['id'] == listing['id']
            report['hostBridgeRecoveredBeforeRelisting'] = True
            host.send('m4_menu m5_withdraw')
            wait_for('explicit native unlist action removes room', lambda: request(address, '/rooms') == [])
            offset = len(host.log())
            host.send('m4_menu m5_withdraw')
            wait_for('host explicitly lists the same room again', lambda: host.match(r'M5\.RoomPublished', offset))
            assert request(address, '/rooms')[0]['id'] == listing['id']
            report['publishedUnlistedAndRelisted'] = True

            offset = len(guest.log())
            guest.send('m4_menu m5_refresh')
            wait_for('guest sees the listed room', lambda: guest.match(r'M5\.ListLoaded count=1', offset))
            guest.send('m4_menu m5_join')
            wait_for('guest joins the native character lobby from the list', lambda: guest.match(r'M5\.ListJoinAccepted'))
            first_port = int(wait_for('guest initial bridge port', lambda: guest.match(r'M4\.LanClientOpened port=(\d+)')))
            assert first_port != game_port
            start_combat(host, [guest])
            net_id = wait_for('M4 assigns original seat', lambda: guest.match(r'Client\.ReceivedSeatTicket netId=(\d+) seat=1 '))
            wait_for('automatic unlist when the battle begins', lambda: request(address, '/rooms') == [])
            if args.uninterrupted:
                report['matchingFirstBattleRewardDigest'] = fight_to_rewards(seats, {seat: len(seat.log()) for seat in seats})
                report['relayTraffic'] = traffic(relay)
                return
            guest.send('play_card SURVIVOR')
            wait_for('native discard choice waits on host', lambda: host.match(
                rf'CardSelectCmd\.FromHand\.Start netId={net_id} source=CARD\.SURVIVOR'))
            guest.send('disconnect')
            wait_for('host waits for original seat', lambda: host.match(rf'HostPauseBarrier\.Engaged playerId={net_id}\b'))
            guest.stop()
            guest.start()
            guest.send('press_rejoin_button')
            new_port = int(wait_for('fresh local bridge after restarting guest', lambda: guest.match(
                r'M5\.GuestRouteRefreshed port=(\d+)')))
            assert new_port != first_port
            wait_for('old M4 seat authenticates and restores the pending choice', lambda: host.match(
                rf'Host\.ReceivedHydrationReady sender={net_id} .*pendingRestored=True'))
            wait_for('host releases combat on both peers', lambda: guest.match(r'M4\.LanRecoveryStatus paused=False'))
            offsets = {seat: len(seat.log()) for seat in seats}
            guest.send('select_hand_card 0')
            discard = wait_for('client completes the original choice', lambda: guest.match(
                r'Hydration\.PendingChoiceCompleted choiceId=\d+ chosen=\[(\w+)\]', offsets[guest]))
            wait_for('host agrees the choice resolved', lambda: host.match(
                rf'CardSelectCmd\.FromHand\.Completed netId={net_id}\b', offsets[host]))
            verify_recovered_combat_state(host, guest, net_id, offsets, 2, discard)
            guest.send('play_card_ui STRIKE_SILENT')
            seq = wait_for('host sees the new Strike from the same seat', lambda: host.match(
                rf'Host\.HandleRemoteAction sender={net_id} seq=(\d+) kind=PlayCard card=CARD\.STRIKE_SILENT', offsets[host]))
            action = wait_for('Strike acknowledgement charges one energy once', lambda: guest.match(
                rf'Client\.ReceivedActionAck seq={seq} hostActionId=(\d+) .*dup=False energyAfter=1 hostSpendCount=2',
                offsets[guest]))
            for seat in seats:
                wait_for(f'{seat.role} settles Strike', lambda: seat.match(
                    rf'PlayCardAction\.Finish actionId={action}\b .*energyBefore=2 energyAfter=1', offsets[seat]))
                assert seat.log()[offsets[seat]:].count(f'PlayCardAction.Start actionId={action} ') == 1
            verify_recovered_combat_state(host, guest, net_id, offsets, 1, 'STRIKE_SILENT')
            report['newRelayEndpoint'] = True
            report['sameSeatAndPendingChoice'] = True
            report['firstCardCostOnce'] = True
            if args.checkpoint:
                run_checkpoint(host, guest, net_id, new_port, args.checkpoint, report)
            else:
                report['matchingFirstBattleRewardDigest'] = fight_to_rewards(seats, offsets)
            report['relayTraffic'] = traffic(relay)
    except Exception as exc:
        report['error'] = str(exc)
        raise
    finally:
        for seat in reversed(seats):
            seat.stop()
        logs = [f.read_text(encoding='utf-8-sig', errors='replace') for f in folder.rglob('m0_*.log')]
        report['stateDivergence'] = sum(log.count('StateDivergence') for log in logs)
        report['modErrors'] = count_mod_errors(folder, logs)
        key_file = folder / 'private/publish.ticket'
        if key_file.is_file():
            private_key = key_file.read_text(encoding='utf-8').strip()
            report['publishCredentialInLogs'] = any(private_key in log for log in logs)
        (folder / 'report.json').write_text(json.dumps(report, indent=2) + '\n', encoding='utf-8')
        if 'error' not in report:
            assert report['stateDivergence'] == report['modErrors'] == 0
            assert not report.get('publishCredentialInLogs', False)
            print(json.dumps(report))


def traffic(relay):
    offset = len(relay.log())
    relay.command('stats')
    counts = relay.wait(r'h2gPackets=([1-9]\d*) h2gBytes=([1-9]\d*) g2hPackets=([1-9]\d*) g2hBytes=([1-9]\d*)', offset=offset)
    return dict(zip(('h2gPackets', 'h2gBytes', 'g2hPackets', 'g2hBytes'), map(int, counts.groups())))


def run_checkpoint(host, guest, net_id, last_port, mode, report):
    checkpoint = host.data / 'runtime/host_checkpoint.json'
    host.send('save_checkpoint')
    wait_for('room entry checkpoint has a backup', checkpoint.with_suffix('.json.bak').exists)
    wait_for('room route linked to saved run', (host.data / 'runtime/m5-host.json').exists)
    guest.stop()
    if mode == 'backup':
        host.stop()
        native = next(host.appdata.rglob('current_run_mp.save'))
        shutil.copyfile(native, native.with_suffix('.save.backup'))
        native.write_text('{synthetic corrupt native save', encoding='utf-8')
        checkpoint.write_text('{synthetic corrupt checkpoint', encoding='utf-8')
        host.start()
    else:
        offset = len(host.log())
        host.send('m4_return_to_menu')
        wait_for('host returns to native menu', lambda: host.match(r'Host\.CheckpointButtonAvailable', offset))
    resume_offset = len(host.log())
    host.send('m4_resume')
    if mode == 'backup':
        wait_for('native UI displays backup position and confirmation',
                 lambda: host.match(r'M4\.LanBackupConfirmationShown'))
        host.send('m4_resume confirm')
    wait_for('checkpoint reuses the attached stable room', lambda: host.match(r'M5\.HostCheckpointRouteRestored', resume_offset))
    wait_for('reopened host authenticates its new relay route', lambda: host.match(r'M5\.HostRouteReady', resume_offset))
    guest.start()
    guest.send('press_rejoin_button')
    port = int(wait_for('new bridge on checkpoint rejoin', lambda: guest.match(r'M5\.GuestRouteRefreshed port=(\d+)')))
    assert port != last_port
    wait_for('M4 verifies the original player in checkpoint lobby', lambda: guest.match(r'Client\.CheckpointLoadLobbyOpened'))
    guest.send('checkpoint_lobby_ready')
    host.send('checkpoint_lobby_ready')
    wait_for('M4 accepts all checkpoint seats', lambda: host.match(r'Host\.CheckpointRunLoaded ready=True'))
    pulse_until('restored checkpoint begins the player round', [guest], 'dump_run_progress',
                lambda: guest.match(r'Run\.Progress .*inCombat=True side=Player round=1 .*e=3 .*actionState=PlayPhase'))
    offsets = {seat: len(seat.log()) for seat in (host, guest)}
    guest.send('play_card_ui STRIKE_SILENT')
    action = wait_for('the original seat plays a card in the restored run', lambda: host.match(
        rf'PlayCardAction\.Start actionId=(\d+) netId={net_id} card=CARD\.STRIKE_SILENT', offsets[host]))
    for seat in (host, guest):
        wait_for(f'{seat.role} settles the checkpoint Strike', lambda: seat.match(
            rf'PlayCardAction\.Finish actionId={action}\b .*energyBefore=3 energyAfter=2', offsets[seat]))
    report['checkpointAfterHostExit'] = mode


if __name__ == '__main__':
    main()
