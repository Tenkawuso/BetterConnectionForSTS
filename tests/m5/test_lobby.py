"""Test the M5-B control plane and UDP route lifecycle without the game."""

import argparse
from contextlib import ExitStack
import json
import os
import re
from pathlib import Path
import secrets
import socket
import time
import unittest
import uuid
from urllib.error import HTTPError, URLError
from urllib.request import Request, urlopen

from test_relay import Process, encode, new_socket, register, wait_for


GAME = 'v0.115.0/5b7e59a8'
PROTOCOL = 'm5-b5'
COMPAT = {'game': GAME, 'protocol': PROTOCOL}


def launch(binary, folder, name='lobby', state=None, http=0, udp=0,
           advertised='127.0.0.1', advertised_port=0, idle=21600):
    server = Process(binary, folder, name, 'serve-lobby', state or folder / 'private', http, udp,
                     '127.0.0.1', advertised, advertised_port, idle)
    try:
        address = server.wait(r'lobbyReady=(http://127\.0\.0\.1:\d+)').group(1)
        port = int(server.wait(r'listening=127\.0\.0\.1:(\d+)').group(1))
        return server, address, port
    except BaseException:
        server.stop()
        raise


def request(address, path, payload=None, *, context=None, access=None):
    data = None if payload is None else json.dumps(payload).encode()
    try:
        headers = {'Content-Type': 'application/json'}
        if access is not None:
            headers['X-M5-Access'] = access
        with urlopen(Request(address + path, data=data, headers=headers), context=context, timeout=3) as reply:
            content = reply.read()
            return json.loads(content) if content else None
    except HTTPError as error:
        error.close()
        raise


def publisher(state, name='M5-B fixture'):
    key = (state / 'publish.ticket').read_text(encoding='utf-8').strip()
    return {**COMPAT, 'publishKey': key, 'hostKey': secrets.token_hex(32), 'instance': str(uuid.uuid4()),
            'name': name, 'listed': True, 'players': 1, 'open': True}


def wire_ticket(record):
    return {name[0].upper() + name[1:]: value for name, value in record.items()}


