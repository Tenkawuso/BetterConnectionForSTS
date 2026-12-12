"""Extract and smoke-test the native M5 server package on its target platform."""
import argparse
from contextlib import ExitStack
from dataclasses import dataclass
import hashlib
import json
import os
from pathlib import Path, PurePosixPath
import platform
import shutil
import socket
import tarfile
from tempfile import TemporaryDirectory
from urllib.error import HTTPError
from zipfile import ZipFile

from test_lobby import COMPAT, publisher, request, wire_ticket
from test_relay import Process, encode, new_socket, register


LOOPBACK = "127.0.0.1"
SERVER = "BetterConnection.M5Lobby"


def install_archive(archive, destination, windows):
    seen = set()

    def copy(name, stream, mode):
        path = PurePosixPath(name)
        if path.is_absolute() or not path.parts or ".." in path.parts or "\\" in name or ":" in name:
            raise ValueError(f"invalid package member {name!r}")
        target = destination.joinpath(*path.parts)
        key = name.casefold() if windows else name
        if key in seen:
            raise ValueError(f"duplicate package member {name!r}")
        seen.add(key)
        target.parent.mkdir(parents=True, exist_ok=True)
        with target.open("xb") as output:
            shutil.copyfileobj(stream, output)
        if not windows:
            target.chmod(mode & 0o777)

    if windows:
        with ZipFile(archive) as package:
            for entry in package.infolist():
                if not entry.is_dir():
                    with package.open(entry) as stream:
                        copy(entry.filename, stream, 0o644)
    else:
        with tarfile.open(archive, "r:gz") as package:
            for entry in package:
                if not entry.isfile():
                    raise ValueError(f"unexpected package member type {entry.name!r}")
                with package.extractfile(entry) as stream:
                    copy(entry.name, stream, entry.mode)


def start_server(scope, binary, work, name, http=0, udp=0):
    return scope.enter_context(
        Process(binary, work, name, "serve-lobby", "private", http, udp, LOOPBACK, cwd=work)
    )


def ports(service):
    http = int(service.wait(r"^lobbyReady=http://127\.0\.0\.1:(\d+)$", timeout=20).group(1))
    udp = int(service.wait(r"^listening=127\.0\.0\.1:(\d+)$").group(1))
    return http, udp


def peer(scope, udp, record):
    ticket = wire_ticket(record)
    connection = scope.enter_context(new_socket())
    connection.connect((LOOPBACK, udp))
    register(connection, ticket)
    return connection, ticket


@dataclass
class Room:
    id: str
    host_peer: socket.socket
    host_ticket: dict
    guest_peer: socket.socket
    guest_ticket: dict
    recovery: str


def two_player_room(scope, address, state, udp, name):
    registration = publisher(state, name)
    hosted = request(address, "/rooms/publish", registration)
    assert hosted["listed"] is False
    host_peer, host_ticket = peer(scope, udp, hosted["route"])
    listing = request(address, "/rooms/publish", {**registration, "open": False})
    assert listing["listed"] is True
    joined = request(address, f"/routes/{hosted['id']}/join", COMPAT)
    guest_peer, guest_ticket = peer(scope, udp, joined["route"])
    return Room(hosted["id"], host_peer, host_ticket, guest_peer, guest_ticket, joined["recovery"])


def verify_room_routes(address, state, udp):
    with ExitStack() as sockets:
        first = two_player_room(sockets, address, state, udp, "package A")
        second = two_player_room(sockets, address, state, udp, "package B")
        listing = request(address, "/rooms")
        assert {room["id"] for room in listing} == {first.id, second.id}
        assert all(room["players"] == room["capacity"] == 2 for room in listing)

        try:
            request(address, f"/routes/{first.id}/join", COMPAT)
        except HTTPError as error:
            assert error.code == 409
        else:
            raise AssertionError("full baseline room admitted a third player")

        for i, room in enumerate((first, second)):
            room.host_peer.send(encode(room.host_ticket, 2, 3, bytes((i, 0))))
            room.guest_peer.send(encode(room.guest_ticket, 2, 3, bytes((i, 1))))
        for i, room in enumerate((first, second)):
            assert room.guest_peer.recv(4096) == encode(room.guest_ticket, 4, 3, bytes((i, 0)))
            assert room.host_peer.recv(4096) == encode(room.host_ticket, 4, 3, bytes((i, 1)))

        for i, room in enumerate((second, first)):
            refreshed = request(address, f"/routes/{room.id}/join", {**COMPAT, "recovery": room.recovery})
            guest, ticket = peer(sockets, udp, refreshed["route"])
            assert ticket["Key"] != room.guest_ticket["Key"]
            payload = bytes((i, 2))
            guest.send(encode(ticket, 2, 3, payload))
            assert room.host_peer.recv(4096) == encode(room.host_ticket, 4, 4, payload)


