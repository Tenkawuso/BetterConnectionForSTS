"""Run against a lobby DLL or extracted native server using temporary state only."""
import argparse
from contextlib import ExitStack
import json
from pathlib import Path
import shutil
import socket
import ssl
import subprocess
from tempfile import TemporaryDirectory
import unittest
from urllib.error import HTTPError
from urllib.request import Request, urlopen

from test_lobby import COMPAT, publisher, request
from test_private_invite import export_invitation
from smoke_server_package import peer
from test_relay import Process, encode


def free(kind):
    with socket.socket(socket.AF_INET, kind) as sock:
        sock.bind(("127.0.0.1", 0))
        return sock.getsockname()[1]


class ConfigTest(unittest.TestCase):
    def setUp(self):
        temporary = TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        self.root = Path(temporary.name)
        self.config = self.root / "server.json"
        self.cwd = self.root / "other"
        self.cwd.mkdir()
        self.state = self.root / "saved"
        self.http, self.udp = free(socket.SOCK_STREAM), free(socket.SOCK_DGRAM)
        self.data = dict(StateDirectory="saved", HttpsPort=self.http, RelayPort=self.udp,
                         StatsIntervalSeconds=0, LogMaxBytes=1024, LogBackups=2)
        self.command = (["dotnet"] if self.binary.suffix == ".dll" else []) + [str(self.binary)]

    def write(self, **extra):
        self.config.write_text(json.dumps({**self.data, **extra}), encoding="utf-8")

    def start(self, name, *args):
        service = Process(self.binary, self.root, name, "--config", self.config, *args, cwd=self.cwd)
        self.addCleanup(service.stop)
        service.wait(rf"lobbyReady=https://127\.0\.0\.1:{self.http}$")
        service.wait(rf"listening=127\.0\.0\.1:{self.udp}$")
        return service

    def reject(self, *args, expected=2):
        result = subprocess.run([*self.command, "--config", self.config, *args], cwd=self.cwd,
                                capture_output=True, timeout=6, input=b"quit\n")
        self.assertEqual(result.returncode, expected)
        self.assertNotIn(b"lobbyReady", result.stdout)
        return result.stderr

    def test_invalid_settings(self):
        self.reject()
        for bad in [dict(HttpsPort=65536), dict(ListenAddress="0.0.0.0"), dict(AdvertisedAddress="localhost"),
                    dict(RelayPort=0), dict(LogBackups=0), dict(MaxPlayersPerRoom=9), dict(MaxRooms=0),
                    dict(RoomCreationPolicy="Everyone"), dict(StatsIntervalSeconds=-1)]:
            self.write(**bad)
            self.reject()
        self.config.write_text('{"HttpsPort":1,"HttpsPort":2}')
        self.reject()
        self.write()
        self.reject("--Config", self.config)
        self.reject("--Bad", "123")
        self.assertFalse(self.state.exists())

    def test_busy_ports(self):
        for kind, field, marker in [(socket.SOCK_STREAM, "HttpsPort", b"TCP"),
                                    (socket.SOCK_DGRAM, "RelayPort", b"UDP")]:
            with socket.socket(socket.AF_INET, kind) as sock:
                sock.bind(("127.0.0.1", 0))
                if kind == socket.SOCK_STREAM:
                    sock.listen()
                self.write(**{field: sock.getsockname()[1]})
                self.assertIn(marker, self.reject(expected=1))
                self.assertFalse(self.state.exists())

    def test_double_click_from_other_directory(self):
        install = self.root / "install"
        install.mkdir()
        for item in self.binary.parent.iterdir():
            if item.is_file() and (item.suffix in (".dll", ".exe", ".so") or
                                   item.name.endswith((".deps.json", ".runtimeconfig.json")) or item == self.binary):
                shutil.copy2(item, install / item.name)
        installed = install / self.binary.name
        self.write(StatsIntervalSeconds=1)
        shutil.copyfile(self.config, install / "server.json")
        with Process(installed, self.root, "default", cwd=self.cwd) as service:
            service.wait(rf"lobbyReady=https://127\.0\.0\.1:{self.http}$")
            service.wait("rooms=0 hostReportedPlayers=0 onlineRoutes=0")
        self.assertTrue((install / "saved/lobby-tls.pfx").is_file())
        self.assertFalse((self.cwd / "saved").exists())

    def test_invitation_policy_and_room_ownership(self):
        address = f"https://127.0.0.1:{self.http}"
        self.write(RoomCreationPolicy="InvitedUsers", MaxPlayersPerRoom=3)
        with self.start("friends") as server, ExitStack() as scope:
            invite = export_invitation(self.binary, self.state, self.root / "a.m5invite", self.http)
            cert = ssl.get_server_certificate(("127.0.0.1", self.http), timeout=4)
            context = ssl.create_default_context(cadata=cert)
            auth = dict(context=context, access=invite["accessKey"])
            def policy():
                req = Request(address + "/rooms", headers={"X-M5-Access": auth["access"]})
                with urlopen(req, context=context, timeout=3) as reply:
                    self.assertEqual(reply.headers["X-M5-Max-Players"], "3")
                    return reply.headers["X-M5-Room-Creation"]
            self.assertEqual(policy(), "InvitedUsers")
            host = dict(publisher(self.state), publishKey="", ascension=5)
            def denied(body, key=None):
                with self.assertRaises(HTTPError) as exc:
                    request(address, "/rooms/publish", body, context=context, access=key)
                self.assertEqual(exc.exception.code, 401)
            denied(host)
            denied(publisher(self.state), "00" * 32)
            room = request(address, "/rooms/publish", host, **auth)
            peer(scope, self.udp, room["route"])
            request(address, "/rooms/publish", dict(host, open=False), **auth)
            listing, = request(address, "/rooms", **auth)
            self.assertEqual(listing["ascension"], 5)
            self.assertEqual(set(listing), {"id", "name", "game", "protocol", "players", "capacity", "ascension"})
            with self.assertRaises(HTTPError) as exc:
                request(address, "/rooms/" + room["id"] + "/withdraw",
                        dict(hostKey="00" * 32, instance=host["instance"]), **auth)
            self.assertEqual(exc.exception.code, 404)
            self.assertEqual(request(address, "/rooms", **auth), [listing])
            server.command("rotate-invites")
            server.wait("lobbyAccessRotated")
            denied(host, auth["access"])
            rotated = export_invitation(self.binary, self.state, self.root / "b.m5invite", self.http)
            auth["access"] = rotated["accessKey"]
            self.assertEqual(request(address, "/rooms/publish", host, **auth)["id"], room["id"])
        self.write(MaxPlayersPerRoom=3)
        with self.start("restricted"):
            self.assertEqual(policy(), "AuthorizedHosts")
            denied(host, auth["access"])
            request(address, "/rooms/publish", publisher(self.state), **auth)

    def test_restart_traffic_limits_and_rotation(self):
        self.write(HttpsPort=free(socket.SOCK_STREAM), MaxRooms=1, MaxPlayersPerRoom=2)
        address = f"https://127.0.0.1:{self.http}"
        with self.start("first", "--HttpsPort", self.http) as server, ExitStack() as scope:
            invite = export_invitation(self.binary, self.state, self.root / "test.m5invite", self.http)
            cert = ssl.get_server_certificate(("127.0.0.1", self.http), timeout=4)
            auth = dict(context=ssl.create_default_context(cadata=cert), access=invite["accessKey"])
            host = publisher(self.state)
            def publish(body):
                return request(address, "/rooms/publish", body, **auth)
            with self.assertRaises(HTTPError) as exc:
                publish(dict(host, capacity=3, protocol="m5-c3", roster=[]))
            self.assertEqual(exc.exception.code, 503)
            room = publish(host)
            sender, route = peer(scope, self.udp, room["route"])
            publish(dict(host, open=False))
            with self.assertRaises(HTTPError) as exc:
                publish(publisher(self.state))
            self.assertEqual(exc.exception.code, 503)
            entered = request(address, f"/routes/{room['id']}/join", COMPAT, **auth)
            receiver, ticket = peer(scope, self.udp, entered["route"])
            sender.send(encode(route, 2, 9, b"running"))
            self.assertEqual(receiver.recv(4096), encode(ticket, 4, 3, b"running"))
            server.command("stats")
            server.wait(r"rooms=1 hostReportedPlayers=1 onlineRoutes=1 udpRxBytes=[1-9]\d* udpTxBytes=[1-9]\d* uptimeSeconds=\d+")
            publish(dict(host, open=False, players=2))
            for _ in range(26):
                server.command("stats")
            server.wait("rooms=1 hostReportedPlayers=2 onlineRoutes=1")
        self.write()
        with self.start("second"):
            self.assertEqual(request(address, "/rooms", **auth), [])
        logs = sorted(self.state.glob("server.log*"))
        self.assertEqual([p.name for p in logs], ["server.log", "server.log.1", "server.log.2"])
        for path in logs:
            self.assertLessEqual(path.stat().st_size, 1024)
            for secret in [auth["access"], host["publishKey"], host["hostKey"], entered["recovery"]]:
                self.assertNotIn(secret, path.read_text(encoding="utf-8"))


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--relay", type=Path, required=True)
    ConfigTest.binary = parser.parse_args().relay.resolve()
    unittest.main(argv=[__file__], verbosity=2)
