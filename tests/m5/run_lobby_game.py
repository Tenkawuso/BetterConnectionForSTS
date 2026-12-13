"""Exercise the M5-B game menu and M4 seat recovery in isolated Windows processes."""

import argparse
from contextlib import ExitStack
import json
import re
import time
from pathlib import Path
import shutil
import sys
from threading import Event

from recovery_series import recovery_series
from continuous import NetworkProfile, drive
from test_lobby import launch, request
from test_private_invite import export_host_bundle, export_invitation, launch_private
from test_relay import new_socket
from run_game import fight_to_rewards

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / 'm4'))
from run_m4_menu_smoke import (Seat, UdpRelay, configure_display_name, count_mod_errors, pulse_until,
                              start_combat, verify_recovered_combat_state, verify_udp_binding, wait_for)


def start_after_preloading(seat):
    console = seat.folder / 'console.log'
    offset = console.stat().st_size if console.exists() else 0
    seat.start()

    def ready():
        if seat.process.poll() is not None:
            raise RuntimeError(f'{seat.role} exited during startup ({seat.process.returncode})')
        with console.open('rb') as stream:
            stream.seek(offset)
            return b"Preloading 'Common' Complete:" in stream.read()

    wait_for(f'{seat.role} common game assets', ready)


def exercise_shop(seats, report, mode):
    host, guest, *others = seats
    offsets = {s: len(s.log()) for s in seats}
    host.send('lobby_seed M3B2MAT2P')
    for s in seats[1:]:
        s.send('lobby_ready SILENT')
    time.sleep(.6)
    host.send('lobby_ready IRONCLAD')
    pulse_until('opening map', seats, 'dump_lobby', lambda: all(
        s.match(rf'Run\.Roster count={len(seats)} room=Map ', offsets[s]) for s in seats))
    for s in seats:
        s.send('vote_shop_fixture')
    pulse_until('merchant fixture', seats, 'dump_run_progress', lambda: all(
        s.match(r'Run\.Progress .*room=MerchantRoom', offsets[s]) for s in seats))
    def probe(s, expected):
        marker = len(s.log())
        return pulse_until(expected, [s], 'map_probe', lambda: s.match(r'Map\.Probe coord=(.*?) gen=(\d+) ' + expected, marker))
    def leave(s):
        marker = len(s.log())
        pulse_until('native shop proceed', [s], 'shop_exit_ui', lambda: s.match('Shop.ExitClick', marker))
        return probe(s, 'open=True travel=True allowed=True')
    state = leave(host)
    report['shopLocationAndGeneration'] = state
    host.send('map_click_ui')
    probe(host, 'open=True travel=True allowed=True votes=1')
    if mode == 'reconnect':
        guest.send('disconnect')
        wait_for('shop guest disconnected', lambda: host.match(r'HostPauseBarrier\.Engaged'))
        guest.stop()
        start_after_preloading(guest)
        guest.send('press_rejoin_button')
        wait_for('shop restored', lambda: guest.match(r'Shop\.Hydrated'))
        wait_for('shop barrier lifted', lambda: host.match(r'Shop\.HostReconciled .*released=True'))
        assert 'Shop.LegacyInventoryVerification' not in host.log()
        report['shopRejoined'] = True
    if mode == 'busy':
        host.send('shop_hold_fixture')
        wait_for('held native transaction', lambda: host.match('Shop.FixturePurchaseHeld'))
    offsets = {s: len(s.log()) for s in seats}
    for i, s in enumerate(seats[1:], 1):
        guest_state = leave(s)
        assert guest_state == state
        if i == 1:
            report['guestBeforeVote'] = probe(s, 'open=True travel=True allowed=True votes=1')
        s.send('map_click_ui')
        if i < len(seats)-1:
            probe(host, f'open=True travel=True allowed=True votes={i+1}')

    def moves(s):
        console = (s.folder / 'console.log').read_text(encoding='utf-8-sig', errors='replace')
        return re.findall(r'Completed execution of action MoveToMapCoordAction \d+ MapCoord (\(\d+, \d+\))', console)

    if mode == 'busy':
        wait_for('all votes counted during transaction', lambda: host.match('Shop.TravelDeferred', offsets[host]))
        # Hold for several 50 ms retries, then require a fresh response from the game thread.
        time.sleep(.5)
        marker = len(host.log())
        pulse_until('host is still in the shop', [host], 'dump_run_progress',
                    lambda: host.match(r'Run\.Progress .*room=MerchantRoom', marker), timeout=5)
        assert 'Shop.TravelResumed' not in host.log()[offsets[host]:]
        assert all(len(moves(s)) == 1 for s in seats)
        report['stayedInShopWhileBusy'] = True
        host.send('shop_release_fixture')
        wait_for('exactly one resumed move', lambda: host.match('Shop.TravelResumed', offsets[host]))
        report['travelDeferred'] = True
    pulse_until('native move settles', seats, 'dump_run_progress', lambda: all(
        s.match(r'Run\.Progress .*room=(?!MerchantRoom|MapRoom)\w+', offsets[s]) for s in seats))
    wait_for('two native moves per seat', lambda: all(len(moves(s)) >= 2 for s in seats))
    report['moves'] = [moves(s) for s in seats]
    assert all(m == moves(host) and len(m) == 2 and m[0] != m[1] for m in report['moves'])
    report['shopExitPassed'] = True

