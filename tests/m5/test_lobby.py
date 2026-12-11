"""Test the M5-B control plane and UDP route lifecycle without the game."""

import argparse
from contextlib import ExitStack
import json
import os
from pathlib import Path
import secrets
import socket
import time
import unittest
import uuid
from urllib.error import HTTPError, URLError
from urllib.request import Request, urlopen

from test_relay import Process, encode, new_socket, register


GAME = 'v0.114.0/a7b9a9c0'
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


def request(address, path, payload=None):
    data = None if payload is None else json.dumps(payload).encode()
    try:
        with urlopen(Request(address + path, data=data, headers={'Content-Type': 'application/json'}), timeout=3) as reply:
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
        self.assertNotEqual(request(address, join, COMPAT)['recovery'], guest['recovery'])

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
