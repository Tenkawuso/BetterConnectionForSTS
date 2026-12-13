"""Exercise the public LAN menu using two isolated Windows game processes."""

import argparse
import hashlib
import heapq
import json
import os
from pathlib import Path
import re
import select
import shutil
import socket
import subprocess
import threading
import time


def wait_for(description, check, timeout=45):
    end = time.monotonic() + timeout
    while time.monotonic() < end:
        if found := check():
            return found
        time.sleep(0.25)
    raise RuntimeError(f"Timed out waiting for {description}")


def count_mod_errors(output, logs):
    def mod_stack_errors(console):
        exceptions = re.findall(r'^(?:\[ERROR\]|ERROR:)\s+System\.[\w.]*Exception\b[^\n]*'
                                r'(?:\n(?!\[|ERROR:)[^\n]*)*', console, re.MULTILINE)
        return sum('at BetterConnection.' in stack or 'conversion to/from Variant: \'System.Threading.Tasks.Task\'' in stack
                   for stack in exceptions)

    return sum(log.count('[ERROR]') for log in logs) + sum(
        mod_stack_errors(path.read_text(encoding='utf-8-sig', errors='replace')) for path in output.rglob('console.log'))


class UdpRelay:
    def __init__(self, host_address, host_port, delay_seconds=0, drop_packet=None, schedule=None):
        self.client_facing = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        self.client_facing.bind(('127.0.0.1', 0))
        self.port = self.client_facing.getsockname()[1]
        self.host_endpoint = (host_address, host_port)
        self.upstream = {}
        self.downstream = {}
        self.blackout = threading.Event()
        self.stopping = threading.Event()
        self.dropped_packets = 0
        self.delay_seconds = delay_seconds
        self.drop_packet = drop_packet
        self.schedule = schedule
        self.thread = threading.Thread(target=self.forward, daemon=True)
        self.thread.start()

    def forward(self):
        pending = []
        serial = 0

        def deliver(route, payload, target):
            if target is None:
                route.send(payload)
            else:
                route.sendto(payload, target)

        while not self.stopping.is_set():
            while pending and pending[0][0] <= time.monotonic():
                _, _, route, payload, target = heapq.heappop(pending)
                try:
                    deliver(route, payload, target)
                except ConnectionResetError:
                    continue
            wait = min(0.05, max(0, pending[0][0] - time.monotonic())) if pending else 0.05
            ready, _, _ = select.select([self.client_facing, *self.downstream], [], [], wait)
            for route in ready:
                try:
                    if route is self.client_facing:
                        payload, client = route.recvfrom(65535)
                        if client not in self.upstream:
                            # A reconnect uses a new UDP source even while old datagrams remain in flight.
                            upstream = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
                            upstream.connect(self.host_endpoint)
                            self.upstream[client] = upstream
                            self.downstream[upstream] = client
                        destination, target = self.upstream[client], None
                    else:
                        payload = route.recv(65535)
                        destination, target = self.client_facing, self.downstream[route]
                    if self.blackout.is_set() or (self.drop_packet and self.drop_packet(payload)):
                        self.dropped_packets += 1
                        continue
                    delay = self.schedule(payload) if self.schedule else self.delay_seconds
                    if delay is None:
                        self.dropped_packets += 1
                    elif delay:
                        serial += 1
                        heapq.heappush(pending, (time.monotonic() + delay, serial, destination, payload, target))
                    else:
                        deliver(destination, payload, target)
                except ConnectionResetError:
                    # Windows can report an old UDP ICMP rejection after a fixture process has restarted.
                    continue

    def close(self):
        self.stopping.set()
        self.thread.join()
        self.client_facing.close()
        for upstream in self.downstream:
            upstream.close()