def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--game', required=True, type=Path)
    parser.add_argument('--template', required=True, type=Path)
    parser.add_argument('--relay', required=True, type=Path)
    parser.add_argument('--out', required=True, type=Path)
    parser.add_argument('--uninterrupted', action='store_true')
    parser.add_argument('--players', type=int, choices=(2, 3, 5, 8), default=2)
    parser.add_argument('--recovery-series', action='store_true', help='20 consecutive combat recovery trials on 8 seats')
    parser.add_argument('--continuous-seconds', type=int, help='Drive normal play until game over or this limit')
    parser.add_argument('--weak', choices=('light','heavy'), help='Apply M3 impairment during continuous play')
    parser.add_argument('--input-interval', type=int, choices=range(1, 6),
                        help='Optional seconds between alternating decisions in two-player continuous runs')
    parser.add_argument('--network-seed', type=int, default=20261205)
    parser.add_argument('--shop', choices=('normal', 'reconnect', 'busy'))
    parser.add_argument('--private', action='store_true', help='Import invitations and exercise pinned HTTPS')
    parser.add_argument('--invited', action='store_true')
    parser.add_argument('--verify-rtt', action='store_true')
    parser.add_argument('--reverse-rejoin', action='store_true', help='Also recover two guests in reverse order')
    parser.add_argument('--stall-first-host-route', action='store_true', help='Block the first host bridge until the others connect')
    parser.add_argument('--expect-unsupported-publish', action='store_true', help='Check the response of an older two-seat directory')
    parser.add_argument('--checkpoint', choices=('primary', 'backup'))
    parser.add_argument('--restart-checkpoint-relay', action='store_true')
    parser.add_argument('--stale-checkpoint-ticket', action='store_true',
                        help='Install a stale ticket and rotate the invitation after checkpoint publication')
    parser.add_argument('--rotate-checkpoint-ticket', action='store_true',
                        help='Replace the isolated publisher ticket before checkpoint reopen')
    args = parser.parse_args()
    if not __debug__:
        parser.error('acceptance requires Python assertions; remove -O or PYTHONOPTIMIZE')
    if args.recovery_series and (args.players != 8 or not args.private or args.continuous_seconds is not None or
            args.verify_rtt or args.shop or args.checkpoint or args.reverse_rejoin or args.uninterrupted or
            args.expect_unsupported_publish or args.stall_first_host_route):
        parser.error('--recovery-series requires a separate eight-seat --private run')
    if args.invited and args.players > 5:
        parser.error('the InvitedUsers policy fixture caps rooms at five; omit --invited for eight')
    if args.continuous_seconds is not None and (args.continuous_seconds < 1 or not args.private or args.shop or
            args.checkpoint or args.reverse_rejoin or args.verify_rtt or args.expect_unsupported_publish or
            args.uninterrupted or args.stall_first_host_route or args.restart_checkpoint_relay):
        parser.error('--continuous-seconds needs a separate positive-duration --private run')
    if args.input_interval and (args.players != 2 or not args.continuous_seconds):
        parser.error('--input-interval requires a two-player continuous run')
    if args.weak and (not args.continuous_seconds or args.players != (2 if args.weak == 'light' else 8)):
        parser.error('light requires 2 players; heavy requires 8; both require --continuous-seconds')
    profile = NetworkProfile(args.weak, args.network_seed) if args.weak else None
    if args.shop and (args.uninterrupted or args.verify_rtt or args.reverse_rejoin or args.checkpoint or
                      args.restart_checkpoint_relay or args.expect_unsupported_publish):
        parser.error('--shop is a separate run and cannot replace a requested combat or checkpoint check')
    if args.invited and not args.private:
        parser.error("--invited requires --private")
    if args.verify_rtt and (not args.private or args.uninterrupted):
        parser.error('--verify-rtt requires a private recovery run')
    if args.checkpoint and (args.uninterrupted or args.expect_unsupported_publish):
        parser.error('the selected fixture would skip the checkpoint')
    if args.rotate_checkpoint_ticket and args.stale_checkpoint_ticket:
        parser.error('choose one checkpoint ticket scenario')
    if (args.rotate_checkpoint_ticket or args.stale_checkpoint_ticket) and (not args.restart_checkpoint_relay or args.invited):
        parser.error('ticket rotation requires a checkpoint relay restart in authorized-host mode')
    if args.restart_checkpoint_relay and (not args.private or not args.checkpoint or args.players < 3):
        parser.error('node restart needs a private multi-seat checkpoint run')
    if args.reverse_rejoin and (args.players < 5 or args.uninterrupted):
        parser.error('--reverse-rejoin requires five players and recovery')
    if (args.stall_first_host_route or args.expect_unsupported_publish) and (not args.private or args.players < 3):
        parser.error('the host startup checks require a private multiplayer room')
    folder = args.out.resolve()
    folder.mkdir(parents=True)
    host = Seat(folder / 'host', args.game.resolve(), args.template, 'host')
    guest = Seat(folder / 'guest', args.game.resolve(), args.template, 'client')
    guests = [guest] + [Seat(folder / f'guest{i}', args.game.resolve(), args.template, 'client')
                        for i in range(2, args.players)]
    seats = (host,) if args.expect_unsupported_publish else (host, *guests)
    build = json.loads((args.game / 'release_info.json').read_text(encoding='utf-8-sig'))
    report = {'game': f"{build['version']} / {build['commit']}",
              'sameWindowsMachine': True, 'ordinaryGameMenu': True, 'realSteam': False,
              'players': args.players}
    drop_pongs = Event()
    stall_host = Event()
    if args.stall_first_host_route:
        stall_host.set()
    blocked_route = None

    def drop_packet(data):
        nonlocal blocked_route
        if stall_host.is_set() and data[:6] == b'BCR\x01\x01\x01':
            if blocked_route is None:
                blocked_route = data[6:22]
            return data[6:22] == blocked_route
        return drop_pongs.is_set() and data[:5] == b'BCR\x01\x08'

    invite_files = []
    secrets_seen = []
    try:
        with ExitStack() as cleanup:
            binary = args.relay.resolve()
            state = folder / 'private'
            context = access = None
            advertised_relay_port = 0
            if args.private:
                if args.verify_rtt or args.stall_first_host_route or profile:
                    with new_socket() as udp_probe:
                        udp_port = udp_probe.getsockname()[1]
                    delay = 0.06 if args.verify_rtt else 0
                    udp_delay = UdpRelay('127.0.0.1', udp_port, delay_seconds=delay, drop_packet=drop_packet,
                                         schedule=profile.schedule if profile else None)
                    cleanup.callback(udp_delay.close)
                    advertised_relay_port = udp_delay.port
                    relay, directory_port, relay_port, context = launch_private(
                        binary, folder, udp=udp_port, advertised_port=advertised_relay_port, invited=args.invited)
                    if args.verify_rtt:
                        report['udpDelayEachWayMs'] = 60
                else:
                    relay, directory_port, relay_port, context = launch_private(binary, folder, invited=args.invited)
                cleanup.enter_context(relay)
                address = f'https://127.0.0.1:{directory_port}'
                servers = host.game / 'mods/BetterConnectionForSts/servers'
                servers.mkdir(exist_ok=True)
                assert not list(servers.glob('*.m5invite')), 'use an isolated mod copy without invitations'
                invalid = servers / '00-invalid.m5invite'
                valid = servers / '01-private.m5invite'
                invite_files.extend((invalid, valid))
                exported_invitation, exported_ticket = export_host_bundle(binary, state, folder / 'host-bundle', directory_port)
                shutil.copyfile(exported_invitation, valid)
                invitation = json.loads(valid.read_text(encoding='utf-8'))
                access = invitation['accessKey']
                secrets_seen.append(access)
                invalid.write_text(json.dumps({**invitation, 'fingerprint': '00' * 32}), encoding='utf-8')
            else:
                relay, address, _ = launch(binary, folder)
                cleanup.enter_context(relay)
            def rooms():
                return request(address, '/rooms', context=context, access=access)

            with new_socket() as probe:
                game_port = probe.getsockname()[1]
            for seat in seats:
                start_after_preloading(seat)
                configure_display_name(seat)
                seat.send('m4_menu m5_check_empty_fields')
                wait_for('directory address, room name and publish key start empty',
                         lambda: seat.match(r'M5\.EmptyFields=True'))
                if not args.private:
                    seat.send(f'm4_menu m5_service {address}')
                seat.send('m4_menu m5_open')
                if args.private:
                    wait_for('menu refuses invitation with wrong server fingerprint',
                             lambda: seat.match(r'M5\.MenuRequestFailed type=HttpRequestException'))
                    assert not seat.match(r'M5\.ListLoaded')
                    seat.send('m4_menu m5_publish_key ' + 'ab' * 32)
                    seat.send('m4_menu m5_select 1')
                    seat.send('m4_menu m5_check_publish_key')
                    wait_for('server selection clears the existing publish key',
                             lambda: seat.match(r'M5\.PublishKeyEmpty=True'))
                wait_for(f'{seat.role} renders the directory', lambda: seat.match(r'M5\.ListLoaded count=0'))
            if args.private:
                report['wrongServerFingerprintRejected'] = True
                report['selectedPinnedDirectoryFromInvitation'] = True
            report['emptyMenuFields'] = True
            if args.invited:
                def check_controls(expected):
                    marker = len(host.log())
                    host.send('m4_menu m5_check_controls')
                    wait_for('directory controls: ' + expected, lambda: host.match('M5.Controls ' + expected, marker))

                check_controls('disabled=False defaultTitle=False eight=False')
                host.send('m4_menu m5_publish')
                marker = len(host.log())
                wait_for('automatic reload after missing room name', lambda: host.match(r'M5\.ListLoaded count=0 .* automatic=True', marker))
                check_controls('disabled=False defaultTitle=False eight=False namePrompt=True')
                marker = len(host.log())
                valid.write_text(json.dumps({**invitation, 'accessKey': '00' * 32}), encoding='utf-8')
                try:
                    host.send('m4_menu m5_refresh')
                    wait_for('manual reload rejects invalidated invitation', lambda:
                             host.match(r'M5\.MenuRequestFailed type=HttpRequestException', marker))
                    check_controls('disabled=True defaultTitle=True eight=True')
                    host.send('m4_menu m5_select 2')
                    check_controls('disabled=False defaultTitle=True eight=True')
                finally:
                    shutil.copyfile(exported_invitation, valid)
                marker = len(host.log())
                host.send('m4_menu m5_select 1')
                wait_for('restore friend server', lambda: host.match(r'M5\.ListLoaded count=0 invited=True', marker))
                report['refreshAndServerSwitchControls'] = True
            host.send('m4_menu m5_name Integration room')
            host.send(f'm4_menu m5_port {game_port}')
            publish_key = (folder / 'private/publish.ticket').read_text(encoding='utf-8').strip()
            if args.invited:
                assert not list(servers.glob("*.ticket"))
                assert host.match(r'M5\.ListLoaded count=0 invited=True')
                report['invitationOnlyHost'] = True
            elif args.private:
                credential = servers / exported_ticket.name
                assert not credential.exists(), 'use an isolated mod copy without publish credentials'
                invite_files.append(credential)
                shutil.copyfile(exported_ticket, credential)
                offset = len(host.log())
                host.send('m4_menu m5_select 0')
                host.send('m4_menu m5_check_publish_key')
                wait_for('publish ticket is absent on a server with a different pin',
                         lambda: host.match(r'M5\.PublishKeyEmpty=True', offset))
                wait_for('wrong pin request has completed',
                         lambda: host.match(r'M5\.MenuRequestFailed type=HttpRequestException', offset))
                offset = len(host.log())
                host.send('m4_menu m5_select 1')
                host.send('m4_menu m5_check_publish_key')
                wait_for('matching server fills the publish key',
                         lambda: host.match(r'M5\.PublishKeyEmpty=False', offset))
                wait_for('matching server refresh has completed',
                         lambda: host.match(r'M5\.ListLoaded count=0', offset))
                report['publishTicketAutofilledForMatchingServer'] = True
            else:
                host.send(f'm4_menu m5_publish_key {publish_key}')
            host.send(f'm4_menu m5_capacity {args.players}')
            host.send('m4_menu m5_publish')
            if args.expect_unsupported_publish:
                wait_for('older directory reports multiplayer publishing is unsupported',
                         lambda: host.match(r'M5\.HostProtocolUnsupported'))
                assert rooms() == []
                report['olderDirectoryRejectedMultiplayer'] = True
                return
            if args.stall_first_host_route:
                wait_for('other host bridges connect while the first is blocked',
                         lambda: host.match(r'M5\.HostRouteReady'))
                wait_for('internal timeout only affects the blocked bridge',
                         lambda: host.match(r'M5\.HostRouteStartupFailed error=TimeoutException'))
                assert rooms() == []
                stall_host.clear()
                report['otherHostBridgesStartedWhileFirstBlocked'] = True
            wait_for('host bridge ready and publicly listed', lambda: host.match(r'M5\.RoomPublished'))
            verify_udp_binding(host, '127.0.0.1', game_port)
            listing, = rooms()
            assert listing['capacity'] == args.players
            assert listing['protocol'] == ('m5-c3' if args.players > 2 else 'm5-b5')
            fields = {'id', 'name', 'game', 'protocol', 'players', 'capacity'}
            if args.players > 2:
                fields.add('available')
            if 'ascension' in listing:
                fields.add('ascension')
            if args.invited:
                report['ascension'] = listing['ascension']
            assert set(listing) == fields
            offset = len(host.log())
            host.send('m4_menu m5_drop_bridge')
            wait_for('host learns its active bridge stopped', lambda: host.match(r'M5\.HostBridgeStopped', offset))
            wait_for('room returns after a new host bridge is ready', lambda: host.match(r'M5\.RoomPublished', offset))
            assert host.match(r'M5\.HostRouteReady', offset) and rooms()[0]['id'] == listing['id']
            report['hostBridgeRecoveredBeforeRelisting'] = True
            host.send('m4_menu m5_withdraw')
            wait_for('explicit native unlist action removes room', lambda: rooms() == [])
            offset = len(host.log())
            host.send('m4_menu m5_withdraw')
            wait_for('host explicitly lists the same room again', lambda: host.match(r'M5\.RoomPublished', offset))
            assert rooms()[0]['id'] == listing['id']
            report['publishedUnlistedAndRelisted'] = True

            initial_routes = {}
            for index, client in enumerate(guests, 2):
                offset = len(client.log())
                client.send('m4_menu m5_refresh')
                wait_for('guest sees the listed room', lambda: client.match(r'M5\.ListLoaded count=1 .* automatic=False', offset))
                if args.invited and index == 2:
                    client.send('m4_menu m5_select_room')
                    wait_for('selection retained through automatic refresh', lambda:
                             client.match(r'M5\.ListLoaded count=1 invited=True resume=False selected=1 automatic=True', offset))
                    report['autoRefreshKeptSelection'] = True
                client.send('m4_menu m5_join')
                initial_routes[client] = wait_for('guest joins listed room through its own relay route', lambda:
                    client.match(r'M5\.GuestRouteBound route=(\w+) port=(\d+)'))
                wait_for('directory counts each guest once', lambda: rooms()[0]['players'] == index)
            first_route, first_port = initial_routes[guest]
            assert len({route for route, _ in initial_routes.values()}) == len(guests)
            wait_for('native lobby has all requested players',
                     lambda: host.match(rf'Lobby\.Roster .*count={args.players}\b'))
            report['independentGuestRoutes'] = len(guests)
            assert int(first_port) != game_port
            if args.verify_rtt:
                report['lobbyRelayRttMs'] = visible_relay_rtt(guest)
                drop_pongs.set()
                relay_label(guest, r'visible=True label=(?:Relay latency|中继延迟) — ms')
                report['expiredRttCleared'] = True
                drop_pongs.clear()
                visible_relay_rtt(guest)
            if args.shop:
                exercise_shop(seats, report, args.shop)
                return
            start_combat(host, guests)
            other_offsets = {client: len(client.log()) for client in guests[1:]}
            host_before_cut = len(host.log())
            tickets = {client: wait_for('M4 assigns original seat', lambda: client.match(
                       r'Client\.ReceivedSeatTicket netId=(\d+) seat=(\d+) gen=(\d+)')) for client in guests}
            net_id, seat_id, _ = tickets[guest]
            assert {int(ticket[1]) for ticket in tickets.values()} == set(range(1, args.players))
            wait_for('automatic unlist when the battle begins', lambda: rooms() == [])
            if args.continuous_seconds or args.recovery_series:
                if args.recovery_series:
                    recovery_series(seats, tickets, initial_routes, report, folder, wait_for, pulse_until)
                else:
                    drive(seats, folder, report, args.continuous_seconds, profile, args.input_interval)
                    for seat in seats:
                        log = seat.log()
                        if 'HostPauseBarrier.Engaged' in log or 'Client.TransportDisconnected' in log:
                            raise RuntimeError('continuous session interrupted by disconnect')
                counts = {route: traffic(relay, route) for route, _ in initial_routes.values()}
                report['guestRoutesWithTraffic'] = counts
                report['relayTraffic'] = {key: sum(route[key] for route in counts.values())
                                          for key in next(iter(counts.values()))}
                if profile and not profile.count:
                    raise RuntimeError('no data packets crossed the impairment proxy')
                return
            if args.uninterrupted:
                report['matchingFirstBattleRewardDigest'] = fight_to_rewards(seats, {seat: len(seat.log()) for seat in seats})
                report['relayTraffic'] = traffic(relay)
                return
            guest.send('play_card SURVIVOR')
            wait_for('native discard choice waits on host', lambda: host.match(
                rf'CardSelectCmd\.FromHand\.Start netId={net_id} source=CARD\.SURVIVOR'))
            choice_id, candidates = wait_for('host records the interrupted discard candidates', lambda: host.match(
                rf'PendingChoice\.Captured netId={net_id} choiceId=(\d+) card=CARD\.SURVIVOR#.* candidates=\[([^\]]+)\]'))
            guest.send('disconnect')
            wait_for('host waits for original seat', lambda: host.match(rf'HostPauseBarrier\.Engaged playerId={net_id}\b'))
            if args.verify_rtt:
                relay_label(guest, r'visible=False label=$')
                report['disconnectedRttHidden'] = True
                drop_pongs.set()
            guest.stop()
            if args.private:
                relay.command('rotate-invites')
                relay.wait(r'^lobbyAccessRotated$')
                replacement = servers / 'rotated.m5invite'
                invite_files.append(replacement)
                rotated = export_invitation(binary, state, replacement, directory_port)
                assert rotated['fingerprint'] == invitation['fingerprint'] and rotated['accessKey'] != access
                access = rotated['accessKey']
                secrets_seen.append(access)
                replacement.replace(valid)
            start_after_preloading(guest)
            if args.invited:
                guest.send('m4_menu m5_open')
                wait_for('invalid invitation fails after restart', lambda:
                         guest.match(r'M5\.MenuRequestFailed type=HttpRequestException'))
                guest.send('m4_menu m5_select 1')
                wait_for('pinned directory offers prior seat while room is hidden', lambda:
                         guest.match(r'M5\.ListLoaded count=0 invited=True resume=True'))
                guest.send('m4_menu m5_resume')
                wait_for('rejoin through directory button', lambda: guest.match(r'M5\.DirectoryRejoinRequested'))
                report['directoryRejoin'] = True
            else:
                guest.send('press_rejoin_button')
            new_port, original_route = wait_for('fresh local bridge after restarting guest', lambda: guest.match(
                r'M5\.GuestRouteRefreshed port=(\d+) route=(\w+)'))
            assert new_port != first_port and original_route == first_route
            new_port = int(new_port)
            wait_for('old M4 seat authenticates and restores the pending choice', lambda: host.match(
                rf'Host\.ReceivedHydrationReady sender={net_id} .*pendingRestored=True'))
            wait_for('client reopens the same discard with all original candidates', lambda: guest.match(
                rf'Hydration\.ReopenPendingChoice choiceId={choice_id} candidates={len(candidates.split(","))}\b'))
            wait_for('host releases combat on both peers', lambda: guest.match(r'M4\.LanRecoveryStatus paused=False'))
            if args.verify_rtt:
                relay_label(guest, r'visible=True label=(?:Relay latency|中继延迟) — ms')
                report['newRouteRttStartsEmpty'] = True
                drop_pongs.clear()
                report['rejoinedRelayRttMs'] = visible_relay_rtt(guest)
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
            report['recoveredSeat'] = int(seat_id)
            report['pendingChoiceCandidateCount'] = len(candidates.split(','))
            if args.private:
                report['rejoinedWithRotatedInvitation'] = True
            report['firstCardCostOnce'] = True
            for client, offset in other_offsets.items():
                assert not client.match(r'Client\.TransportDisconnected|Client\.JoinStart|M5\.GuestRouteRefreshed', offset)
                assert client.match(r'M5\.GuestRouteBound route=(\w+) port=(\d+)') == initial_routes[client]
            if other_offsets:
                assert not host.match(r'M5\.HostRouteReady|M5\.HostBridgeStopped', host_before_cut)
                report['unaffectedGuestRoutes'] = len(other_offsets)
            if args.reverse_rejoin:
                rejoin_two_in_reverse(host, guests[-2:], tickets, initial_routes, seats, report)
            if args.checkpoint:
                def restart():
                    relay.stop()
                    if args.rotate_checkpoint_ticket:
                        secrets_seen.append(publish_key)
                        (state / 'publish.ticket').rename(state / 'old-publish.ticket')
                    replacement, _, _, _ = launch_private(binary, folder, name='restarted',
                                                            http=directory_port, udp=relay_port,
                                                            advertised_port=advertised_relay_port, invited=args.invited)
                    cleanup.enter_context(replacement)
                    if args.rotate_checkpoint_ticket:
                        _, updated = export_host_bundle(binary, state, folder / 'new-host-bundle', directory_port)
                        assert updated.name == credential.name and updated.read_bytes() != credential.read_bytes()
                        shutil.copyfile(updated, credential)
                        report['publisherTicketChanged'] = True
                    if args.stale_checkpoint_ticket:
                        import secrets
                        credential.write_text(secrets.token_hex(32), encoding='ascii')
                        report['staleTicketInstalled'] = True
                    return replacement

                def rotate_after_resume(node):
                    offset = len(host.log())
                    node.command('rotate-invites')
                    node.wait(r'^lobbyAccessRotated$')
                    wait_for('host retries while the invitation is stale',
                             lambda: host.match(r'M5\.HostAuthorizationRetryWarning', offset))
                    fresh = export_invitation(binary, state, replacement, directory_port)
                    secrets_seen.append(fresh['accessKey'])
                    replacement.replace(valid)
                    wait_for('host heartbeat recovers without closing bridges',
                             lambda: host.match(r'M5\.HostAuthorizationRestored', offset))
                    report['restoredHostSurvivedInviteRotation'] = True

                last_ports = {client: int(initial_routes[client][1]) for client in guests}
                last_ports[guest] = new_port
                relay = run_checkpoint(host, guests, tickets, last_ports, args.checkpoint, report, relay,
                                       restart if args.restart_checkpoint_relay else None,
                                       rotate_after_resume if args.stale_checkpoint_ticket else None)
            else:
                report['matchingFirstBattleRewardDigest'] = fight_to_rewards(seats, offsets)
            report['relayTraffic'] = traffic(relay)
            if args.players > 2 and not args.checkpoint:
                report['guestRoutesWithTraffic'] = {
                    route: traffic(relay, route) for route, _ in initial_routes.values()
                }
    except Exception as exc:
        report['error'] = str(exc)
        raise
    finally:
        for seat in reversed(seats):
            seat.stop()
        for invitation_file in invite_files:
            invitation_file.unlink(missing_ok=True)
        logs = [f.read_text(encoding='utf-8-sig', errors='replace') for f in folder.rglob('m0_*.log')]
        report['stateDivergence'] = sum(log.count('StateDivergence') for log in logs)
        report['modErrors'] = count_mod_errors(folder, logs)
        key_file = folder / 'private/publish.ticket'
        if key_file.is_file():
            private_key = key_file.read_text(encoding='utf-8').strip()
            logs_with_console = logs + [f.read_text(encoding='utf-8-sig', errors='replace')
                                        for f in folder.rglob('console.log')]
            report['publishCredentialInLogs'] = any(private_key in log for log in logs_with_console)
            report['invitationCredentialInLogs'] = any(key in log for key in secrets_seen for log in logs_with_console)
        (folder / 'report.json').write_text(json.dumps(report, indent=2) + '\n', encoding='utf-8')
        if 'error' not in report:
            assert report['stateDivergence'] == report['modErrors'] == 0
            assert not report.get('publishCredentialInLogs', False)
            assert not report.get('invitationCredentialInLogs', False)
            print(json.dumps(report))


