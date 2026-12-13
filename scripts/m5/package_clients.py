"""Package the two Windows clients from the same clean checkout as the server."""
import argparse
import hashlib
import json
from pathlib import Path
import subprocess
import zipfile

ROOT = Path(__file__).resolve().parents[2]
MOD = 'BetterConnectionForSts'
FILES = [MOD + '.dll', 'mod_manifest.json'] + [
    'BetterConnection.' + name + '.dll'
    for name in ['GameAdapter', 'Party', 'Persistence', 'Session', 'Transport']]


def git(*args):
    return subprocess.check_output(['git', *args], cwd=ROOT, text=True).strip()


def digest(data):
    return hashlib.sha256(data).hexdigest()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--game', required=True, type=Path)
    parser.add_argument('--out', required=True, type=Path)
    parser.add_argument('--source', action='append', default=[])
    args = parser.parse_args()
    out = args.out.resolve()
    game = args.game.resolve()
    release = json.loads((game/'release_info.json').read_text(encoding='utf-8-sig'))
    if (release['version'], release['commit']) != ('v0.115.0', '5b7e59a8'):
        parser.error('expected STS2 v0.115.0 / 5b7e59a8')
    sha, tree = git('rev-parse', 'HEAD'), git('rev-parse', 'HEAD^{tree}')
    if git('status','--porcelain'):
        parser.error('a clean checkout is required')
    out.mkdir(parents=True)
    records = {}
    for kind in ['Core','Lobby']:
        enabled = kind == 'Lobby'
        cmd = ['dotnet','build','src/ModEntry','-c','Release','--no-incremental',
               f'-p:EnableM5={str(enabled).lower()}',f'-p:Sts2GameDir={game}']
        for source in args.source:
            cmd.extend(['--source',source])
        subprocess.run(cmd, check=True, cwd=ROOT)
        folder = ROOT/'src/ModEntry/bin/Release/net8.0'
        adapter = (folder/'BetterConnection.GameAdapter.dll').read_bytes()
        if (b'M5LobbyRuntime' in adapter) != enabled:
            raise RuntimeError('unexpected M5 assembly configuration')
        payload = {MOD+'/'+name: (folder/name).read_bytes() for name in FILES}
        payload['LICENSE'] = (ROOT/'LICENSE').read_bytes()
        if enabled:
            payload[MOD+'/m5-lobby.enabled'] = b''
            payload[MOD+'/servers/'] = b''
            payload['M5-private-invite.md'] = (ROOT/'docs/M5-private-invite.md').read_bytes()
        payload['INSTALL.txt'] = (f'Better Connection for STS {kind} / {sha[:7]} / Windows v0.115.0\n'
            '退出游戏。Core 和 Lobby 二选一，不能同时安装。先备份旧模组目录到 mods 外，'
            '将压缩包中的 BetterConnectionForSts 文件夹放入游戏 mods 目录。保留原存档和书签。\n'
            'Core 使用多人菜单中的局域网入口，默认 UDP 25565。'
            'Lobby 还可以把大厅邀请放进 servers 目录。切回 Core 时请保留邀请备份。'
            '大厅房间需用 Lobby 重返。建议全队使用同一包。\n'
            'Close the game. Install only one edition. Back up the existing mod outside mods, '
            'then copy BetterConnectionForSts into mods. Keep your saves and bookmarks. '
            'Core supports LAN on UDP 25565. Lobby also supports invitations in servers/. '
            'Use Lobby to rejoin relayed sessions. Keep a backup of your invitations.\n').encode('utf-8-sig')
        payload['client-build.json'] = json.dumps(dict(commit=sha,tree=tree,edition=kind,
            game=release['version'],gameCommit=release['commit'],
            manifestVersion=json.loads(payload[MOD+'/mod_manifest.json'])['version']),indent=2).encode()
        archive = out/f'BetterConnection-{kind}-{sha[:7]}-win-x64.zip'
        with zipfile.ZipFile(archive, 'x') as z:
            for name, data in sorted(payload.items()):
                z.writestr(zipfile.ZipInfo(name), data, compress_type=zipfile.ZIP_DEFLATED)
        with zipfile.ZipFile(archive) as z:
            if z.testzip() or set(z.namelist()) != set(payload) or any(z.read(k)!=v for k,v in payload.items()):
                raise RuntimeError('archive verification failed')
        records[kind]=dict(file=archive.name,sha256=digest(archive.read_bytes()),
                           entries={k:digest(v) for k,v in payload.items()})
    if git('rev-parse','HEAD')!=sha or git('status','--porcelain'):
        raise RuntimeError('checkout changed during packaging')
    (out/'clients.json').write_text(json.dumps(dict(commit=sha,tree=tree,packages=records),indent=2))
    print('Verified both clients at',sha)


if __name__ == '__main__':
    main()
