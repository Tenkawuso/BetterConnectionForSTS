"""Exercise the standalone relay and bridges over real IPv4 UDP."""

import argparse
import base64
from contextlib import ExitStack
from datetime import datetime, timezone
import hashlib
import hmac
import json
import os
import re
import socket
import struct
import subprocess
from pathlib import Path
import time
import unittest
import uuid


def wait_for(predicate, message, timeout=10):
    end = time.monotonic() + timeout
    while time.monotonic() < end:
        if found := predicate():
            return found
        time.sleep(0.04)
    raise AssertionError(message)


class Process:
    def __init__(self, binary, folder, name, *args, cwd=None):
        self.log_path = folder / f'{name}.log'
        self.service = not args or args[0] in ('serve', 'serve-lobby', 'serve-private-lobby') or str(args[0]).startswith('--')
        launcher = ['dotnet', str(binary)] if Path(binary).suffix.lower() == '.dll' else [str(binary)]
        with self.log_path.open('wb') as stream:
            self.process = subprocess.Popen([*launcher, *map(str, args)], cwd=cwd, stdin=subprocess.PIPE,
                                            stdout=stream, stderr=subprocess.STDOUT, text=True,
                                            creationflags=subprocess.CREATE_NO_WINDOW if os.name == 'nt' else 0)

    def __enter__(self):
        return self

    def __exit__(self, *_):
        self.stop()

    def log(self):
        return self.log_path.read_text(encoding='utf-8', errors='replace')

    def wait(self, pattern, timeout=10, offset=0):
        return wait_for(lambda: re.search(pattern, self.log()[offset:], re.MULTILINE), pattern, timeout)

    def command(self, command):
        self.process.stdin.write(command + '\n')
        self.process.stdin.flush()

    def stop(self):
        if self.process.poll() is None:
            if self.service:
                self.command('quit')
            else:
                self.process.terminate()
            try:
                self.process.wait(timeout=5)
            except subprocess.TimeoutExpired:
                self.process.kill()
                self.process.wait(timeout=5)
        self.process.stdin.close()


def create_room(service):
    offset = len(service.log())
    service.command('create')
    return Path(service.wait(r'^roomCreated=(.+)$', offset=offset).group(1))


def stats(service, room):
    offset = len(service.log())
    service.command('stats')
    line = service.wait(rf'^room={room.name}\b[^\n]*', offset=offset).group(0)
    return {field: int(value) for field, value in re.findall(r'(\w+(?:Packets|Bytes))=(\d+)', line)}


def new_socket():
    sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    sock.bind(('127.0.0.1', 0))
    sock.settimeout(3)
    return sock


def encode(ticket, kind, sequence, payload=b''):
    key = base64.b64decode(ticket['Key'])
    room = uuid.UUID(ticket['Room']).bytes
    content = struct.pack('!4sBB16sQ', b'BCR\x01', kind, ticket['Role'], room, sequence) + payload
    return content + hmac.digest(key, content, hashlib.sha256)[:16]


def register(sock, ticket, wrong_origin=None):
    sock.send(encode(ticket, 1, 1, bytes(16)))
    reply = sock.recv(4096)
    cookie = reply[30:-16]
    assert len(cookie) == 16 and reply == encode(ticket, 5, 1, cookie), 'missing authenticated challenge'
    confirm = encode(ticket, 6, 2, cookie)
    if wrong_origin is not None:
        wrong_origin(confirm)
    sock.send(confirm)
    assert sock.recv(4096) == encode(ticket, 3, 2), 'missing authenticated Ready response'


