# M5-B 房间目录和中继恢复

基线是 M5-A 的公开分支提交 `0cac91c`，对应本地提交 `01847dd`。Windows 游戏版本为《杀戮尖塔 2》`v0.114.0/a7b9a9c0`。目录服务和游戏客户端分开构建，目录只提供房间列表及中继授权，座位与战斗状态仍由游戏房主和 M4 核对。

## 本机试跑

私密服务器和单文件邀请见 [M5 私密大厅](M5-private-invite.md)。以下为旧版回环目录的复验步骤。

1. 房间目录服务端需要 .NET 8 ASP.NET Core Runtime。解压服务端包后运行 `BetterConnection.M5Lobby.exe serve-lobby <私有状态目录>`。默认目录为 `http://127.0.0.1:25568`，中继为 `127.0.0.1:25566/UDP`。服务首次启动会在状态目录生成 `publish.ticket`，只把其内容经可信渠道交给有权发布房间的房主。服务端可输入 `stats` 查看转发量，输入 `quit` 停止。
2. 退出游戏，把旧模组移出 `mods`，将 Windows 客户端 ZIP 中的 `BetterConnectionForSts` 目录放入 `mods`。进入「多人模式 → 房间列表」。本地使用默认目录地址。房主输入房名和发布授权码后点「建房并发布」，等选角大厅显示已发布。房主可在选角大厅撤下或重新发布。客机浏览和加入房间不需要这个授权码。
3. 客机在「房间列表」刷新并点选房间，再点「加入选中房间」。选角和准备仍使用游戏原生大厅。房主开局后房间从列表撤下，原客机仍可使用主菜单的「重返上一局」。
4. 验证战斗恢复时，让客机打出「生存者」，在等待弃牌时关闭客机。房主保持运行。客机重启后点「重返上一局」，完成原选择，再打出一张牌并核对两端能量。房主退出或崩溃时，由原房主点「从检查点重新开房」，客机再用「重返上一局」。遇到备份确认，核对界面显示的回退位置。
5. 退出游戏并把 `m5-lobby.enabled` 移出模组目录后重启即可关闭房间列表。普通局域网仍使用原来的建房和地址加入，默认本地游戏端口为 UDP 25565。也可直接换回公开 M4 包。中继对局的书签需要开启扩展才可刷新线路。

目录停止时，已绑定的中继仍可转发。服务终端的 `directory-stop` 和 `directory-start` 只停启 HTTP 目录。整个进程重启会丢失当前 UDP 映射，应保留原私有状态目录，等仍在运行的房主重新绑定后再重返。客机线路刷新会使同一房间的上一条客机线路失效。已认证的流量会延长中继线路租期，默认连续空闲六小时后才过期。已结束房间的客机恢复凭据保留约七天。

## 构建与复验

```powershell
$env:STS2_GAME_DIR = 'C:\Games\Slay the Spire 2'
dotnet build src/ModEntry/BetterConnection.ModEntry.csproj -c Release -p:EnableM5=true
dotnet publish src/M5Lobby/BetterConnection.M5Lobby.csproj -c Release -o out/m5-b-server
dotnet publish src/M5Relay/BetterConnection.M5Relay.csproj -c Release -o out/m5-b-standalone
```

客户端取 `src/ModEntry/bin/Release/net8.0/` 下的 `BetterConnection*.dll` 和 `mod_manifest.json`，并在模组目录放置空文件 `m5-lobby.enabled`。服务端产物中包含 DLL、运行配置和本系统的启动程序。默认构建属性省略 `EnableM5` 即构建不含 M5 客户端的版本。M5-A 独立中继及桥接命令仍可用基础 .NET 8 运行时运行。

独立 UDP、目录测试和游戏脚本需要 Python 3.11 或更高版本。各次用独立的输出目录。游戏脚本需要隔离的游戏副本和合成 profile，模板中包含 `settings.save` 与 `modded/profile1/saves/progress.save`。

```powershell
$relay = 'out/m5-b-standalone/BetterConnection.M5Relay.dll'
$lobby = 'out/m5-b-server/BetterConnection.M5Lobby.dll'
python tests/m5/test_relay.py --relay $relay --out out/m5-b-udp
python tests/m5/test_lobby.py --relay $lobby --out out/m5-b-catalog
python tests/m5/run_lobby_game.py --game $game --template $template --relay $lobby --out out/m5-b-menu
python tests/m5/run_lobby_game.py --game $game --template $template --relay $lobby --out out/m5-b-checkpoint --checkpoint backup
```

## 公网中继实测

2026-12-11 使用构建 `eb26b5a`（源码树 `f769b91`）实测。同一台 Windows 电脑运行房主和客机两个独立游戏实例，Ubuntu 22.04.5 LTS 中继在 `screen` 中运行。公网 UDP `10059` 转发到服务端 UDP `25565`。房间目录通过 SSH 隧道访问回环 HTTP，游戏 UDP 经公网中继双向转发。房主的游戏端口仅绑定 Windows 回环地址。

- 客机从游戏内「房间列表」加入，双方打完首战，原生奖励界面的状态摘要一致。
- 第二场战斗中主动断开客机并重启游戏。客机点「重返上一局」取得新中继线路，回到原座位，恢复的战斗状态与断线前一致。
- 重连后客机打出一张「打击」，两端各结算一次，能量均从 3 降到 2。整轮零状态分歧、零模组错误。

测试结束后，中继服务已退出并释放 UDP 和 HTTP 端口。实测覆盖 Windows 单机双端与远端 Ubuntu 之间的公网中继。两台独立玩家设备分处不同网络、公开 HTTPS 目录及 Steam 仍待验证。

## 双机跨网络复验

使用两处独立网络和一台已具备可达 IPv4 UDP 与 HTTPS 入口的测试节点。若服务端内侧 UDP `25565` 被映射成外侧 UDP `10059`，启动参数为 `serve-lobby <私有状态目录> 25568 25565 <本机网卡IPv4> <对外IPv4> 10059`。HTTPS 入口转发到同节点的回环目录端口。两端在游戏里填同一 HTTPS 目录地址，使用房间列表进入对局，按上面的弃牌恢复流程执行，同时记录中继双向计数。玩家电脑仅监听本地游戏和桥端口。记录两处网络、服务器和游戏版本。

房间列表只显示房名、容量和兼容标识。私有状态目录及玩家的本地运行目录包含恢复凭据，应保留已有权限。