def rejoin_two_in_reverse(host, guests, tickets, routes, all_seats, report):
    offsets = {seat: len(seat.log()) for seat in all_seats}
    for guest in guests:
        net_id = tickets[guest][0]
        guest.send('disconnect')
        wait_for('host waits for the disconnected guest',
                 lambda: host.match(rf'HostPauseBarrier\.Engaged playerId={net_id}\b', offsets[host]))
        wait_for('rejoin button appears on the native menu',
                 lambda: guest.match(r'Client\.RejoinButtonAvailable', offsets[guest]))

    order = []
    for index, guest in enumerate(reversed(guests)):
        net_id, seat_id, _ = tickets[guest]
        guest.send('press_rejoin_button')
        new_port, route = wait_for('guest refreshes its own relay route', lambda: guest.match(
            r'M5\.GuestRouteRefreshed port=(\d+) route=(\w+)', offsets[guest]))
        previous_route, previous_port = routes[guest]
        assert route == previous_route and new_port != previous_port
        wait_for('host validates recovery for the original seat', lambda: host.match(
            rf'Host\.ReceivedHydrationReady sender={net_id}\b', offsets[host]))
        order.append(int(seat_id))
        if index == 0:
            waiting_seat = tickets[guests[0]][1]
            wait_for('first recovery leaves the host paused for the other seat', lambda: host.match(
                rf'Host\.ReconcileOutcome status="Still paused waiting for: seat {waiting_seat}\b', offsets[host]))
            assert not host.match(r'HostPauseBarrier\.Released', offsets[host])
            assert not guest.match(r'M4\.LanRecoveryStatus paused=False', offsets[guest])

    for guest in guests:
        wait_for('host releases both original seats',
                 lambda: guest.match(r'M4\.LanRecoveryStatus paused=False', offsets[guest]))
        net_id = tickets[guest][0]
        action_offsets = {seat: len(seat.log()) for seat in all_seats}
        guest.send('play_card_ui STRIKE_SILENT')
        seq = wait_for('host accepts recovered seat action', lambda: host.match(
            rf'Host\.HandleRemoteAction sender={net_id} seq=(\d+) kind=PlayCard card=CARD\.STRIKE_SILENT',
            action_offsets[host]))
        action = wait_for('recovered seat pays one energy', lambda: guest.match(
            rf'Client\.ReceivedActionAck seq={seq} hostActionId=(\d+) .*dup=False energyAfter=2 hostSpendCount=\d+',
            action_offsets[guest]))
        for peer in all_seats:
            wait_for('every peer settles the recovered seat action', lambda: peer.match(
                rf'PlayCardAction\.Finish actionId={action}\b .*energyBefore=3 energyAfter=2', action_offsets[peer]))
            assert peer.log()[action_offsets[peer]:].count(f'PlayCardAction.Start actionId={action} ') == 1

    report['recoveredSeatsInReverse'] = order


