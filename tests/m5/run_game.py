"""Run isolated Windows game instances through the LAN menu, with and without M5-A."""

import argparse
from contextlib import ExitStack
import json
from pathlib import Path
import sys
import time

from test_relay import Process, create_room, new_socket, stats

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / 'm4'))
from run_m4_menu_smoke import (Seat, configure_display_name, count_mod_errors, open_lobby,
                              pulse_until, start_combat, verify_bookmark, wait_for)


def fight_to_rewards(seats, offsets):
    priorities = {
        'host': [('BASH', 2), ('STRIKE_IRONCLAD', 1), ('DEFEND_IRONCLAD', 1)],
        'client': [('NEUTRALIZE', 0), ('STRIKE_SILENT', 1), ('DEFEND_SILENT', 1)],
    }
    status = (r'Run\.Progress .*overlay=(\w+) inCombat=(\w+) side=(\w+) round=\d+ '
              r'hp=-?\d+ e=(-?\d+) endTurn=(\w+) .*gameOver=(\w+) actionState=(\w+)')
    # The hand checks and card clicks below are serial per player.
    end = time.monotonic() + max(150, 45 * len(seats))
    winners = set()
    while time.monotonic() < end:
        for seat in seats:
            if seat in winners:
                continue
            offset = len(seat.log())
            overlay, fighting, side, energy, ended, lost, phase = pulse_until(
                f'{seat.role} combat progress', [seat], 'dump_run_progress', lambda: seat.match(status, offset))
            assert lost == 'False', f'{seat.role} lost the test battle'
            if overlay == 'NRewardsScreen' and fighting == 'False':
                winners.add(seat)
                continue
            if (fighting, side, ended, phase) != ('True', 'Player', 'False', 'PlayPhase'):
                continue
            hand = pulse_until(f'{seat.role} combat hand', [seat], 'dump_state', lambda: seat.match(
                r'Snapshot\[ManualDump\].*focus=(\d+) .*inCombat=(True|False).*\| P\(\1\):[^|]*?hand=\[([^\]]*)\]', offset))
            if hand[1] == 'False':
                continue
            cards = {item.split('#', 1)[0] for item in hand[2].split(',')}
            card = next((name for name, cost in priorities[seat.role] if name in cards and int(energy) >= cost), None)
            if card is None:
                seat.send('end_turn')
            else:
                seat.send(f'play_card {card}')
                wait_for(f'{seat.role} settles {card}', lambda: seat.match(
                    rf'Snapshot\[PlayCard\.Finish\.{card}\]', offset), timeout=12)
        if len(winners) == len(seats):
            break
    assert len(winners) == len(seats), 'All game instances must reach native battle rewards'

    def matching_rewards():
        digests = [seat.match(r'Rewards\.FixtureDigest value=(\w+)', offsets[seat]) for seat in seats]
        return digests[0] if digests[0] and len(set(digests)) == 1 else None

    return pulse_until('identical native reward snapshot on all peers', seats, 'dump_reward_fixture', matching_rewards)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--game', required=True, type=Path)
    parser.add_argument('--template', required=True, type=Path)
    parser.add_argument('--out', required=True, type=Path)
    parser.add_argument('--relay', type=Path, help='Standalone managed relay DLL. Omit for direct LAN.')
    parser.add_argument('--cut', action='store_true', help='Stop only the relay in the first battle')
    args = parser.parse_args()
    if args.cut and not args.relay:
        parser.error('--cut requires --relay')
    output = args.out.resolve()
    output.mkdir(parents=True)
    host = Seat(output / 'host', args.game.resolve(), args.template, 'host')
    client = Seat(output / 'guest', args.game.resolve(), args.template, 'client')
    seats = [host, client]
    build = json.loads((args.game / 'release_info.json').read_text(encoding='utf-8-sig'))
    report = {'game': f"{build['version']} / {build['commit']}", 'mode': 'relay' if args.relay else 'direct',
              'sameWindowsMachine': True, 'ordinaryLanMenu': True, 'realSteam': False}

    try:
        with ExitStack() as processes:
            with new_socket() as host_probe, new_socket() as guest_probe:
                host_port = host_probe.getsockname()[1]
                guest_port = guest_probe.getsockname()[1] if args.relay else host_port
            if args.relay:
                binary = args.relay.resolve()
                relay = processes.enter_context(Process(binary, output, 'relay', 'serve', output / 'tickets',
                                                        '127.0.0.1', 0))
                relay.wait(r'listening=127\.0\.0\.1:\d+')
                room = create_room(relay)
                for role, verb, port in (('host', 'host', host_port), ('guest', 'join', guest_port)):
                    bridge = processes.enter_context(Process(binary, output, role, verb, room / f'{role}.ticket', port))
                    bridge.wait('relayReady role=' + role.title())

            for seat in seats:
                seat.start()
            for seat in seats:
                configure_display_name(seat)
            open_lobby(host, client, host_port, '127.0.0.1', '127.0.0.1', guest_port, report, False)
            start_combat(host, [client])
            verify_bookmark(client, '127.0.0.1', guest_port)
            offsets = {seat: len(seat.log()) for seat in seats}

            if args.cut:
                report['relayCountersBeforeStop'] = stats(relay, room)
                assert all(n > 0 for n in report['relayCountersBeforeStop'].values())
                relay.stop()
                assert relay.process.returncode == 0
                wait_for('host enters combat recovery after only the relay stops', lambda: host.match(
                    r'HostPauseBarrier\.Engaged .*combatPaused=True execPaused=True', offsets[host]), timeout=55)
                report['combatPausedAfterRelayStopped'] = True
            else:
                report['matchingFirstBattleRewardDigest'] = fight_to_rewards(seats, offsets)
                if args.relay:
                    report['relayCounters'] = stats(relay, room)
                    assert all(n > 0 for n in report['relayCounters'].values())
    except Exception as exc:
        report['error'] = str(exc)
        raise
    finally:
        for seat in reversed(seats):
            seat.stop()
        logs = [path.read_text(encoding='utf-8-sig', errors='replace') for path in output.rglob('m0_*.log')]
        report['stateDivergence'] = sum(log.count('StateDivergence') for log in logs)
        report['modErrors'] = count_mod_errors(output, logs)
        (output / 'report.json').write_text(json.dumps(report, indent=2) + '\n', encoding='utf-8')
    assert report['stateDivergence'] == report['modErrors'] == 0
    print(json.dumps(report))


if __name__ == '__main__':
    main()
