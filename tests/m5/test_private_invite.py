"""Exercise private lobby authorization and credential lifetime on loopback."""
import argparse
from pathlib import Path
import json
import os
import secrets
import ssl
import socket
import subprocess
from tempfile import TemporaryDirectory
from urllib.error import HTTPError, URLError
import uuid

from test_lobby import COMPAT, publisher, request, wire_ticket
from test_relay import Process, new_socket, register


def launch_private(binary, folder, name="private", state=None, http=0, advertised="127.0.0.1", udp=0, advertised_port=0, invited=False):
    state = state or folder / "private"
    if invited:
        with socket.socket() as tcp, new_socket() as probe:
            tcp.bind(("127.0.0.1", 0))
            config = folder / "test-server.json"
            config.write_text(json.dumps(dict(StateDirectory=str(state), RoomCreationPolicy="InvitedUsers", MaxPlayersPerRoom=5,
                HttpsPort=http or tcp.getsockname()[1], RelayPort=udp or probe.getsockname()[1],
                AdvertisedAddress=advertised, AdvertisedRelayPort=advertised_port or None)), encoding="utf-8")
        service = Process(binary, folder, name, "--config", config)
    else:
        service = Process(binary, folder, name, "serve-private-lobby", state, http, udp, "127.0.0.1", advertised, advertised_port)
    try:
        port = int(service.wait(r"lobbyReady=https://127\.0\.0\.1:(\d+)").group(1))
        udp = int(service.wait(r"listening=127\.0\.0\.1:(\d+)").group(1))
        certificate = ssl.get_server_certificate(("127.0.0.1", port), timeout=4)
        return service, port, udp, ssl.create_default_context(cadata=certificate)
    except BaseException:
        service.stop()
        raise


def export_invitation(binary, state, output, port, address="127.0.0.1"):
    command = ["dotnet", str(binary)] if binary.suffix.lower() == ".dll" else [str(binary)]
    subprocess.run([*command, "export-invite", str(state), str(output), "Private test lobby",
                    f"{address}:{port}"], capture_output=True, check=True, timeout=10)
    return json.loads(output.read_text(encoding="utf-8"))


def host_export_command(binary, state, output, port):
    command = ["dotnet", str(binary)] if binary.suffix.lower() == ".dll" else [str(binary)]
    return [*command, "export-host", str(state), str(output), "Private test lobby", f"127.0.0.1:{port}"]


def export_host_bundle(binary, state, output, port):
    result = subprocess.run(host_export_command(binary, state, output, port), capture_output=True, check=True, timeout=10)
    invitations = list(output.glob("*.m5invite"))
    assert len(invitations) == 1
    invitation, = invitations
    fingerprint = json.loads(invitation.read_text(encoding="utf-8"))["fingerprint"]
    assert invitation.stem == fingerprint
    ticket = output / f"{fingerprint}.publish.ticket"
    assert set(output.iterdir()) == {invitation, ticket}
    assert ticket.read_bytes().strip() not in result.stdout + result.stderr
    return invitation, ticket


def windows_acl(path, add_rule=False):
    command = "$ErrorActionPreference = 'Stop'; $path = $env:M5_TEST_ACL_PATH; $acl = [IO.File]::GetAccessControl($path);"
    if add_rule:
        command += ("$sid = [Security.Principal.SecurityIdentifier]::new('S-1-5-18');"
                    "$acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($sid, 'Read', 'Allow'));"
                    "[IO.File]::SetAccessControl($path, $acl); $acl = [IO.File]::GetAccessControl($path);")
    command += "$acl.GetSecurityDescriptorSddlForm([Security.AccessControl.AccessControlSections]::Access)"
    descriptor = subprocess.check_output(["powershell.exe", "-NoProfile", "-NonInteractive", "-Command", command],
                                         env={**os.environ, "M5_TEST_ACL_PATH": str(path)}, text=True, timeout=15).strip()
    return descriptor.replace("D:PAI", "D:P", 1)