class Seat:
    def __init__(self, folder, game, template, role):
        self.folder = folder
        self.game = game
        self.role = role
        self.appdata = folder / 'appdata'
        self.data = folder / 'mod-data'
        self.command_file = self.data / 'control' / f'{role}.cmd'
        self.display_name = '试用房主' if role == 'host' else f'试用队友_{folder.name}'
        target = self.appdata / 'SlayTheSpire2/default/1'
        saves = target / 'modded/profile1/saves'
        saves.mkdir(parents=True)
        shutil.copyfile(template / 'settings.save', target / 'settings.save')
        shutil.copyfile(template / 'modded/profile1/saves/progress.save', saves / 'progress.save')
        self.process = None

    def start(self):
        if self.process is not None and self.process.poll() is None:
            raise RuntimeError(f'{self.role} is already running')
        self.command_file.unlink(missing_ok=True)
        env = {**os.environ, 'APPDATA': str(self.appdata), 'LOCALAPPDATA': str(self.appdata),
               'BC_M0_DATA_DIR': str(self.data)}
        with (self.folder / 'console.log').open('ab') as console:
            self.process = subprocess.Popen(
                [str(self.game / 'SlayTheSpire2.exe'), '--headless', '--force-steam=off',
                 '--bc-test-controls', f'--bc-role={self.role}'],
                cwd=self.game, env=env, stdout=console, stderr=subprocess.STDOUT,
                creationflags=subprocess.CREATE_NO_WINDOW,
            )
        wait_for(f'{self.role} main menu', lambda: self.match(r'M4\.LanMenuAvailable'))

    def stop(self):
        if self.process is not None and self.process.poll() is None:
            self.process.kill()
            self.process.wait(timeout=10)

    def log(self):
        if self.process is None:
            return ''
        for path in (self.data / 'logs').glob(f'm0_{self.role}_{self.process.pid}_*.log'):
            return path.read_text(encoding='utf-8-sig', errors='replace')
        return ''

    def match(self, pattern, since=0):
        if self.process.poll() is not None:
            raise RuntimeError(f'{self.role} exited ({self.process.returncode})')
        matches = re.findall(pattern, self.log()[since:], re.MULTILINE)
        return matches[-1] if matches else None

    def send(self, command):
        for _ in range(20):
            try:
                with self.command_file.open('ab') as stream:
                    stream.write((command + '\n').encode())
                return
            except PermissionError:
                time.sleep(0.05)
        raise RuntimeError(f'Could not deliver menu input to {self.role}')


def verify_udp_binding(host, bind_address, port):
    expected = f'{bind_address}:{port}'

    def observed():
        sockets = subprocess.run(['netstat', '-ano', '-p', 'UDP'], capture_output=True, text=True,
                                 errors='replace', check=True, creationflags=subprocess.CREATE_NO_WINDOW)
        return any(len(fields) >= 4 and fields[0] == 'UDP' and fields[1] == expected and
                   fields[-1] == str(host.process.pid) for line in sockets.stdout.splitlines()
                   if (fields := line.split()))

    wait_for(f'OS reports the game listening on UDP {expected}', observed, timeout=10)


def verify_bookmark(client, join_address, join_port):
    bookmark = client.data / 'runtime/bookmark_last.json'
    saved = json.loads(json.loads(bookmark.read_text(encoding='utf-8-sig'))['PayloadJson'])
    assert saved['HostIp'] == join_address and saved['HostPort'] == join_port, 'Bookmark did not preserve the join endpoint'


def configure_display_name(seat):
    seat.send(f'm4_menu name {seat.display_name}')
    saved_name = seat.data / 'lan-display-name.txt'
    wait_for('custom LAN name saved from the menu',
             lambda: saved_name.exists() and saved_name.read_text(encoding='utf-8') == seat.display_name)


def verify_nameplate(viewer, player):
    matches_before = viewer.log().count('M4.LanNameplate found=True')
    viewer.send(f'm4_menu check_name {player.display_name}')
    wait_for('custom LAN name rendered in the native lobby',
             lambda: viewer.log().count('M4.LanNameplate found=True') > matches_before)


def open_lobby(host, client, port, bind_address, join_address, join_port, report, exercise_errors):
    if exercise_errors:
        with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as occupied:
            if hasattr(socket, 'SO_EXCLUSIVEADDRUSE'):
                occupied.setsockopt(socket.SOL_SOCKET, socket.SO_EXCLUSIVEADDRUSE, 1)
            occupied.bind(('0.0.0.0', 0))
            occupied_port = occupied.getsockname()[1]
            host.send(f'm4_menu host {occupied_port}')
            wait_for('occupied port error', lambda: host.match(rf'M4\.LanHostFailed port={occupied_port}\b'))
        report['occupiedPortRejected'] = True

    host.send(f'm4_menu host {port} 4 {bind_address}')
    wait_for('LAN host menu lobby', lambda: host.match(rf'M4\.LanHostOpened port={port} capacity=4'))
    wait_for('real menu defaults to UDP 25565 and automatic listening',
             lambda: host.match(r'M4\.LanMenuDefaults port=25565 automatic=True'))
    verify_udp_binding(host, bind_address, port)
    report['osUdpBinding'] = f'{bind_address}:{port}'
    if exercise_errors:
        wrong_port = port - 1 if port > 1 else port + 1
        client.send(f'm4_menu join 127.0.0.1:{wrong_port}')
        wait_for('wrong address or port error', lambda: client.match(rf'M4\.LanJoinFailed port={wrong_port}\b'))
        client.send('m4_menu dismiss')
        report['wrongPortRejected'] = True
    client.send(f'm4_menu join {join_address}:{join_port}')
    wait_for('LAN client menu lobby', lambda: client.match(rf'M4\.LanClientOpened port={join_port}'))
    assert not (client.data / 'runtime/bookmark_last.json').exists(), 'A fresh lobby must not create a bookmark before its seat ticket'
    wait_for('native lobby shows both players', lambda: host.match(r'Lobby\.Roster .*count=2'))
    for viewer, player in ((host, host), (host, client), (client, host), (client, client)):
        verify_nameplate(viewer, player)
    report['menuLobby'] = True
    report['customNameplatesVisible'] = True
    report['joinedViaDifferentPort'] = join_port != port


