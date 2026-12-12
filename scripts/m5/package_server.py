"""Build self-contained M5 lobby server archives without the game installed."""
import argparse
import hashlib
import json
from pathlib import Path
import subprocess
import tarfile
from tempfile import TemporaryDirectory
from zipfile import ZIP_DEFLATED, ZipFile


ROOT = Path(__file__).resolve().parents[2]
PROJECT = ROOT / "src/M5Lobby/BetterConnection.M5Lobby.csproj"
RUNTIMES = ("win-x64", "linux-x64")
SERVER = "BetterConnection.M5Lobby"
START_GUIDE = """# Better Connection for STS lobby server

Quick start: extract to a writable directory. Double-click BetterConnection.M5Lobby.exe
or run ./start.sh on Linux with GNU screen. Use screen -r m5-lobby to attach. Edit server.json beside it for private HTTPS
and relay settings. See Server.md for upgrades, statistics and service examples.
Preserve private/ and your configuration when upgrading.

Legacy positional mode ignores server.json.
Extract the archive into a new directory. Start the native executable from a
terminal. The example binds the directory and UDP relay to IPv4 loopback.
The state directory is private and is resolved relative to the working directory.

Windows:  .\\BetterConnection.M5Lobby.exe serve-private-lobby .\\private 25568 25566 127.0.0.1
Linux:    ./BetterConnection.M5Lobby serve-private-lobby ./private 25568 25566 127.0.0.1

Run the same executable in a second terminal with:
export-invite ./private ./friends.m5invite "Friends' lobby" 127.0.0.1:25568

To generate the two files for a host in a new directory, run:
export-host ./private ./host-bundle "Friends' lobby" 127.0.0.1:25568

Hosts copy both generated files into the mod's servers directory. Guests only
need the .m5invite file. Use rotate-invites to revoke old invitations, stats to inspect
forwarding, and quit to stop. The archive includes the .NET runtime. Native OS
dependencies must still be present. See M5-private-invite.md for details.

The licenses/ directory contains the .NET and ASP.NET Core notices and
NuGet package metadata identifying the upstream source revisions.

For NAT forwarding, the argument order is:
serve-private-lobby state https-port udp-port bind-ip advertised-ip advertised-udp-port

The example above is intended for local runs. The directory and relay listen
on the specified address, with HTTPS on TCP and game traffic on UDP.
"""


def git(*args):
    return subprocess.check_output(["git", *args], cwd=ROOT, text=True).strip()


def publish(destination, runtime, sources, runtime_version):
    command = [
        "dotnet", "publish", str(PROJECT), "--configuration", "Release",
        "--runtime", runtime, "--self-contained", "true", "--output", str(destination),
        "-p:ContinuousIntegrationBuild=true", "-p:UseSharedCompilation=false",
    ]
    if runtime_version:
        command.append(f"-p:RuntimeFrameworkVersion={runtime_version}")
    for source in sources:
        command.extend(("--source", source))
    subprocess.run(command, cwd=ROOT, check=True)

    config = json.loads((destination / f"{SERVER}.runtimeconfig.json").read_text(encoding="utf-8"))
    frameworks = {f["name"]: f["version"] for f in config["runtimeOptions"]["includedFrameworks"]}
    required = (
        (f"{SERVER}.exe", "hostfxr.dll", "coreclr.dll")
        if runtime == "win-x64"
        else (SERVER, "libhostfxr.so", "libcoreclr.so")
    )
    if not all((destination / filename).is_file() for filename in required):
        raise RuntimeError(f"{runtime} publish is missing native or self-contained files")
    if not {"Microsoft.NETCore.App", "Microsoft.AspNetCore.App"} <= frameworks.keys():
        raise RuntimeError(f"{runtime} publish does not include both frameworks")
    return frameworks