def smoke(binary, root, windows, report):
    work = root / "work"
    work.mkdir()
    state = work / "private"
    with ExitStack() as processes:
        first = start_server(processes, binary, work, "first")
        http, udp = ports(first)
        address = f"http://{LOOPBACK}:{http}"
        assert request(address, "/rooms") == []
        assert (state / "publish.ticket").is_file()
        verify_room_routes(address, state, udp)
        report["loopbackRooms"] = 2
        report["baselineCapacity"] = 2
        report["fullRoomRejectedAndReverseRouteRefresh"] = True

        with new_socket() as occupied_udp, socket.socket(socket.AF_INET, socket.SOCK_STREAM) as occupied_http:
            occupied_http.bind((LOOPBACK, 0))
            occupied_http.listen()
            conflicts = (
                ("udp-conflict", 0, occupied_udp.getsockname()[1]),
                ("http-conflict", occupied_http.getsockname()[1], 0),
            )
            for name, http_port, udp_port in conflicts:
                blocked = start_server(processes, binary, work, name, http_port, udp_port)
                assert blocked.process.wait(timeout=15) != 0
                assert "lobbyReady=" not in blocked.log()
                report[name] = blocked.log().strip()

        first.command("quit")
        assert first.process.wait(timeout=10) == 0
        second = start_server(processes, binary, work, "restart", http, udp)
        assert ports(second) == (http, udp)
        assert request(address, "/rooms") == []
        report["quitAndRebindSamePorts"] = True
        if windows:
            second.command("quit")
        else:
            second.process.terminate()
        assert second.process.wait(timeout=10) == 0
        if not windows:
            report["sigtermExit"] = True


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("archive", type=Path)
    parser.add_argument("--report", type=Path, required=True)
    args = parser.parse_args()
    system = platform.system()
    windows = system == "Windows"
    machine = platform.machine().lower()
    if system not in ("Windows", "Linux") or machine not in ("amd64", "x86_64"):
        parser.error(f"this smoke requires Windows x64 or Linux x64, got {system} {machine}")
    runtime = "win-x64" if windows else "linux-x64"
    archive = args.archive.resolve()
    if not archive.name.endswith(f"{runtime}.zip" if windows else f"{runtime}.tar.gz"):
        parser.error(f"provide the {runtime} native archive")
    with archive.open("rb") as stream:
        checksum = hashlib.sha256()
        for chunk in iter(lambda: stream.read(1024 * 1024), b""):
            checksum.update(chunk)
    report = {"archive": archive.name, "sha256": checksum.hexdigest(), "os": platform.platform()}
    try:
        with TemporaryDirectory(prefix="bc-m5-package-") as folder:
            root = Path(folder)
            install = root / "install"
            install.mkdir()
            install_archive(archive, install, windows)
            report["build"] = json.loads((install / "server-build.json").read_text(encoding="utf-8"))
            assert report["build"]["runtimeIdentifier"] == runtime
            license_dir = install / "licenses"
            assert (license_dir / "DOTNET-LICENSE.TXT").is_file()
            assert all((license_dir / f"{name}-THIRD-PARTY-NOTICES.TXT").is_file()
                       for name in report["build"]["frameworks"])
            settings = json.loads((install / "server.json").read_text(encoding="utf-8"))
            assert settings["ListenAddress"] == LOOPBACK and settings["StateDirectory"] == "private"
            assert (install / "Server.md").is_file() and not (install / "private").exists()
            if not windows:
                launcher = install / "start.sh"
                assert launcher.stat().st_mode & 0o111 and launcher.read_bytes().startswith(b"#!/bin/sh\n")
                assert not any((install / name).exists() for name in ("compose.yaml", "m5-lobby.service"))
            binary = install / (f"{SERVER}.exe" if windows else SERVER)
            smoke(binary, root, windows, report)
        report["passed"] = True
    except Exception as exc:
        report["passed"] = False
        report["error"] = str(exc)
        raise
    finally:
        output = args.report.resolve()
        output.parent.mkdir(parents=True, exist_ok=True)
        output.write_text(json.dumps(report, indent=2) + "\n", encoding="utf-8")
        print(output)


if __name__ == "__main__":
    main()