def pulse_until(description, seats, command, check, timeout=32):
    def pulse():
        for seat in seats:
            seat.send(command)
        time.sleep(0.5)
        return check()

    return wait_for(description, pulse, timeout)


def verify_latency_displays(host, client, scope):
    def measured():
        readings = [seat.match(rf'Latency\.UI scope={scope} samples=1 unavailable=0 max=(\d+)\b')
                    for seat in (host, client)]
        if all(value is not None and 100 <= int(value) <= 600 for value in readings):
            return [int(value) for value in readings]

    return pulse_until(f'both native {scope} nameplates display the delayed link',
                       [host, client], 'check_latency', measured)


def start_combat(host, clients):
    seats = [host, *clients]
    offsets = {seat: len(seat.log()) for seat in seats}
    host.send('lobby_seed M3B2MAT2P')
    for client in clients:
        client.send('lobby_ready SILENT')
    time.sleep(0.6)
    host.send('lobby_ready IRONCLAD')
    pulse_until('native opening map', seats, 'dump_lobby',
                lambda: all(seat.match(rf'Run\.Roster count={len(seats)} room=Map ', offsets[seat]) for seat in seats))
    pulse_until('first combat selected from map', seats, 'map_pick_next',
                lambda: host.match(r'Host\.CheckpointSaved .*stage=RoomEntry\b', offsets[host]))
    pulse_until('first native combat turn on every instance', seats, 'dump_run_progress',
                lambda: all(seat.match(r'Run\.Progress .*inCombat=True side=Player round=1 .*e=3 .*actionState=PlayPhase',
                                       offsets[seat]) for seat in seats))


def verify_recovered_combat_state(host, client, net_id, offsets, energy, discarded_card):
    def matching_state():
        pattern = r'Snapshot\[ManualDump\].*? (round=\d+ side=Player .*enemies=.*)$'
        snapshots = [seat.match(pattern, offsets[seat]) for seat in (host, client)]
        if not snapshots[0] or snapshots[0] != snapshots[1]:
            return False
        return re.search(rf'P\({net_id}\):hp=\d+,e={energy},[^|]*?discard=\[[^\]]*{discarded_card}#', snapshots[0])

    pulse_until(f'both peers agree after {discarded_card} entered the discard pile',
                [host, client], f'dump_state {net_id}', matching_state)