class RelayTest(unittest.TestCase):
    def setUp(self):
        self.folder = self.output / self._testMethodName
        self.folder.mkdir()
        self.resources = self.enterContext(ExitStack())

    def start(self, name, *args):
        return self.resources.enter_context(Process(self.binary, self.folder, name, *args))

    def service(self, lifetime=45, port=0, ticket_dir='tickets'):
        process = self.start('server', 'serve', self.folder / ticket_dir, '127.0.0.1', port, '127.0.0.1', lifetime)
        listening = process.wait(r'listening=127\.0\.0\.1:(\d+)')
        return process, int(listening.group(1))

    def udp(self, port=None):
        sock = self.resources.enter_context(new_socket())
        if port:
            sock.connect(('127.0.0.1', port))
        return sock

    def silence(self, sock):
        timeout = sock.gettimeout()
        sock.settimeout(0.2)
        try:
            with self.assertRaises(TimeoutError):
                sock.recv(4096)
        finally:
            sock.settimeout(timeout)

    def test_listener_requires_specific_ipv4(self):
        relay = self.start('rejected-bind', 'serve', self.folder / 'tickets', '0.0.0.0', 0, '127.0.0.1')
        self.assertEqual(relay.process.wait(timeout=5), 2)
        self.assertIn('specific IPv4 address', relay.log())

    def test_redirected_output_preserves_unicode_ticket_path(self):
        ticket_dir = '票据'
        try:
            os.fsencode(ticket_dir)
        except UnicodeEncodeError:
            self.skipTest('Filesystem encoding cannot represent the Unicode fixture')
        relay, _ = self.service(ticket_dir=ticket_dir)
        room = create_room(relay)
        self.assertEqual(room.parent, self.folder / ticket_dir)
        self.assertTrue((room / 'guest.ticket').is_file())

    def test_two_bridges_preserve_datagrams(self):
        relay, _ = self.service()
        room = create_room(relay)
        host_game = self.udp()
        with new_socket() as probe:
            guest_port = probe.getsockname()[1]
        host = self.start('host', 'host', room / 'host.ticket', host_game.getsockname()[1])
        guest = self.start('guest', 'join', room / 'guest.ticket', guest_port)
        host.wait('relayReady role=Host')
        guest.wait('relayReady role=Guest')
        guest_game = self.udp(guest_port)

        inbound = b'\x00\x17\xff' + bytes(range(256))
        response = b'\x05\x00' * 690
        guest_game.send(inbound)
        original, host_bridge = host_game.recvfrom(4096)
        self.assertEqual(original, inbound)
        self.assertEqual(host_bridge[0], '127.0.0.1')
        self.assertNotEqual(host_bridge[1], guest_game.getsockname()[1])
        host_game.sendto(response, host_bridge)
        self.assertEqual(guest_game.recv(4096), response)
        self.assertEqual(stats(relay, room), {'h2gPackets': 1, 'h2gBytes': len(response),
                                             'g2hPackets': 1, 'g2hBytes': len(inbound)})

    def test_isolation_authentication_reordering_and_replay(self):
        relay, port = self.service()
        first, second = create_room(relay), create_room(relay)
        host_pass = json.loads((first / 'host.ticket').read_bytes())
        guest_pass = json.loads((first / 'guest.ticket').read_bytes())
        other_pass = json.loads((second / 'guest.ticket').read_bytes())
        host, guest, other, stranger = (self.udp(port) for _ in range(4))
        register(host, host_pass)
        def confirm_from_wrong_address(packet):
            stranger.send(packet)
            self.silence(stranger)
        register(guest, guest_pass, confirm_from_wrong_address)
        register(other, other_pass)

        stranger.send(encode(guest_pass, 1, 3, bytes(16)))
        self.silence(stranger)  # The second address must not replace the already-bound endpoint.
        guest.send(encode({**guest_pass, 'Key': host_pass['Key']}, 2, 3, b'wrong role key'))
        guest.send(encode({**guest_pass, 'Room': other_pass['Room']}, 2, 3, b'wrong room key'))
        guest.send(encode(guest_pass, 2, 3, bytes(2049)))
        self.silence(host)

        guest.send(encode(guest_pass, 2, 4, b'new'))
        guest.send(encode(guest_pass, 2, 3, b'reordered'))
        self.assertEqual(host.recv(4096), encode(host_pass, 4, 3, b'new'))
        self.assertEqual(host.recv(4096), encode(host_pass, 4, 4, b'reordered'))
        guest.send(encode(guest_pass, 2, 4, b'new'))
        self.silence(host)
        self.silence(other)
        self.assertEqual(stats(relay, second)['g2hPackets'], 0)
        for key in (host_pass['Key'], guest_pass['Key'], other_pass['Key']):
            self.assertNotIn(key, relay.log())

    def test_expired_room_and_cli_ticket_errors(self):
        relay, port = self.service(lifetime=2)
        room = create_room(relay)
        host_pass = json.loads((room / 'host.ticket').read_bytes())
        host = self.udp(port)
        register(host, host_pass)
        wrong_role = self.start('wrong-role', 'join', room / 'host.ticket', 25567)
        self.assertEqual(wrong_role.process.wait(timeout=5), 1)
        self.assertIn('Check arguments, ticket role and expiration', wrong_role.log())
        time.sleep(2.05)
        host.send(encode(host_pass, 1, 3, bytes(16)))
        self.silence(host)
        expired = self.start('expired', 'host', room / 'host.ticket', 25565)
        self.assertEqual(expired.process.wait(timeout=5), 1)
        self.assertIn('Check arguments, ticket role and expiration', expired.log())

    def test_restart_invalidates_an_unexpired_room(self):
        relay, port = self.service()
        room = create_room(relay)
        host_pass = json.loads((room / 'host.ticket').read_bytes())
        host = self.udp(port)
        register(host, host_pass)
        relay.stop()
        self.assertEqual(relay.process.returncode, 0)
        new = self.start('server-restarted', 'serve', self.folder / 'tickets', '127.0.0.1', port)
        new.wait(rf'listening=127\.0\.0\.1:{port}\b')
        self.assertGreater(datetime.fromisoformat(host_pass['Expires']), datetime.now(timezone.utc))
        host.send(encode(host_pass, 1, 3, bytes(16)))
        self.silence(host)


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--relay', required=True, type=Path)
    parser.add_argument('--out', required=True, type=Path)
    args = parser.parse_args()
    RelayTest.binary = args.relay.resolve()
    RelayTest.output = args.out.resolve()
    RelayTest.output.mkdir(parents=True)
    unittest.main(argv=[__file__], verbosity=2)