def relay_label(guest, expected):
    offset = len(guest.log())
    return pulse_until('client relay latency label', [guest], 'check_relay_latency',
                       lambda: guest.match(r'M5\.RelayLatency ' + expected, offset), timeout=12)


def visible_relay_rtt(guest):
    value = int(relay_label(guest, r'visible=True label=(?:Relay latency|中继延迟) (\d+) ms'))
    assert 115 <= value < 650, f'Expected the 120 ms UDP round trip, got {value} ms'
    return value


def traffic(relay, route=None):
    offset = len(relay.log())
    relay.command('stats')
    prefix = rf'^room={route} .*' if route else ''
    counts = relay.wait(prefix + r'h2gPackets=([1-9]\d*) h2gBytes=([1-9]\d*) g2hPackets=([1-9]\d*) g2hBytes=([1-9]\d*)', offset=offset)
    return dict(zip(('h2gPackets', 'h2gBytes', 'g2hPackets', 'g2hBytes'), map(int, counts.groups())))


def run_checkpoint(host, guests, tickets, last_ports, mode, report, relay, restart, after_resume=None):
    checkpoint = host.data / 'runtime/host_checkpoint.json'
    host.send('save_checkpoint')
    wait_for('room entry checkpoint has a backup', checkpoint.with_suffix('.json.bak').exists)
    wait_for('room route linked to saved run', (host.data / 'runtime/m5-host.json').exists)
    for guest in guests:
        guest.stop()
    if mode == 'backup':
        host.stop()
        native = next(host.appdata.rglob('current_run_mp.save'))
        shutil.copyfile(native, native.with_suffix('.save.backup'))
        native.write_text('{synthetic corrupt native save', encoding='utf-8')
        checkpoint.write_text('{synthetic corrupt checkpoint', encoding='utf-8')
        start_after_preloading(host)
    else:
        offset = len(host.log())
        host.send('m4_return_to_menu')
        wait_for('host returns to native menu', lambda: host.match(r'Host\.CheckpointButtonAvailable', offset))
        if len(guests) > 1:
            host.stop()
            # Hide both mod copies only inside the stopped, isolated host fixture.
            native = next(host.appdata.rglob('current_run_mp.save'))
            original = native.read_bytes()
            hidden = []
            try:
                for path in (checkpoint, checkpoint.with_suffix('.json.bak')):
                    hidden.append((path, path.rename(path.with_name(path.name + '.fixture'))))
                start_after_preloading(host)
                host.send('m4_menu host 25565 4 127.0.0.1')
                wait_for('no matching checkpoint blocks creation', lambda: host.match(
                    r'M4\.LanHostBlocked unfinishedMultiplayerSave=True'))
                assert 'M4.ResumeUnavailable reason=noMatchingHostCheckpoint' in host.log()
                assert not host.match(r'Host\.CheckpointButtonAvailable|M4\.LanHostOpened|M5\.RoomPublished')
                assert native.read_bytes() == original
                report['missingCheckpointPreservedSave'] = True
            finally:
                host.stop()
                for path, temp in hidden:
                    temp.rename(path)
            start_after_preloading(host)

    if restart:
        relay = restart()
        report['relayRestartedAcrossCheckpoint'] = True

    first = guests[-1]
    start_after_preloading(first)
    if len(guests) > 1:
        pulse_until('guest is told to wait for the original host to reopen', [first], 'press_rejoin_button',
                    lambda: first.match(r'M5\.GuestWaitingForCheckpointHost'))
        report['guestWasToldToWaitForHost'] = True
    resume_offset = len(host.log())
    host.send('m4_resume')
    if mode == 'backup':
        wait_for('native UI displays backup position and confirmation',
                 lambda: host.match(r'M4\.LanBackupConfirmationShown'))
        host.send('m4_resume confirm')
    wait_for('checkpoint reuses the attached stable room', lambda: host.match(r'M5\.HostCheckpointRouteRestored', resume_offset))
    wait_for('host opened the expected checkpoint copy', lambda: host.match(
        rf'Host\.CheckpointReloadOpened .*usedBackup={mode == "backup"}\b', resume_offset))
    wait_for('reopened host authenticates each new relay route', lambda:
             host.log()[resume_offset:].count('M5.HostRouteReady') >= len(guests))
    if after_resume:
        after_resume(relay)
    recovered = []
    for guest in reversed(guests):
        if guest is not first:
            start_after_preloading(guest)
        guest.send('press_rejoin_button')
        port = int(wait_for('new bridge on checkpoint rejoin', lambda: guest.match(r'M5\.GuestRouteRefreshed port=(\d+)')))
        assert port != last_ports[guest]
        wait_for('M4 verifies the original player in checkpoint lobby',
                 lambda: guest.match(r'Client\.CheckpointLoadLobbyOpened'))
        recovered.append(int(tickets[guest][1]))
        guest.send('checkpoint_lobby_ready')
    host.send('checkpoint_lobby_ready')
    wait_for('M4 accepts all checkpoint seats', lambda: host.match(r'Host\.CheckpointRunLoaded ready=True'))
    seats = [host, *guests]
    pulse_until('restored checkpoint begins the same player round on all peers', seats, 'dump_run_progress',
                lambda: all(seat.match(r'Run\.Progress .*inCombat=True side=Player round=1 .*e=3 .*actionState=PlayPhase')
                            for seat in seats))
    for guest in guests:
        net_id = tickets[guest][0]
        offsets = {seat: len(seat.log()) for seat in seats}
        guest.send('play_card_ui STRIKE_SILENT')
        action = wait_for('the original seat plays a card in the restored run', lambda: host.match(
            rf'PlayCardAction\.Start actionId=(\d+) netId={net_id} card=CARD\.STRIKE_SILENT', offsets[host]))
        for seat in seats:
            wait_for(f'{seat.role} settles the checkpoint Strike', lambda: seat.match(
                rf'PlayCardAction\.Finish actionId={action}\b .*energyBefore=3 energyAfter=2', offsets[seat]))
            assert seat.log()[offsets[seat]:].count(f'PlayCardAction.Start actionId={action} ') == 1
    report['checkpointAfterHostExit'] = mode
    report['checkpointOriginalSeatsRecovered'] = recovered
    return relay


if __name__ == '__main__':
    main()
