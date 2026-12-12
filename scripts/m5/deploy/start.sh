#!/bin/sh
set -eu
umask 077
cd -P -- "$(dirname -- "$0")"
session=m5-lobby
if ! command -v screen >/dev/null 2>&1; then
    echo '请先安装 GNU screen。Ubuntu 可运行 sudo apt install screen' >&2
    exit 1
fi
if [ ! -x ./BetterConnection.M5Lobby ] || [ ! -r ./server.json ]; then
    echo '请检查同目录的 BetterConnection.M5Lobby 执行权限和 server.json。' >&2
    exit 1
fi
running() {
    screen -ls | grep -Eq '^[[:space:]]*[0-9]+\.m5-lobby[[:space:]]'
}
if running; then
    echo '已有 m5-lobby 会话。进入控制台请用 screen -r m5-lobby'
    exit 0
fi
screen -dmS "$session" ./BetterConnection.M5Lobby --config ./server.json
sleep 2
if ! running; then
    echo '启动失败。请运行 ./BetterConnection.M5Lobby --config ./server.json 查看错误。' >&2
    exit 1
fi
echo '已创建后台会话。用 screen -r m5-lobby 进入控制台，看到 lobbyReady 和 listening 后即可使用。'
echo '按 Ctrl+A 再按 D 离开控制台，输入 quit 停服。'