def exercise_run(host, client, port, bind_address, join_address, join_port, report, backup):
    start_combat(host, [client])
    net_id = wait_for('client seat ticket', lambda: client.match(r'Client\.ReceivedSeatTicket netId=(\d+) seat=1 '))
    verify_bookmark(client, join_address, join_port)
    report['firstCombat'] = True
    checkpoint = host.data / 'runtime/host_checkpoint.json'
    wait_for('room checkpoint file', checkpoint.exists)
    host.send('save_checkpoint')
    wait_for('older checkpoint available', checkpoint.with_suffix('.json.bak').exists)

    survivor = pulse_until('Survivor in hand', [client], 'dump_state',
                          lambda: client.match(r'Snapshot\[ManualDump\].*round=1 side=Player .*hand=\[[^\]]*SURVIVOR#'))
    assert survivor
    client.send('play_card SURVIVOR')
    wait_for('native discard prompt', lambda: host.match(rf'CardSelectCmd\.FromHand\.Start netId={net_id} source=CARD\.SURVIVOR'))
    client.send('disconnect')
    wait_for('host paused for disconnected seat', lambda: host.match(rf'HostPauseBarrier\.Engaged playerId={net_id}\b'))
    client.stop()
    client.start()
    client.send('press_rejoin_button')
    wait_for('main menu rejoin uses saved endpoint', lambda: client.match(rf'Client\.JoinStart source=MainMenuRejoinLast onMenu=True port={join_port}'))
    wait_for('host accepts original seat', lambda: host.match(rf'Host\.SeatClaimVerified sender={net_id}\b'))
    wait_for('recovered discard selection accepted by host',
             lambda: host.match(rf'Host\.ReceivedHydrationReady sender={net_id} .*pendingRestored=True'))
    wait_for('host release reaches client', lambda: client.match(r'M4\.LanRecoveryStatus paused=False'))
    offsets = {seat: len(seat.log()) for seat in (host, client)}
    client.send('select_hand_card 0')
    discarded = wait_for('client completes its restored choice', lambda: client.match(
        r'Hydration\.PendingChoiceCompleted choiceId=\d+ chosen=\[(\w+)\]', offsets[client]))
    wait_for('host completes the same discard prompt', lambda: host.match(
        rf'CardSelectCmd\.FromHand\.Completed netId={net_id}\b', offsets[host]))
    verify_recovered_combat_state(host, client, net_id, offsets, 2, discarded)

    offsets = {seat: len(seat.log()) for seat in (host, client)}
    client.send('play_card STRIKE_SILENT')
    sequence = wait_for('host receives the new Strike from the restored seat', lambda: host.match(
        rf'Host\.HandleRemoteAction sender={net_id} seq=(\d+) kind=PlayCard card=CARD\.STRIKE_SILENT', offsets[host]))
    action = wait_for('client receives the settled Strike acknowledgement', lambda: client.match(
        rf'Client\.ReceivedActionAck seq={sequence} hostActionId=(\d+) .*dup=False energyAfter=1 hostSpendCount=2', offsets[client]))
    for seat in (host, client):
        wait_for(f'{seat.role} executes the acknowledged Strike', lambda: seat.match(
            rf'PlayCardAction\.Finish actionId={action}\b .*energyBefore=2 energyAfter=1', offsets[seat]))
    verify_recovered_combat_state(host, client, net_id, offsets, 1, 'STRIKE_SILENT')

    host_offsets = {seat: len(seat.log()) for seat in (host, client)}
    host.send('play_card_ui STRIKE_IRONCLAD')
    wait_for('host UI card play succeeds after client reconnect',
             lambda: host.match(r'Control\.UiPlayCard entry=STRIKE_IRONCLAD played=True via=NativeHandClick\b', host_offsets[host]))
    host_action = wait_for('host Strike PlayCardAction starts after client reconnect',
                           lambda: host.match(r'PlayCardAction\.Start actionId=(\d+) netId=1 card=CARD\.STRIKE_IRONCLAD\b', host_offsets[host]))
    for seat in (host, client):
        wait_for(f'{seat.role} settles host Strike after client reconnect', lambda: seat.match(
            rf'PlayCardAction\.Finish actionId={host_action}\b .*energyBefore=3 energyAfter=2', host_offsets[seat]))

    report['clientRestartAndDiscard'] = True
    report['hostUiPlayAfterClientReconnect'] = True

    client.stop()
    host.stop()
    if backup:
        # Supply a valid native backup and exercise both independent storage fallbacks.
        native_save = next(host.appdata.rglob('current_run_mp.save'))
        native_backup = native_save.with_suffix('.save.backup')
        shutil.copyfile(native_save, native_backup)
        native_save.write_text('{synthetic corrupt native save', encoding='utf-8')
        checkpoint.write_text('{synthetic corrupt checkpoint', encoding='utf-8')
    host.start()
    host.send('m4_resume')
    if backup:
        wait_for('backup confirmation shown', lambda: host.match(r'M4\.LanBackupConfirmationShown'))
        host.send('m4_resume confirm')
    wait_for('host checkpoint lobby opened on the saved port',
             lambda: host.match(rf'Host\.CheckpointReloadOpened .*usedBackup={backup} .*port={port}'))
    if backup:
        report['corruptNativePrimaryRecoveredFromBackup'] = True
    verify_udp_binding(host, bind_address, port)
    client.start()
    client.send('press_rejoin_button')
    wait_for('client reuses its saved join port after host restart',
             lambda: client.match(rf'Client\.JoinStart source=MainMenuRejoinLast onMenu=True port={join_port}'))
    wait_for('client native load lobby', lambda: client.match(r'Client\.CheckpointLoadLobbyOpened'))
    verify_bookmark(client, join_address, join_port)
    verify_nameplate(host, client)
    verify_nameplate(client, host)
    report['customNameplatesPreservedAfterRestart'] = True
    pulse_until('both restored lobby nameplates show fresh latency', [host, client], 'check_latency',
                lambda: all(seat.match(r'Latency\.UI scope=lobby samples=1 unavailable=0')
                            for seat in (host, client)))
    report['checkpointLobbyLatencyVisible'] = True
    client.send('checkpoint_lobby_ready')
    host.send('checkpoint_lobby_ready')
    wait_for('host checkpoint resumes on the same port', lambda: host.match(r'Host\.CheckpointRunLoaded ready=True'))
    pulse_until('restored room reaches the player turn', [client], 'dump_run_progress',
                lambda: client.match(r'Run\.Progress .*inCombat=True side=Player round=1 .*e=3'))
    pulse_until('checkpoint client sends one native combat action', [client], 'advance_step',
                lambda: client.match(r'Run\.Step playCard entry=\w+'))
    action = wait_for('first operation after checkpoint receives a nonduplicate acknowledgement',
                      lambda: client.match(r'Client\.ReceivedActionAck seq=\d+ hostActionId=(\d+) .*dup=False energyAfter=[0-3] hostSpendCount=1'))
    wait_for('host actually finishes the acknowledged card',
             lambda: host.match(rf'PlayCardAction\.Finish actionId={action}\b .*energyBefore=3 energyAfter=[0-3]'))

    host_ckpt_offsets = {seat: len(seat.log()) for seat in (host, client)}
    host.send('play_card_ui STRIKE_IRONCLAD')
    wait_for('host UI card play succeeds after checkpoint resume',
             lambda: host.match(r'Control\.UiPlayCard entry=STRIKE_IRONCLAD played=True via=NativeHandClick\b', host_ckpt_offsets[host]))
    ckpt_host_action = wait_for('host Strike PlayCardAction starts after checkpoint resume',
                                lambda: host.match(r'PlayCardAction\.Start actionId=(\d+) netId=1 card=CARD\.STRIKE_IRONCLAD\b', host_ckpt_offsets[host]))
    for seat in (host, client):
        wait_for(f'{seat.role} settles host Strike after checkpoint resume', lambda: seat.match(
            rf'PlayCardAction\.Finish actionId={ckpt_host_action}\b .*energyBefore=3 energyAfter=2', host_ckpt_offsets[seat]))

    rest_offsets = {seat: len(seat.log()) for seat in (host, client)}
    host.send('enter_rest_fixture')
    client.send('enter_rest_fixture')
    pulse_until('both instances enter rest site', [host, client], 'dump_rest_fixture',
                lambda: host.match(r'RestSite\.FixtureSeat .*options=', rest_offsets[host]) and
                client.match(r'RestSite\.FixtureSeat .*options=', rest_offsets[client]))
    smith_cancel_offset = len(host.log())
    host.send('rest_smith_cancel_fixture')
    wait_for('host cancels smith option cleanly without locking rest choices',
             lambda: host.match(r'RestSite\.SmithCancelTest result=False remainingOptions=[1-9]\d*\b', smith_cancel_offset))
    smith_done_offset = len(host.log())
    host.send('rest_smith_upgrade_fixture')
    wait_for('host completes smith upgrade and enables map travel',
             lambda: host.match(
                 r'RestSite\.SmithCompleteTest result=True remainingOptions=0 proceedEnabled=True mapTravelEnabled=True\b',
                 smith_done_offset))
    map_open_offset = len(host.log())
    host.send('dump_map_travel_fixture open')
    wait_for('opened map keeps next step travelable after smith',
             lambda: host.match(r'Map\.TravelState open=True travelEnabled=True travelablePoints=[1-9]\d*', map_open_offset))

    report['hostUiPlayAfterCheckpointResume'] = True
    report['restSiteSmithCancelThenUpgradeEnablesMap'] = True
    report['checkpointResumeOnSamePort'] = 'backup' if backup else 'primary'
    report['checkpointRestoredUdpBinding'] = True
    report['savedJoinEndpointReused'] = True
    report['firstActionAfterCheckpoint'] = True