def include_runtime_notices(destination, runtime, frameworks):
    assets = json.loads((PROJECT.parent / "obj/project.assets.json").read_text(encoding="utf-8"))
    package_roots = [Path(folder) for folder in assets["packageFolders"]]
    notices = destination / "licenses"
    notices.mkdir()
    for framework in ("Microsoft.NETCore.App", "Microsoft.AspNetCore.App"):
        package = f"{framework}.Runtime.{runtime}".lower()
        version = frameworks[framework]
        pack = next((root / package / version for root in package_roots
                     if (root / package / version).is_dir()), None)
        if pack is None:
            raise RuntimeError(f"cannot find notices for {package} {version}")
        framework_notice = pack / "THIRD-PARTY-NOTICES.TXT"
        (notices / f"{framework}-THIRD-PARTY-NOTICES.TXT").write_bytes(framework_notice.read_bytes())
        metadata = next(pack.glob("*.nuspec"))
        (notices / f"{framework}.nuspec").write_bytes(metadata.read_bytes())
        # Both frameworks carry the same .NET Foundation MIT grant.
        if framework == "Microsoft.NETCore.App":
            (notices / "DOTNET-LICENSE.TXT").write_bytes((pack / "LICENSE.TXT").read_bytes())


def archive_publish(publish_dir, out, runtime):
    files = sorted(p for p in publish_dir.rglob("*") if p.is_file() and p.suffix.lower() != ".pdb")
    stem = f"BetterConnection-M5Lobby-{runtime}"
    if runtime == "win-x64":
        archive = out / f"{stem}.zip"
        with ZipFile(archive, "x", ZIP_DEFLATED, compresslevel=6) as package:
            for path in files:
                package.write(path, path.relative_to(publish_dir).as_posix())
    else:
        archive = out / f"{stem}.tar.gz"
        with tarfile.open(archive, "x:gz", compresslevel=6) as package:
            for path in files:
                entry = package.gettarinfo(path, path.relative_to(publish_dir).as_posix())
                entry.uid = entry.gid = 0
                entry.uname = entry.gname = "root"
                entry.mode = 0o755 if path.name in (SERVER, "createdump", "start.sh") else 0o644
                with path.open("rb") as stream:
                    package.addfile(entry, stream)
    with archive.open("rb") as stream:
        checksum = hashlib.file_digest(stream, "sha256").hexdigest()
    return {"file": archive.name, "bytes": archive.stat().st_size, "sha256": checksum}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--out", type=Path, required=True, help="new output directory")
    parser.add_argument("--runtime", action="append", choices=RUNTIMES, help="repeat to select platforms")
    parser.add_argument("--runtime-version", help="optional exact framework patch version")
    parser.add_argument("--source", action="append", default=[], help="optional NuGet source")
    args = parser.parse_args()
    if git("status", "--porcelain"):
        parser.error("commit or isolate your changes before building a traced package")

    out = args.out.resolve()
    out.mkdir(parents=True)
    provenance = {
        "commit": git("rev-parse", "HEAD"),
        "tree": git("rev-parse", "HEAD^{tree}"),
        "sdk": subprocess.check_output(["dotnet", "--version"], cwd=ROOT, text=True).strip(),
    }
    records = {}
    out_manifest = out / "packages.json"
    for runtime in dict.fromkeys(args.runtime or RUNTIMES):
        with TemporaryDirectory(prefix=f".publish-{runtime}-", dir=out) as temp_dir:
            publish_dir = Path(temp_dir)
            frameworks = publish(publish_dir, runtime, args.source, args.runtime_version)
            include_runtime_notices(publish_dir, runtime, frameworks)
            (publish_dir / "LICENSE").write_bytes((ROOT / "LICENSE").read_bytes())
            (publish_dir / "README-server.md").write_text(START_GUIDE, encoding="utf-8")
            (publish_dir / "M5-private-invite.md").write_bytes((ROOT / "docs/M5-private-invite.md").read_bytes())
            deploy = ROOT / "scripts/m5/deploy"
            (publish_dir / "server.json").write_bytes((deploy / "server.example.json").read_bytes())
            (publish_dir / "Server.md").write_bytes((ROOT / "docs/Server.md").read_bytes())
            if runtime == "linux-x64":
                (publish_dir / "start.sh").write_bytes((deploy / "start.sh").read_bytes().replace(b"\r\n", b"\n"))
            build = {**provenance, "runtimeIdentifier": runtime, "frameworks": frameworks}
            (publish_dir / "server-build.json").write_text(json.dumps(build, indent=2) + "\n", encoding="utf-8")
            records[runtime] = {**archive_publish(publish_dir, out, runtime), "frameworks": frameworks}
        out_manifest.write_text(json.dumps({**provenance, "packages": records}, indent=2) + "\n", encoding="utf-8")
    print(out_manifest)


if __name__ == "__main__":
    main()
