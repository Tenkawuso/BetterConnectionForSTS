# M5-A 双人 UDP 中继试跑

原型基于公开版 [v0.4.4-m4](https://github.com/Tenkawuso/BetterConnectionForSTS/releases/tag/v0.4.4-m4)（`512c682`）。服务和桥接客户端是同一独立 .NET 8 工具。两名玩家都使用原版 M4 模组包，从游戏菜单建房和加入。服务机器仅需运行工具，无需安装游戏。

## 构建

在仓库根目录执行，服务端和桥接客户端通用同一个构建目录。

```powershell
dotnet publish src/M5Relay/BetterConnection.M5Relay.csproj -c Release -o out/m5a-relay
$relay = (Resolve-Path 'out/m5a-relay/BetterConnection.M5Relay.dll').Path
```

## 同机试跑

1. 在终端运行 `dotnet $relay serve "$env:LOCALAPPDATA/BetterConnectionForSts/m5-tickets"`。默认监听 `127.0.0.1:25566/UDP`。在服务终端输入 `create` 显式创建临时房。输出的目录内有 `host.ticket` 和 `guest.ticket`，只把客机文件交给该房的客机。路径可见，凭证内容不写入日志。票据只在当前服务进程和有效期内可用。
2. 房主用「多人模式 → 局域网联机」创建 ENet 房，指定本机地址 `127.0.0.1`、UDP `25565`。在另一终端运行 `dotnet $relay host <host.ticket 的路径> 25565`，等到 `relayReady role=Host`。
3. 客机运行 `dotnet $relay join <guest.ticket 的路径> 25567`，等到 `relayReady role=Guest`。在游戏 LAN 加入地址填 `127.0.0.1:25567`。选角、准备，按平常方式进行战斗。
4. 在服务终端输入 `stats` 检查同房间的 `h2gPackets`、`g2hPackets` 和字节数都在增加。只停止中继时，等待游戏自己的 ENet 超时即可观察到房主暂停。输入 `quit` 或按 Ctrl+C 停服，桥可分别按 Ctrl+C 退出。

服务启动参数为 `serve <票据目录> [监听 IPv4 [UDP 端口 [桥可达 IPv4 [票据秒数]]]]`。默认票据有效期 45 分钟。如果在隔离实验网络用不同机器，指定中继网卡的监听 IPv4 和桥接进程可达的 IPv4。绑定到明确网卡可以使回包使用同一来源地址。仅中继的指定 UDP 端口需要桥可达，游戏两端仍使用各自的回环地址。临时票据文件使用可信的文件通道传递，并在用户私有目录保存。

房间的两种独立密钥只用于验证数据报和角色，游戏流量在经过中继时不加密。中继先验证角色并确认原 UDP 来源能收到挑战，再固定该来源。服务重启、桥重启、客户端进程更换本地 UDP 端口或 NAT 映射变化需重新发放房间票据并走新局流程。大厅发现、线路刷新以及 M4 书签经中继重返原局属于后续 M5 工作。普通 M4 直连可完全独立运行。

## 自动验证

运行独立进程的 UDP 测试，使用 Python 3.11 或更高版本的标准库及上面构建的 DLL。

```powershell
python tests/m5/test_relay.py --relay $relay --out out/m5a-udp
```

Windows 游戏端需要复制出的固定游戏版本 `v0.114.0/a7b9a9c0`，并解压 v0.4.4-m4 的模组到该副本。准备一份合成配置模板，包含 `settings.save` 和 `modded/profile1/saves/progress.save`。每次使用新报告目录。脚本走原生 LAN 菜单，使用隔离的配置和日志，以非 Steam 模式运行。

```powershell
python tests/m5/run_game.py --game $game --template $template --out out/m5a-game --relay $relay
python tests/m5/run_game.py --game $game --template $template --out out/m5a-direct
python tests/m5/run_game.py --game $game --template $template --out out/m5a-cut --relay $relay --cut
```

双端同机结果只覆盖 Windows 回环链路。跨网络、NAT 和 Linux 分别验收。