def exercise_group(host, clients, port, bind_address, direct_address, report, relay):
    capacity = len(clients) + 1
    host.send(f'm4_menu host {port} {capacity} {bind_address}')
    wait_for('larger LAN lobby', lambda: host.match(rf'M4\.LanHostOpened port={port} capacity={capacity}'))
    verify_udp_binding(host, bind_address, port)
    report['osUdpBinding'] = f'{bind_address}:{port}'
    for client in clients:
        client_port = relay.port if client is clients[-1] else port
        client_address = '127.0.0.1' if client is clients[-1] else direct_address
        client.send(f'm4_menu join {client_address}:{client_port}')
        wait_for('menu client opens lobby', lambda: client.match(rf'M4\.LanClientOpened port={client_port}'))
    wait_for('native lobby fills all selected seats', lambda: host.match(rf'Lobby\.Roster .*count={capacity}\b'))
    verify_nameplate(clients[0], clients[-1])
    verify_nameplate(clients[-1], clients[0])
    report['customNameplatesVisible'] = True
    pulse_until('host sees each peer RTT and client sees only the host RTT', [host, clients[-1]], 'check_latency',
                lambda: host.match(rf'Latency\.UI scope=lobby samples={capacity - 1} unavailable=0') and
                clients[-1].match(r'Latency\.UI scope=lobby samples=1 unavailable=0'))
    report['directLatencyLinksDisplayed'] = True
    report['menuLobbyPlayers'] = capacity
    start_combat(host, clients)
    report['firstCombat'] = True

    affected = clients[-1]
    affected_id = wait_for('relayed seat ticket', lambda: affected.match(r'Client\.ReceivedSeatTicket netId=(\d+) seat=\d+ '))
    pulse_until('the relayed client can play Strike', [affected], 'dump_state',
                lambda: affected.match(r'Snapshot\[ManualDump\].*hand=\[[^\]]*STRIKE_SILENT#'))
    relay.blackout.set()
    time.sleep(3)
    relay.blackout.clear()
    affected.send('play_card STRIKE_SILENT')
    wait_for('relayed native operation reaches host after three-second outage',
             lambda: host.match(rf'Host\.HandleRemoteAction sender={affected_id} .*kind=PlayCard card=CARD\.STRIKE_SILENT'))
    assert relay.dropped_packets > 0, 'No packets were dropped by the relay'
    report['threeSecondPacketOutage'] = True
    report['droppedPackets'] = relay.dropped_packets

    automatic = clients[0]
    automatic_id = wait_for('auto-reconnect seat ticket', lambda: automatic.match(r'Client\.ReceivedSeatTicket netId=(\d+) seat=\d+ '))
    host.send(f'disconnect_client {automatic_id}')
    wait_for('automatic retry', lambda: automatic.match(r'Client\.AutoReconnectScheduled'))
    wait_for('automatic recovery released by host', lambda: automatic.match(r'M4\.LanRecoveryStatus paused=False'))
    report['automaticReconnect'] = True

    first, second = clients[1:3]
    first_id = wait_for('first seat ticket', lambda: first.match(r'Client\.ReceivedSeatTicket netId=(\d+) seat=\d+ '))
    second_id = wait_for('second seat ticket', lambda: second.match(r'Client\.ReceivedSeatTicket netId=(\d+) seat=\d+ '))
    releases_before = {seat: seat.log().count('M4.LanRecoveryStatus paused=False') for seat in (first, second)}
    released_before = host.log().count('HostPauseBarrier.Released')
    disconnect_offsets = {seat: len(seat.log()) for seat in (first, second)}
    host_rejoin_offset = len(host.log())
    first.send('disconnect')
    wait_for('first seat paused', lambda: host.match(rf'HostPauseBarrier\.Engaged playerId={first_id}\b'))
    second.send('disconnect')
    wait_for('second seat paused', lambda: host.match(rf'HostPauseBarrier\.Engaged playerId={second_id}\b'))
    banner_offset = len(host.log())
    pulse_until('both waiting names fit in the viewport', [host], 'check_recovery_banner',
                lambda: host.match(r'M4\.Banner phase=Waiting visible=True waiting=2 fits=True', banner_offset))
    report['waitingPlayersFitViewport'] = True

    for client, net_id in ((second, second_id), (first, first_id)):
        wait_for('return to menu with bookmark',
                 lambda: client.match(r'M4\.LanMenuAvailable', disconnect_offsets[client]) and
                 client.match(r'Client\.RejoinButtonAvailable', disconnect_offsets[client]))
        join_offset = len(client.log())
        client.send('press_rejoin_button')
        wait_for('menu rejoin starts connecting',
                 lambda: client.match(r'Client\.JoinStart source=MainMenuRejoinLast onMenu=True\b', join_offset))
        wait_for(f'host receives {client.folder.name} hydration',
                 lambda: host.match(rf'Host\.ReceivedHydrationReady sender={net_id}\b', host_rejoin_offset))
        if client is second:
            assert host.log().count('HostPauseBarrier.Released') == released_before, 'Released while the first seat was absent'

    wait_for('second release after both seats returned', lambda: host.log().count('HostPauseBarrier.Released') > released_before)
    for seat, net_id in ((second, second_id), (first, first_id)):
        wait_for(f'{seat.folder.name} sees the release',
                 lambda: seat.log().count('M4.LanRecoveryStatus paused=False') > releases_before[seat])
        offsets = {peer: len(peer.log()) for peer in (host, seat)}
        seat.send('play_card STRIKE_SILENT')
        sequence = wait_for(f'{seat.folder.name} sends a Strike after recovery', lambda: host.match(
            rf'Host\.HandleRemoteAction sender={net_id} seq=(\d+) kind=PlayCard card=CARD\.STRIKE_SILENT', offsets[host]))
        action = wait_for(f'{seat.folder.name} receives a nonduplicate Strike acknowledgement', lambda: seat.match(
            rf'Client\.ReceivedActionAck seq={sequence} hostActionId=(\d+) .*dup=False energyAfter=2', offsets[seat]))
        for peer in (host, seat):
            wait_for(f'{peer.folder.name} settles the Strike from {seat.folder.name}', lambda: peer.match(
                rf'PlayCardAction\.Finish actionId={action}\b .*energyBefore=3 energyAfter=2', offsets[peer]))
    report['reverseOrderRecovery'] = True