class LobbyTest(unittest.TestCase):
    def setUp(self):
        self.folder = self.output / self._testMethodName
        self.folder.mkdir()
        self.resources = self.enterContext(ExitStack())

    def publisher(self):
        return publisher(self.folder / 'private')

    def server(self, *args, **kwargs):
        process, address, port = launch(self.binary, self.folder, *args, **kwargs)
        self.resources.enter_context(process)
        return process, address, port

    def peer(self, port, route):
        sock = self.resources.enter_context(new_socket())
        sock.connect(('127.0.0.1', port))
        register(sock, route)
        return sock

    def publish_bound(self, address, port, host):
        room = request(address, '/rooms/publish', host)
        self.assertFalse(room['listed'])
        bound = self.peer(port, wire_ticket(room['route']))
        published = request(address, '/rooms/publish', {**host, 'open': False})
        self.assertEqual(published['listed'], host['listed'])
        return room, bound

    def test_lifecycle_logs_and_authenticated_probe(self):
        server, address, port = self.server(idle=12)
        host = self.publisher()
        room, host_udp = self.publish_bound(address, port, host)
        entered = request(address, f"/routes/{room['id']}/join", COMPAT)
        ticket = wire_ticket(entered['route'])

        with new_socket() as guest:
            guest.connect(('127.0.0.1', port))
            guest.settimeout(0.25)
            guest.send(encode(ticket, 7, 3))
            with self.assertRaises(TimeoutError):
                guest.recv(4096)
            guest.settimeout(3)
            register(guest, ticket)
            guest.send(encode(ticket, 7, 3))
            self.assertEqual(guest.recv(4096), encode(ticket, 8, 3, (3).to_bytes(8, 'big')))
            server.wait(r'Relay peers changed .*online=2/2 host=True guest=True')

        renew = {**host, 'open': False, 'players': 2}
        self.assertTrue(request(address, '/rooms/publish', renew)['listed'])
        room_tag = uuid.UUID(room['id']).hex
        server.wait(rf'Directory visibility changed room={room_tag} state=listed')
        server.wait(rf'Directory occupancy changed room={room_tag} hostReported=2/2')
        offset = len(server.log())
        for seq in range(3, 7):
            host_udp.send(encode(wire_ticket(room['route']), 1, seq, bytes(16)))
            host_udp.recv(4096)
            request(address, '/rooms')
            request(address, '/rooms/publish', renew)
        self.assertFalse(server.log()[offset:].strip(), 'unchanged heartbeat and polling must be silent')

        server.wait(r'Relay peers changed .*online=0/2 host=False guest=False', timeout=12)
        server.wait(r'Relay room ended .*reason=expired', timeout=14)
        server.wait(rf'Directory visibility changed room={room_tag} state=(?:unlisted|expired)', offset=offset)
        expiry = f'Directory room ended room={room_tag} reason=expired'
        server.wait(expiry, offset=offset)
        second = self.publisher()
        repaired, _ = self.publish_bound(address, port, second)
        new = request(address, '/rooms/publish',
                      {**second, 'open': False, 'repairRoute': repaired['route']['room']})
        self.assertNotEqual(new['route']['room'], repaired['route']['room'])
        server.wait(r'Directory room route-replaced')
        self.peer(port, wire_ticket(new['route']))
        route_tag = uuid.UUID(new['route']['room']).hex
        server.wait(rf'Relay peers changed route={route_tag} online=1/2 host=True guest=False')
        request(address, f"/rooms/{repaired['id']}/withdraw",
                {'hostKey': second['hostKey'], 'instance': second['instance']})
        server.wait(r'Directory room ended .*reason=host-ended')
        server.wait(rf'Relay peers changed route={route_tag} online=0/2 host=False guest=False')
        repaired_tag = uuid.UUID(repaired['id']).hex
        self.assertEqual(server.log().count(f'Directory occupancy changed room={repaired_tag}'), 1)
        self.assertEqual(server.log().count(expiry), 1)
        lines = [line for line in server.log().splitlines() if ' room ' in line or ' changed ' in line]
        timestamp = r'^\[\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2} UTC\] \[INFO\] '
        self.assertTrue(lines and all(re.match(timestamp, line) for line in lines))
        secrets_used = [host['publishKey'], host['hostKey'], entered['recovery'], ticket['Key'],
                        room['route']['key'], repaired['route']['key'], new['route']['key']]
        self.assertFalse(any(secret.lower() in server.log().lower() for secret in secrets_used))

    def test_multi_room_independent_recovery_and_legacy_isolation(self):
        server, address, port = self.server()
        multi = {**COMPAT, 'protocol': 'm5-c1'}
        host3 = {**self.publisher(), **multi, 'capacity': 3, 'roster': []}
        host5 = {**self.publisher(), **multi, 'capacity': 5, 'roster': []}

        def publish(payload):
            return request(address, '/rooms/publish', payload)

        def create(host):
            listing = publish(host)
            self.assertFalse(listing['listed'])
            links = {route['room']: (wire_ticket(route), self.peer(port, wire_ticket(route)))
                     for route in listing['routes']}
            self.assertEqual(len(links), host['capacity'] - 1)
            self.assertTrue(publish({**host, 'open': False})['listed'])
            return listing['id'], links

        def join(room, **fields):
            return request(address, f'/routes/{room}/join', {**multi, **fields})

        def rejects(status, action):
            with self.assertRaises(HTTPError) as error:
                action()
            self.assertEqual(error.exception.code, status)

        room3, links3 = create(host3)
        room5, links5 = create(host5)
        self.assertFalse(links3.keys() & links5.keys())
        self.assertEqual({room['capacity'] for room in request(address, '/rooms')}, {3, 5})
        rejects(409, lambda: request(address, f'/routes/{room3}/join', COMPAT))
        rejects(400, lambda: join(room3))
        seats = {peer: join(room3, peerId=peer) for peer in (41, 42)}
        self.assertNotEqual(seats[41]['route']['room'], seats[42]['route']['room'])
        rejects(409, lambda: join(room3, peerId=43))
        rejects(404, lambda: join(room5, recovery=seats[41]['recovery']))
        guest = {peer: self.peer(port, wire_ticket(seat['route'])) for peer, seat in seats.items()}
        visible = {room['id']: room for room in request(address, '/rooms')}
        self.assertEqual(visible[room3]['players'], 1)
        self.assertEqual(visible[room3]['available'], 0)
        self.assertEqual(visible[room5]['players'], 1)
        self.assertTrue(publish({**host3, 'open': False, 'players': 3, 'roster': [41, 42]})['listed'])
        confirmed = next(room for room in request(address, '/rooms') if room['id'] == room3)
        self.assertEqual((confirmed['players'], confirmed['available']), (3, 0))

        # If a confirmed guest leaves before the run, its old recovery token no longer owns the slot.
        publish({**host3, 'open': False, 'players': 2, 'roster': [42]})
        rejects(404, lambda: join(room3, recovery=seats[41]['recovery']))
        seats[41] = join(room3, peerId=41)
        guest[41] = self.peer(port, wire_ticket(seats[41]['route']))
        publish({**host3, 'open': False, 'listed': False, 'players': 3, 'roster': [41, 42], 'inRun': True})
        rejects(409, lambda: join(room3, peerId=43))

        def check_datagram(peer, sock, ticket, seq):
            host_ticket, host_sock = links3[seats[peer]['route']['room']]
            payload = f'packet-{peer}-{seq}'.encode()
            sock.send(encode(ticket, 2, seq, payload))
            data = host_sock.recv(4096)
            self.assertEqual(data, encode(host_ticket, 4, int.from_bytes(data[22:30], 'big'), payload))

        # Rotating one guest key keeps its paired host credential and the other connection intact.
        renewed = join(room3, recovery=seats[41]['recovery'])
        self.assertEqual(renewed['route']['room'], seats[41]['route']['room'])
        self.assertNotEqual(renewed['route']['key'], seats[41]['route']['key'])
        old = wire_ticket(seats[41]['route'])
        guest[41].settimeout(0.2)
        guest[41].send(encode(old, 7, 20))
        with self.assertRaises(TimeoutError):
            guest[41].recv(4096)
        new_ticket = wire_ticket(renewed['route'])
        check_datagram(41, self.peer(port, new_ticket), new_ticket, 3)
        check_datagram(42, guest[42], wire_ticket(seats[42]['route']), 3)
        request(address, f'/rooms/{room3}/withdraw', {'hostKey': host3['hostKey'], 'instance': host3['instance']})
        for route in links3:
            server.wait(rf'Relay room ended route={uuid.UUID(route).hex} reason=host-ended')
        self.assertEqual([room['id'] for room in request(address, '/rooms')], [room5])
        rejects(404, lambda: join(room3, recovery=renewed['recovery']))

    def test_initial_run_roster_revokes_confirmed_and_pending_guests(self):
        _, address, udp = self.server()
        mode = {**COMPAT, 'protocol': 'm5-c3'}
        host = {**self.publisher(), **mode, 'capacity': 4, 'roster': []}
        path = '/rooms/publish'
        room = request(address, path, host)
        for route in room['routes']:
            self.peer(udp, wire_ticket(route))
        self.assertTrue(request(address, path, host)['listed'])
        join = f"/routes/{room['id']}/join"
        proofs = {}
        for peer in (81, 82, 83):
            guest = request(address, join, {**mode, 'peerId': peer})
            self.peer(udp, wire_ticket(guest['route']))
            proofs[peer] = {**mode, 'peerId': peer, 'recovery': guest['recovery']}
        request(address, path, {**host, 'players': 3, 'roster': [81, 82]})
        started = {**host, 'open': False, 'listed': False, 'inRun': True}
        request(address, path, {**started, 'players': 2, 'roster': [82]})
        # A later disconnect must not remove a member of the starting roster.
        request(address, path, started)
        for peer in (81, 83):
            with self.assertRaises(HTTPError) as rejected:
                request(address, join, proofs[peer])
            self.assertEqual(rejected.exception.code, 410)
        record = next((self.folder / 'private').glob('*.relay-seats'))
        self.assertEqual([s['Peer'] for s in json.loads(record.read_bytes())], [82])
        self.assertEqual(request(address, join, proofs[82])['recovery'], proofs[82]['recovery'])

    def test_expired_proof_preserves_live_transport(self):
        _, address, udp = self.server()
        mode = {**COMPAT, 'protocol': 'm5-c3'}
        host = {**self.publisher(), **mode, 'capacity': 3, 'roster': []}
        path = '/rooms/publish'
        room = request(address, path, host)
        hosts = {r['room']: self.peer(udp, wire_ticket(r)) for r in room['routes']}
        self.assertTrue(request(address, path, host)['listed'])
        join = f"/routes/{room['id']}/join"
        guest = request(address, join, {**mode, 'peerId': 81})
        ticket = wire_ticket(guest['route'])
        sock = self.peer(udp, ticket)
        request(address, path, {**host, 'players': 2, 'roster': [81]})
        record = next((self.folder / 'private').glob('*.relay-seats'))
        stale = time.time() - 8 * 86400
        os.utime(record, (stale, stale))
        proof = {**mode, 'peerId': 81, 'recovery': guest['recovery']}
        for after_save in (False, True):
            if after_save:
                request(address, join, {**mode, 'peerId': 82})
                self.assertEqual([s['Peer'] for s in json.loads(record.read_bytes())], [82])
            with self.assertRaises(HTTPError) as expired:
                request(address, join, proof)
            self.assertEqual(expired.exception.code, 410)
        sock.send(encode(ticket, 2, 10, b'still-connected'))
        self.assertTrue(hosts[guest['route']['room']].recv(4096).find(b'still-connected') >= 0)

    def test_checkpoint_room_keeps_its_lease_when_seat_storage_fails(self):
        _, address, udp = self.server()
        mode = {**COMPAT, 'protocol': 'm5-c3'}
        host = {**self.publisher(), **mode, 'capacity': 3, 'roster': []}
        path = '/rooms/publish'
        room = request(address, path, host)
        for route in room['routes']:
            self.peer(udp, wire_ticket(route))
        self.assertTrue(request(address, path, host)['listed'])
        join = f"/routes/{room['id']}/join"
        peers = [81, 82]
        guests = [request(address, join, {**mode, 'peerId': p}) for p in peers]
        for guest in guests:
            self.peer(udp, wire_ticket(guest['route']))
        self.assertTrue(request(address, path, {**host, 'players': 3, 'roster': peers})['listed'])
        recovery = [{**mode, 'peerId': p, 'recovery': guest['recovery']}
                    for p, guest in zip(peers, guests)]

        record = next((self.folder / 'private').glob('*.relay-seats'))
        held = record.with_suffix('.test-held')
        record.rename(held)
        record.mkdir()
        remaining = {**host, 'open': False, 'players': 2, 'roster': [82]}
        try:
            self.assertTrue(request(address, path, remaining)['listed'])
            self.assertEqual(request(address, join, recovery[1])['recovery'], guests[1]['recovery'])
        finally:
            record.rmdir()
            held.rename(record)

        self.assertTrue(request(address, path, remaining)['listed'])
        with self.assertRaises(HTTPError) as expired:
            request(address, join, recovery[0])
        self.assertEqual(expired.exception.code, 410)
        stale = time.time() - 8 * 86400
        os.utime(record, (stale, stale))
        self.assertTrue(request(address, path, remaining)['listed'])
        self.assertLess(record.stat().st_mtime, time.time() - 7 * 86400)
        with self.assertRaises(HTTPError) as stale_proof:
            request(address, join, recovery[1])
        self.assertEqual(stale_proof.exception.code, 410)

    def test_checkpoint_protocol_restores_accepted_pregame_seats(self):
        state = self.folder / 'private'
        process, address, udp = self.server()
        mode = {**COMPAT, 'protocol': 'm5-c3'}
        host = {**self.publisher(), **mode, 'capacity': 3, 'roster': []}
        path = '/rooms/publish'
        room = request(address, path, host)
        for route in room['routes']:
            self.peer(udp, wire_ticket(route))
        self.assertTrue(request(address, path, host)['listed'])
        join = f"/routes/{room['id']}/join"
        guest = request(address, join, {**mode, 'peerId': 81})
        self.peer(udp, wire_ticket(guest['route']))
        roster = {**host, 'open': False, 'players': 2, 'roster': [81]}
        self.assertTrue(request(address, path, roster)['listed'])
        process.stop()

        _, address, udp = self.server(name='pregame-restart', state=state)
        restarted = request(address, path, roster)
        self.assertFalse(restarted['listed'])
        for route in restarted['routes']:
            self.peer(udp, wire_ticket(route))
        self.assertTrue(request(address, path, roster)['listed'])
        returned = request(address, join, {**mode, 'peerId': 81, 'recovery': guest['recovery']})
        another = request(address, join, {**mode, 'peerId': 82})
        self.assertNotEqual(returned['route']['room'], guest['route']['room'])
        self.assertNotEqual(returned['route']['room'], another['route']['room'])

    def test_checkpoint_recovery_across_withdraw_and_relay_restart(self):
        state = self.folder / 'private'
        process, address, udp = self.server()
        mode = {**COMPAT, 'protocol': 'm5-c3'}
        host = {**self.publisher(), **mode, 'capacity': 4, 'roster': []}
        path = '/rooms/publish'
        room = request(address, path, host)
        original_routes = [route['room'] for route in room['routes']]
        host_tickets = [wire_ticket(route) for route in room['routes']]
        host_sockets = [self.peer(udp, ticket) for ticket in host_tickets]
        self.assertTrue(request(address, path, host)['listed'])
        join = f"/routes/{room['id']}/join"
        guests = [request(address, join, {**mode, 'peerId': peer}) for peer in (91, 92, 93)]
        reseat = [{**mode, 'peerId': peer, 'recovery': joined['recovery']}
                  for peer, joined in zip((91, 92, 93), guests)]
        storage = next(state.glob('*.relay-seats'))
        self.assertFalse(any(guest['recovery'] in storage.read_text() for guest in guests))
        if os.name != 'nt':
            self.assertEqual(storage.stat().st_mode & 0o777, 0o600)
        started = {**host, 'open': False, 'players': 4, 'roster': [91, 92, 93], 'listed': False, 'inRun': True}
        request(address, path, started)
        guest_ticket = wire_ticket(guests[0]['route'])
        live_guest = self.peer(udp, guest_ticket)
        offset = len(process.log())
        process.command('directory-stop')
        process.wait('lobbyStopped', offset=offset)
        message = b'C3 relay keeps running during directory interruption'
        live_guest.send(encode(guest_ticket, 2, 3, message))
        self.assertEqual(host_sockets[0].recv(4096), encode(host_tickets[0], 4, 3, message))
        offset = len(process.log())
        process.command('directory-start')
        address = process.wait(r'lobbyReady=(http://127\.0\.0\.1:\d+)', offset=offset).group(1)
        self.assertEqual(request(address, path, started)['routes'][0]['room'], original_routes[0])

        def rejects(address, path, body, status):
            with self.assertRaises(HTTPError) as error:
                request(address, path, body)
            self.assertEqual(error.exception.code, status)

        request(address, f"/rooms/{room['id']}/withdraw", {'hostKey': host['hostKey'], 'instance': host['instance']})
        rejects(address, join, reseat[0], 423)
        rejects(address, join, {**reseat[0], 'peerId': 92}, 410)

        process.stop()
        process, address, udp = self.server(name='checkpoint-node', state=state)
        rejects(address, join, reseat[1], 423)
        other_host = {**host, 'hostKey': secrets.token_hex(32), 'instance': str(uuid.uuid4())}
        another = request(address, path, other_host)
        self.assertNotEqual(another['id'], room['id'])
        rejects(address, f"/routes/{another['id']}/join", reseat[0], 410)
        reopened = {**started, 'open': True, 'resume': True, 'instance': str(uuid.uuid4())}
        rejects(address, path, {**reopened, 'roster': [92, 93, 94]}, 410)
        # At the node's route limit, a failed attempt with a smaller roster must not
        # overwrite proofs that the original checkpoint still needs.
        for _ in range(4):
            request(address, path, {**self.publisher(), **mode, 'capacity': 8, 'roster': []})
        request(address, path, self.publisher())
        rejects(address, path, {**reopened, 'players': 3, 'roster': [91, 92]}, 503)
        rejects(address, join, reseat[2], 423)
        request(address, f"/rooms/{another['id']}/withdraw",
                {'hostKey': other_host['hostKey'], 'instance': other_host['instance']})
        resumed = request(address, path, reopened)
        self.assertFalse(resumed['listed'])
        self.assertEqual(resumed['id'], room['id'])
        self.assertFalse(set(original_routes) & {route['room'] for route in resumed['routes']})
        for route in resumed['routes']:
            self.peer(udp, wire_ticket(route))
        for i in (2, 1, 0):
            restored = request(address, join, reseat[i])
            self.assertEqual(restored['route']['room'], resumed['routes'][i]['room'])
            self.peer(udp, wire_ticket(restored['route']))
        rejects(address, join, {**mode, 'peerId': 93}, 409)
        # A complete relay restart still requires a fresh authenticated host.
        process.stop()
        stale = time.time() - 8 * 86400
        os.utime(storage, (stale, stale))
        _, address, _ = self.server(name='expired-node', state=state)
        wait_for(lambda: not storage.exists(), 'idle node prunes expired seat proofs')
        rejects(address, join, reseat[0], 410)
        rejects(address, path, {**reopened, 'instance': str(uuid.uuid4())}, 410)

    def test_multi_lease_survives_expiration_of_every_route(self):
        server, address, port = self.server(idle=12)
        multi = {**COMPAT, 'protocol': 'm5-c1'}
        path = '/rooms/publish'
        host = {**self.publisher(), **multi, 'capacity': 3, 'roster': []}
        room = request(address, path, host)
        for route in room['routes']:
            self.peer(port, wire_ticket(route))
        self.assertTrue(request(address, path, host)['listed'])
        join = f"/routes/{room['id']}/join"
        seat = request(address, join, {**multi, 'peerId': 301})
        self.peer(port, wire_ticket(seat['route']))
        admitted = {**host, 'open': False, 'players': 2, 'roster': [301]}
        self.assertTrue(request(address, path, admitted)['listed'])

        # Renew the catalog lease shortly before the untouched UDP routes expire.
        time.sleep(9)
        request(address, path, admitted)
        for route in room['routes']:
            server.wait(rf"Relay room ended route={uuid.UUID(route['room']).hex} reason=expired")
        request(address, path, self.publisher())

        repaired = request(address, path, admitted)
        self.assertEqual(repaired['id'], room['id'])
        self.assertFalse({route['room'] for route in room['routes']} &
                         {route['room'] for route in repaired['routes']})
        for route in repaired['routes']:
            self.peer(port, wire_ticket(route))
        self.assertEqual(request(address, join, {**multi, 'recovery': seat['recovery']})['route']['room'],
                         repaired['routes'][0]['room'])

    def test_multi_live_reservation_and_partial_host_outage(self):
        _, address, port = self.server(idle=12)
        multi = {**COMPAT, 'protocol': 'm5-c1'}
        publish = '/rooms/publish'
        host = {**self.publisher(), **multi, 'capacity': 3, 'roster': []}
        room = request(address, publish, host)
        hosts = [(wire_ticket(route), self.peer(port, wire_ticket(route))) for route in room['routes']]
        heartbeat = {**host, 'open': False}
        self.assertTrue(request(address, publish, heartbeat)['listed'])

        join = f"/routes/{room['id']}/join"
        waiting = request(address, join, {**multi, 'peerId': 101})
        guest_ticket = wire_ticket(waiting['route'])
        guest = (guest_ticket, self.peer(port, guest_ticket))

        seq = 2

        def keep_online(links, duration):
            nonlocal seq
            end = time.monotonic() + duration
            while time.monotonic() < end:
                seq += 1
                for ticket, sock in links:
                    sock.send(encode(ticket, 1, seq, bytes(16)))
                    ready = sock.recv(4096)
                    self.assertEqual(ready, encode(ticket, 3, int.from_bytes(ready[22:30], 'big')))
                time.sleep(2)

        # ENet admission is still pending when the normal reservation timeout passes.
        keep_online([*hosts, guest], 21)
        self.assertTrue(request(address, publish, heartbeat)['listed'])

        # Refreshing the pending guest clears its live endpoint. The host can
        # publish again before the replacement bridge has registered.
        refreshed = request(address, join, {**multi, 'recovery': waiting['recovery']})
        self.assertTrue(request(address, publish, heartbeat)['listed'])
        guest_ticket = wire_ticket(refreshed['route'])
        guest = (guest_ticket, self.peer(port, guest_ticket))
        second = request(address, join, {**multi, 'peerId': 102})
        self.assertNotEqual(second['route']['room'], waiting['route']['room'])
        with self.assertRaises(HTTPError) as full:
            request(address, join, {**multi, 'peerId': 103})
        self.assertEqual(full.exception.code, 409)
        self.assertTrue(request(address, publish, {**heartbeat, 'players': 2, 'roster': [101]})['listed'])

        # Stop one host bridge and all catalog heartbeats. Another publisher must
        # leave the healthy host/guest path and its reservation in place.
        keep_online([hosts[0], guest], 59)
        other = {**self.publisher(), **multi, 'capacity': 3, 'roster': []}
        other_room = request(address, publish, other)
        # The healthy route and these thirty-one routes exhaust the node.
        for _ in range(4):
            request(address, publish, {**self.publisher(), **multi, 'capacity': 8, 'roster': []})
        request(address, publish, self.publisher())
        keep_online([hosts[0], guest], 1)
        admitted = {**heartbeat, 'players': 2, 'roster': [101]}
        partial = request(address, publish, admitted)
        self.assertFalse(partial['listed'])
        self.assertEqual(partial['routes'], room['routes'][:1])
        self.assertEqual(request(address, join, {**multi, 'recovery': waiting['recovery']})['route']['room'],
                         waiting['route']['room'])

        owner = {'hostKey': other['hostKey'], 'instance': other['instance']}
        request(address, f"/rooms/{other_room['id']}/withdraw", owner)
        continued = request(address, publish, admitted)
        self.assertFalse(continued['listed'])
        self.assertEqual(continued['routes'][0], room['routes'][0])
        self.assertNotEqual(continued['routes'][1]['room'], room['routes'][1]['room'])

    def test_listing_compatibility_withdrawal_and_expiry(self):
        _, address, port = self.server()
        host = self.publisher()
        room, _ = self.publish_bound(address, port, host)
        entries = request(address, '/rooms')
        self.assertEqual(len(entries), 1)
        self.assertEqual(set(entries[0]), {'id', 'name', 'game', 'protocol', 'players', 'capacity'})
        self.assertEqual(entries[0]['id'], room['id'])
        with self.assertRaises(HTTPError) as version_conflict:
            request(address, '/rooms/publish', {**host, 'protocol': 'm5-b4', 'open': False})
        self.assertEqual(version_conflict.exception.code, 409)
        self.assertEqual(request(address, '/rooms'), entries)
        join = '/routes/' + room['id'] + '/join'
        with self.assertRaises(HTTPError) as mismatch:
            request(address, join, {**COMPAT, 'protocol': 'm5-b4'})
        self.assertEqual(mismatch.exception.code, 409)
        withdraw = '/rooms/' + room['id'] + '/withdraw'
        with self.assertRaises(HTTPError) as wrong_owner:
            request(address, withdraw, {'hostKey': secrets.token_hex(32)})
        self.assertEqual(wrong_owner.exception.code, 404)
        request(address, withdraw, {'hostKey': host['hostKey'], 'instance': host['instance']})
        self.assertEqual(request(address, '/rooms'), [])
        host['instance'] = str(uuid.uuid4())
        renewed, bound = self.publish_bound(address, port, host)
        ticket = wire_ticket(renewed['route'])
        for sequence in range(3, 6):
            time.sleep(4.1)
            bound.send(encode(ticket, 1, sequence, bytes(16)))
            self.assertEqual(bound.recv(4096), encode(ticket, 3, sequence))
        self.assertEqual(request(address, '/rooms'), [])
        with self.assertRaises(HTTPError) as expired:
            request(address, join, COMPAT)
        self.assertEqual(expired.exception.code, 404)

    def test_directory_restart_node_restart_and_guest_rotation(self):
        with socket.socket(socket.AF_INET, socket.SOCK_STREAM) as probe:
            probe.bind(('127.0.0.1', 0))
            http_port = probe.getsockname()[1]
        server, address, port = self.server(http=http_port)
        host = self.publisher()
        room, host_sock = self.publish_bound(address, port, host)
        join = '/routes/' + room['id'] + '/join'
        host_route = wire_ticket(room['route'])
        guest = request(address, join, COMPAT)
        guest_route = wire_ticket(guest['route'])
        original_guest = self.peer(port, guest_route)
        offset = len(server.log())
        server.command('directory-stop')
        server.wait('lobbyStopped', offset=offset)
        with self.assertRaises(URLError):
            request(address, '/rooms')
        original_guest.send(encode(guest_route, 2, 3, b'still through UDP'))
        self.assertEqual(host_sock.recv(4096), encode(host_route, 4, 3, b'still through UDP'))
        offset = len(server.log())
        server.command('directory-start')
        self.assertEqual(server.wait(r'lobbyReady=(http://127\.0\.0\.1:\d+)', offset=offset).group(1), address)
        self.assertEqual(request(address, '/rooms')[0]['id'], room['id'])
        with self.assertRaises(HTTPError):
            request(address, join, COMPAT)

        fresh = request(address, join, {**COMPAT, 'recovery': guest['recovery']})
        fresh_route = wire_ticket(fresh['route'])
        self.assertNotEqual(guest_route['Key'], fresh_route['Key'])
        newcomer = self.peer(port, fresh_route)
        original_guest.send(encode(guest_route, 2, 4, b'old route rejected'))
        newcomer.send(encode(fresh_route, 2, 3, b'new route accepted'))
        self.assertEqual(host_sock.recv(4096), encode(host_route, 4, 4, b'new route accepted'))

        server.stop()
        restarted, address, port = self.server('restarted', http=http_port, udp=port)
        self.assertEqual(request(address, '/rooms'), [])
        with self.assertRaises(HTTPError):
            request(address, join, {**COMPAT, 'recovery': guest['recovery']})
        reopened = request(address, '/rooms/publish', {**host, 'open': False})
        self.assertEqual(reopened['id'], room['id'])
        self.assertNotEqual(reopened['route']['room'], room['route']['room'])
        self.assertFalse(reopened['listed'])
        self.assertEqual(request(address, '/rooms'), [])
        for credential in (COMPAT, {**COMPAT, 'recovery': guest['recovery']}):
            with self.assertRaises(HTTPError) as unbound:
                request(address, join, credential)
            self.assertEqual(unbound.exception.code, 404)
        new_host = wire_ticket(reopened['route'])
        receiving = self.peer(port, new_host)
        request(address, '/rooms/publish', {**host, 'open': False, 'listed': False, 'players': 2})
        recovered = request(address, join, {**COMPAT, 'recovery': guest['recovery']})
        new_guest = wire_ticket(recovered['route'])
        returning = self.peer(port, new_guest)
        returning.send(encode(new_guest, 2, 3, b'after whole-node restart'))
        self.assertEqual(receiving.recv(4096), encode(new_host, 4, 3, b'after whole-node restart'))
        for secret in (host['publishKey'], host['hostKey'], guest['recovery'], new_host['Key'], new_guest['Key']):
            self.assertNotIn(secret, server.log() + restarted.log())

    def test_host_reopens_while_relay_keeps_running(self):
        _, address, port = self.server()
        host = self.publisher()
        room, _ = self.publish_bound(address, port, host)
        join = '/routes/' + room['id'] + '/join'
        guest = request(address, join, COMPAT)
        self.peer(port, wire_ticket(guest['route']))
        new_host = {**host, 'instance': str(uuid.uuid4()), 'listed': False, 'players': 2}
        reopened, receiving = self.publish_bound(address, port, new_host)
        self.assertEqual(room['id'], reopened['id'])
        self.assertNotEqual(room['route']['room'], reopened['route']['room'])
        for stale in (host, {**host, 'open': False, 'repairRoute': room['route']['room']}):
            with self.assertRaises(HTTPError) as replaced:
                request(address, '/rooms/publish', stale)
            self.assertEqual(replaced.exception.code, 412)
        request(address, '/rooms/' + room['id'] + '/withdraw', {'hostKey': host['hostKey'], 'instance': host['instance']})
        returned = request(address, join, {**COMPAT, 'recovery': guest['recovery']})
        host_route, guest_route = map(wire_ticket, (reopened['route'], returned['route']))
        returning = self.peer(port, guest_route)
        returning.send(encode(guest_route, 2, 3, b'after player-host restart'))
        self.assertEqual(receiving.recv(4096), encode(host_route, 4, 3, b'after player-host restart'))

        repair = {**new_host, 'open': False, 'repairRoute': reopened['route']['room']}
        repaired = request(address, '/rooms/publish', repair)
        self.assertNotEqual(repaired['route']['room'], reopened['route']['room'])
        self.assertEqual(request(address, '/rooms/publish', repair)['route'], repaired['route'])
        request(address, '/rooms/' + room['id'] + '/withdraw', {'hostKey': host['hostKey'], 'instance': new_host['instance']})
        for retired in ({**host, 'open': False}, {**new_host, 'open': True}):
            with self.assertRaises(HTTPError) as withdrawn:
                request(address, '/rooms/publish', retired)
            self.assertEqual(withdrawn.exception.code, 412)
        with self.assertRaises(HTTPError) as unavailable:
            request(address, join, {**COMPAT, 'recovery': guest['recovery']})
        self.assertEqual(unavailable.exception.code, 404)

    def test_unauthorized_publish_and_public_nat_endpoint(self):
        _, address, port = self.server(advertised='198.51.100.7', advertised_port=10059)
        host = self.publisher()
        with self.assertRaises(HTTPError) as unauthorized:
            request(address, '/rooms/publish', {**host, 'publishKey': secrets.token_hex(32)})
        self.assertEqual(unauthorized.exception.code, 401)
        self.assertEqual(request(address, '/rooms'), [])
        room = request(address, '/rooms/publish', host)
        self.assertEqual((room['route']['address'], room['route']['port']), ('198.51.100.7', 10059))
        self.assertNotEqual(port, 10059)

    def test_both_roles_rebind_after_their_udp_endpoints_move(self):
        _, address, port = self.server()
        for role in ('host', 'guest'):
            with self.subTest(role=role):
                room, bound_host = self.publish_bound(address, port, self.publisher())
                guest = request(address, f"/routes/{room['id']}/join", COMPAT)
                host_key, guest_key = map(wire_ticket, (room['route'], guest['route']))
                mover, target = (host_key, guest_key) if role == 'host' else (guest_key, host_key)
                bound_guest = self.peer(port, guest_key)
                original, receiving = (bound_host, bound_guest) if role == 'host' else (bound_guest, bound_host)
                moved = self.resources.enter_context(new_socket())
                moved.connect(('127.0.0.1', port))
                time.sleep(3.1)
                moved.send(encode(mover, 1, 3, bytes(16)))
                challenge = moved.recv(4096)
                cookie = challenge[30:-16]
                self.assertEqual(challenge, encode(mover, 5, 3, cookie))
                moved.send(encode(mover, 6, 4, cookie))
                self.assertEqual(moved.recv(4096), encode(mover, 3, 4))
                original.send(encode(mover, 2, 5, b'old address'))
                moved.send(encode(mover, 2, 5, b'new address'))
                self.assertEqual(receiving.recv(4096), encode(target, 4, 3, b'new address'))

    def test_two_seat_recovery_expires_between_prunes(self):
        _, address, port = self.server()
        host = self.publisher()
        room, _ = self.publish_bound(address, port, host)
        join = f"/routes/{room['id']}/join"
        guest = request(address, join, COMPAT)
        proof = {**COMPAT, 'recovery': guest['recovery']}
        path = self.folder / 'private' / (uuid.UUID(room['id']).hex + '.guest')
        old = time.time() - 2 * 86400
        os.utime(path, (old, old))
        request(address, '/rooms/publish', host)
        self.assertGreater(path.stat().st_mtime, old + 86400)
        self.assertEqual(request(address, join, proof)['recovery'], guest['recovery'])
        expired = time.time() - 8 * 86400
        os.utime(path, (expired, expired))
        for republish in (False, True):
            if republish:
                request(address, '/rooms/publish', host)
            with self.assertRaises(HTTPError) as denied:
                request(address, join, proof)
            self.assertEqual(denied.exception.code, 404)
        self.assertNotEqual(request(address, join, COMPAT)['recovery'], guest['recovery'])

    def test_native_occupancy_preserves_guest_credential_without_udp(self):
        _, address, port = self.server()
        host = self.publisher()
        room, _ = self.publish_bound(address, port, host)
        join = f"/routes/{room['id']}/join"
        guest = request(address, join, COMPAT)
        path = (self.folder / 'private') / (uuid.UUID(room['id']).hex + '.guest')
        ago = time.time() - 30
        os.utime(path, (ago, ago))
        request(address, '/rooms/publish', {**host, 'players': 2})
        self.assertEqual(request(address, '/rooms')[0]['players'], 2)
        with self.assertRaises(HTTPError) as full:
            request(address, join, COMPAT)
        self.assertEqual(full.exception.code, 409)
        self.assertEqual(request(address, join, {**COMPAT, 'recovery': guest['recovery']})['recovery'], guest['recovery'])
        request(address, '/rooms/publish', host)
        with self.assertRaises(HTTPError) as reserved:
            request(address, join, COMPAT)
        self.assertEqual(reserved.exception.code, 409)
        self.assertEqual(request(address, join, {**COMPAT, 'recovery': guest['recovery']})['recovery'], guest['recovery'])

    def test_active_traffic_renews_managed_route(self):
        _, address, port = self.server(idle=5)
        host = self.publisher()
        room, sending = self.publish_bound(address, port, host)
        guest = request(address, f"/routes/{room['id']}/join", COMPAT)
        host_key, guest_key = map(wire_ticket, (room['route'], guest['route']))
        receiving = self.peer(port, guest_key)
        for sequence in range(3, 9):
            time.sleep(1)
            sending.send(encode(host_key, 1, sequence, bytes(16)))
            self.assertEqual(sending.recv(4096), encode(host_key, 3, sequence))
            receiving.send(encode(guest_key, 1, sequence, bytes(16)))
            self.assertEqual(receiving.recv(4096), encode(guest_key, 3, sequence))
        self.assertEqual(request(address, '/rooms/publish', host)['route']['room'], room['route']['room'])
        sending.send(encode(host_key, 2, 9, b'after first lease'))
        self.assertEqual(receiving.recv(4096), encode(guest_key, 4, 9, b'after first lease'))
        time.sleep(5.1)
        self.assertEqual(request(address, '/rooms'), [])
        self.assertNotEqual(request(address, '/rooms/publish', host)['route']['room'], room['route']['room'])

    def test_prunes_only_expired_recovery_records(self):
        _, address, _ = self.server()
        private = self.folder / 'private'
        stale = private / (uuid.uuid4().hex + '.guest')
        other = private / 'notes.guest'
        current = private / (uuid.uuid4().hex + '.guest')
        for path in (stale, other, current):
            path.write_bytes(secrets.token_bytes(32))
        old = time.time() - 8 * 24 * 3600
        for path in (stale, other):
            os.utime(path, (old, old))
        request(address, '/rooms/publish', self.publisher())
        self.assertFalse(stale.exists())
        self.assertTrue(other.exists() and current.exists())

    @unittest.skipIf(os.name == 'nt', 'POSIX process termination')
    def test_sigterm_stops_directory_and_udp(self):
        server, _, _ = self.server()
        server.process.terminate()
        self.assertEqual(server.process.wait(timeout=5), 0)


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--relay', required=True, type=Path)
    parser.add_argument('--out', required=True, type=Path)
    args = parser.parse_args()
    LobbyTest.binary = args.relay.resolve()
    LobbyTest.output = args.out.resolve()
    LobbyTest.output.mkdir(parents=True)
    unittest.main(argv=[__file__], verbosity=2)