def verify(binary, folder):
    if os.name == "nt":
        legacy = folder / "legacy"
        legacy.mkdir()
        ticket = legacy / "publish.ticket"
        original = secrets.token_hex(32)
        ticket.write_text(original, encoding="ascii")
        service, *_ = launch_private(binary, folder, name="legacy-server", state=legacy)
        with service:
            assert windows_acl(ticket).startswith("D:P")
            assert ticket.read_text(encoding="ascii") == original

    state = folder / "private"
    service, port, udp, context = launch_private(binary, folder)
    with service:
        endpoint = f"https://127.0.0.1:{port}"
        first = export_invitation(binary, state, folder / "initial.m5invite", port)
        files = [state / "lobby-tls.pfx", state / "lobby-access.key", state / "publish.ticket"]
        if os.name == "nt":
            assert all(windows_acl(path).startswith("D:P") for path in [*files, folder / "initial.m5invite"])
            original_acls = [windows_acl(path, add_rule=True) for path in files]
        access = first["accessKey"]
        bundle = folder / "host-bundle"
        invite, ticket = export_host_bundle(binary, state, bundle, port)
        assert first == json.loads(invite.read_text(encoding="utf-8"))
        publish_key = (state / "publish.ticket").read_text(encoding="utf-8").strip()
        assert ticket.read_text(encoding="ascii").strip() == publish_key
        if os.name == "nt":
            assert all(windows_acl(path).startswith("D:P") for path in (invite, ticket))
        else:
            assert bundle.stat().st_mode & 0o777 == 0o700
            assert all(path.stat().st_mode & 0o777 == 0o600 for path in (invite, ticket))
        before = {path: path.read_bytes() for path in (invite, ticket)}
        denied = subprocess.run(host_export_command(binary, state, bundle, port), capture_output=True, timeout=10)
        assert denied.returncode != 0
        assert {path: path.read_bytes() for path in (invite, ticket)} == before
        assert set(bundle.iterdir()) == {invite, ticket}
        assert request(endpoint, "/rooms", context=context, access=access) == []
        try:
            request(f"http://127.0.0.1:{port}", "/rooms")
        except HTTPError as error:
            assert error.code in (400, 401)
        except (OSError, URLError):
            pass
        else:
            raise AssertionError("Plain HTTP unexpectedly accessed the private directory")

        publish = publisher(state)
        try:
            request(endpoint, "/rooms/publish", {**publish, "publishKey": access},
                    context=context, access=access)
        except HTTPError as error:
            assert error.code == 401
        else:
            raise AssertionError("A guest invitation granted host publishing")
        hosted = request(endpoint, "/rooms/publish", publish, context=context, access=access)
        with new_socket() as host:
            host.connect(("127.0.0.1", udp))
            register(host, wire_ticket(hosted["route"]))
            renew = {**publish, "open": False}
            assert request(endpoint, "/rooms/publish", renew, context=context, access=access)["listed"]
            room = hosted["id"]
            join = f"/routes/{room}/join"
            recovery = request(endpoint, join, COMPAT, context=context, access=access)["recovery"]
            recover = {**COMPAT, "recovery": recovery}
            routes = [("/rooms", None), (join, COMPAT), (join, recover),
                      ("/rooms/publish", renew),
                      (f"/rooms/{room}/withdraw", {"hostKey": publish["hostKey"], "instance": publish["instance"]})]

            def deny(key):
                for path, payload in routes:
                    try:
                        request(endpoint, path, payload, context=context, access=key)
                    except HTTPError as error:
                        assert error.code == 401, (path, error.code)
                    else:
                        raise AssertionError(f"Unauthorized access to {path.split('/')[1]}")

            deny(None)
            deny(secrets.token_hex(32))
            if os.name == "nt":
                with files[1].open("rb") as locked_key:
                    service.command("rotate-invites")
                    service.wait(r"^Could not save a new lobby access key\.$")
                    assert locked_key.read().hex().upper() == access
                    assert files[1].read_bytes().hex().upper() == access
                    assert request(endpoint, join, recover, context=context, access=access)["recovery"] == recovery
            service.command("rotate-invites")
            service.wait(r"^lobbyAccessRotated$")
            rotated = export_invitation(binary, state, folder / "rotated.m5invite", port)
            assert rotated["fingerprint"] == first["fingerprint"]
            assert rotated["accessKey"] != access
            deny(access)
            assert request(endpoint, join, recover, context=context, access=rotated["accessKey"])["recovery"] == recovery
            assert all(secret not in service.log() for secret in (access, rotated["accessKey"], publish["publishKey"]))

    with Process(binary, folder, "downgrade", "serve-lobby", state, 0, 0) as refused:
        assert refused.process.wait(5) == 2
        assert "requires serve-private-lobby" in refused.log()

    service, port, _, context = launch_private(binary, folder, name="restart", state=state, http=port, advertised="192.0.2.18")
    with service:
        if os.name == "nt":
            assert [windows_acl(path) for path in files] == original_acls
        restarted = export_invitation(binary, state, folder / "restart.m5invite", port)
        assert restarted == rotated
        moved = export_invitation(binary, state, folder / "moved.m5invite", port, address="192.0.2.18")
        assert moved == {**rotated, "endpoint": f"192.0.2.18:{port}"}
        assert request(endpoint, "/rooms", context=context, access=rotated["accessKey"]) == []
        try:
            request(endpoint, "/rooms", context=context, access=access)
        except HTTPError as error:
            assert error.code == 401
        else:
            raise AssertionError("Restart revived an old invitation")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--relay", required=True, type=Path)
    args = parser.parse_args()
    with TemporaryDirectory(prefix="m5-private-lobby-") as temp:
        verify(args.relay.resolve(), Path(temp))
    print("PASS private TLS directory, authorization, separate host key, rotation, restart and downgrade refusal")