def exercise_ended_turn_reconnect(host, client, report):
    seats = (host, client)
    start_combat(host, [client])
    net_id = wait_for('client seat ticket', lambda: client.match(r'Client\.ReceivedSeatTicket netId=(\d+) seat=1 '))
    client.send('end_turn')
    pulse_until('client finished its turn while the host can still play', [client], 'dump_run_progress',
                lambda: client.match(r'Run\.Progress .*inCombat=True side=Player round=1 .*endTurn=True .*actionState=PlayPhase'))
    client.send('disconnect')
    wait_for('host pauses for the disconnected client', lambda: host.match(rf'HostPauseBarrier\.Engaged playerId={net_id}\b'))
    host.send('console_win_fixture')
    wait_for('host blocks win while waiting for recovery', lambda: host.match(
        r'Host\.CombatActionBlocked action=ConsoleCmdGameAction reason=HostPauseBarrier'))
    report['winBlockedDuringRecovery'] = True

    client.stop()
    client.start()
    client.send('press_rejoin_button')
    wait_for('host captures the ended turn in a playable round', lambda: host.match(
        rf'Host\.SentRejoinSync target={net_id} .*canResumeTurn=True targetEnded=True allEnded=False'))
    wait_for('host verifies hydration', lambda: host.match(rf'Host\.ReceivedHydrationReady sender={net_id}\b'))
    wait_for('client sees the release', lambda: client.match(r'M4\.LanRecoveryStatus paused=False'))
    pulse_until('restored client is still marked as ended', [client], 'dump_run_progress',
                lambda: client.match(r'Run\.Progress .*inCombat=True side=Player round=1 .*endTurn=True .*actionState=PlayPhase'))

    host.send('end_turn')
    pulse_until('both peers start round two without a second end-turn from the client', seats, 'dump_run_progress',
                lambda: all(seat.match(r'Run\.Progress .*inCombat=True side=Player round=2 .*e=3 endTurn=False .*actionState=PlayPhase')
                            for seat in seats))
    report['endedTurnPreservedAfterReconnect'] = True

    client.send('play_card_ui STRIKE_SILENT')
    wait_for('client plays Strike from the native hand', lambda: client.match(
        r'Control\.UiPlayCard entry=STRIKE_SILENT played=True via=NativeHandClick\b'))
    action = wait_for('host starts the recovered client Strike', lambda: host.match(
        rf'PlayCardAction\.Start actionId=(\d+) netId={net_id} card=CARD\.STRIKE_SILENT\b'))
    for seat in seats:
        wait_for(f'{seat.role} settles the same Strike', lambda: seat.match(
            rf'PlayCardAction\.Finish actionId={action}\b .*energyBefore=3 energyAfter=2'))
        assert len(re.findall(rf'PlayCardAction\.Start actionId={action}\b', seat.log())) == 1
    report['cardSettledOnceOnBothPeers'] = True

    host.send('console_win_fixture')
    pulse_until('both peers see native combat rewards after win', seats, 'dump_run_progress',
                lambda: all(seat.match(r'Run\.Progress .*room=CombatRoom overlay=NRewardsScreen inCombat=False .*gameOver=False')
                            for seat in seats))
    report['winSettledOnBothPeersAfterRecovery'] = True


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--game', required=True, type=Path, help='Isolated game directory with the release ZIP extracted')
    parser.add_argument('--template', required=True, type=Path, help='Synthetic non-Steam profile 1 settings directory')
    parser.add_argument('--out', required=True, type=Path, help='Fresh directory for synthetic profiles and evidence')
    parser.add_argument('--port', type=int, default=25565)
    parser.add_argument('--bind', default='0.0.0.0', help='Automatic IPv4 or a specific IPv4 on the host machine')
    parser.add_argument('--relay', action='store_true', help='Use a different join port via a local UDP relay')
    parser.add_argument('--latency-check', action='store_true', help='Verify lobby and combat nameplates with an 80 ms one-way relay delay')
    parser.add_argument('--full', action='store_true', help='Check connection errors, battle, restart and backup')
    parser.add_argument('--ended-turn-reconnect', action='store_true', help='Check reconnect after ending a turn, then win in combat')
    parser.add_argument('--upgrade-from', type=Path, help='Isolated older game copy for the first client launch')
    parser.add_argument('--primary', action='store_true', help='Use the primary checkpoint in the full case')
    parser.add_argument('--players', type=int, choices=(2, 5, 8), default=2)
    args = parser.parse_args()
    if not __debug__:
        parser.error('acceptance requires Python assertions; remove -O or PYTHONOPTIMIZE')
    if args.upgrade_from:
        def identity(game):
            path = game.resolve()/'mods/BetterConnectionForSts/BetterConnection.GameAdapter.dll'
            return hashlib.sha256(path.read_bytes()).hexdigest()
        old, new = identity(args.upgrade_from), identity(args.game)
        if old == new:
            parser.error('upgrade requires distinct GameAdapter builds')
    if args.upgrade_from and (args.players != 2 or not args.full or args.latency_check or args.ended_turn_reconnect):
        parser.error('--upgrade-from requires the two-player --full checkpoint run')
    if args.latency_check and (args.players != 2 or args.full):
        parser.error('--latency-check runs a separate two-player lobby and combat scenario')
    if args.ended_turn_reconnect and (args.players != 2 or args.full or args.latency_check):
        parser.error('--ended-turn-reconnect runs a separate two-player combat scenario')
    args.out = args.out.resolve()
    args.out.mkdir(parents=True)
    host = Seat(args.out / 'host', args.game.resolve(), args.template, 'host')
    clients = [Seat(args.out / ('client' if index == 1 else f'client{index}'), args.game.resolve(), args.template, 'client')
               for index in range(1, args.players)]
    if args.players > 2:
        for index, client in enumerate(clients, 1):
            client.display_name = f'队友{index}_' + '测试长名' * 6
    report = {'port': args.port, 'usedOrdinaryLanMenu': True, 'realSteam': False}
    if args.upgrade_from:
        report.update(previousAdapterSha256=old, replacementAdapterSha256=new)
    relay = None
    try:
        host.start()
        for client in clients:
            if args.upgrade_from:
                client.game = args.upgrade_from.resolve()
            client.start()
            if args.upgrade_from:
                report['upgradeFrom'] = json.loads((client.game/'mods/BetterConnectionForSts/mod_manifest.json').read_bytes())['version']
                client.game = args.game.resolve()
        for seat in (host, *clients):
            configure_display_name(seat)
        direct_address = '127.0.0.1' if args.bind == '0.0.0.0' else args.bind
        if args.players > 2 or args.relay or args.latency_check:
            relay = UdpRelay(direct_address, args.port, delay_seconds=0.08 if args.latency_check else 0)
        if args.players > 2:
            exercise_group(host, clients, args.port, args.bind, direct_address, report, relay)
        else:
            join_address = 'localhost' if relay else direct_address
            join_port = relay.port if relay else args.port
            open_lobby(host, clients[0], args.port, args.bind, join_address, join_port, report, args.full)
            if args.latency_check:
                report['lobbyRttMsec'] = verify_latency_displays(host, clients[0], 'lobby')
                samples_before_cut = {seat: len(seat.log()) for seat in (host, clients[0])}
                relay.blackout.set()
                try:
                    pulse_until('stale samples clear from both lobby nameplates', [host, clients[0]], 'check_latency',
                                lambda: all(seat.match(r'Latency\.UI scope=lobby samples=0 unavailable=1', samples_before_cut[seat])
                                            for seat in (host, clients[0])), timeout=5)
                    report['staleRttHidden'] = True
                finally:
                    relay.blackout.clear()
                start_combat(host, clients)
                report['combatRttMsec'] = verify_latency_displays(host, clients[0], 'run')
            if args.full:
                exercise_run(host, clients[0], args.port, args.bind, join_address, join_port, report, backup=not args.primary)
            elif args.ended_turn_reconnect:
                exercise_ended_turn_reconnect(host, clients[0], report)
    except Exception as error:
        report['error'] = str(error)
        raise
    finally:
        if relay is not None:
            relay.close()
        for seat in (*clients, host):
            seat.stop()
        logs = [text.read_text(encoding='utf-8-sig', errors='replace') for text in args.out.rglob('m0_*.log')]
        report['stateDivergence'] = sum(log.count('StateDivergence') for log in logs)
        report['modErrors'] = count_mod_errors(args.out, logs)
        (args.out / 'report.json').write_text(json.dumps(report, indent=2), encoding='utf-8')
    assert report['stateDivergence'] == report['modErrors'] == 0, 'Unexpected synchronization or mod errors'
    print(json.dumps(report))


if __name__ == '__main__':
    main()
