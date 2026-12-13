# 私密大厅服务端

把对应系统的包解压至独立可写目录。Windows 双击 BetterConnection.M5Lobby.exe，Linux 安装 GNU screen 后在解压目录运行 ./start.sh，再用 screen -r m5-lobby 进入控制台。出现 lobbyReady 和 listening 后即可导出邀请。输入 stats 查看统计，quit 正常退出。Linux 也支持 SIGTERM。

默认仅本机访问。要把已有大厅迁到新包，先停止旧进程，备份整个旧状态目录和配置。在首次启动前把 StateDirectory 指向原目录的绝对路径，保留原证书、邀请密钥、发布凭证和座位记录。勿同时运行两个实例写入同一目录。升级时保留自定义 server.json。回退时停服，再用旧程序及对应备份启动。

## 配置与邀请

无参数启动读取程序旁的 server.json。也可指定配置，命令行字段优先于文件，未指定字段使用默认值。相对状态路径以配置文件所在目录为准。旧版 serve-lobby 和 serve-private-lobby 继续按原位置参数运行，忽略 JSON。配置启动始终使用私密 HTTPS。

### 谁可以开房

- 默认配置 `"RoomCreationPolicy": "AuthorizedHosts"` 只允许持有发布凭证的房主开房。旧配置缺少此字段时沿用这一模式。
- 好友自助开房时改为 `"RoomCreationPolicy": "InvitedUsers"`，保存后重启服务。所有持有当前有效邀请的玩家都能开房，包括此前拿到普通邀请的玩家。要缩小授权范围，请先执行 `rotate-invites` 并只向指定好友分发新邀请。
- 使用新版客户端，好友只需一份 `.m5invite`。选服成功后显示「好友开房」，无需发布凭证。房间归属、续局和原座位核验仍各自独立。已有对局结束前请保持开房策略不变，避免房主重开时缺少所需的发布授权。

    ./BetterConnection.M5Lobby --config ./server.json --HttpsPort 25568 --RelayPort 25566

例如公网 TCP 30443 和 UDP 30059 分别映射到本地 TCP 25568 和 UDP 25566。将 ListenAddress 设置为本机实际网卡 IPv4，AdvertisedAddress 设置为公网 IPv4，AdvertisedRelayPort 设置为 30059。禁止通配监听。两个通告字段留 null 时沿用监听地址与 UDP 端口。以下示例地址仅占位。另开终端，在程序目录用同一状态路径导出文件。

    ./BetterConnection.M5Lobby export-host ./private ./host-bundle "好友大厅" 203.0.113.8:30443
    ./BetterConnection.M5Lobby export-invite ./private ./friend.m5invite "好友大厅" 203.0.113.8:30443

在默认模式下，房主将 host-bundle 中两个文件放入模组 servers 目录，队友只需邀请文件。切勿分享状态目录。详情见 M5-private-invite.md。

## 统计和限制

- rooms 统计近期上报且至少有一条房主线路在线的房间，含进行中的隐藏房。hostReportedPlayers 汇总这些房间的房主上报人数，可能包含暂离席位。onlineRoutes 统计两端在线的线路。udpRxBytes 和 udpTxBytes 是本进程收发的 UDP 数据报字节总数，含握手、探测和接收到的无效包，不含 IP/UDP 包头。uptimeSeconds 为中继运行秒数。
- StatsIntervalSeconds 为 0 时关闭定期统计，仍可手动输入 stats。状态目录中的 server.log 记录服务事件和统计摘要。LogMaxBytes 默认 4 MiB，LogBackups 默认保留 3 份。逐线路明细仅在控制台按需查看。
- MaxRooms 为 1 至 32，MaxPlayersPerRoom 为 2 至 8。节点仍有 32 条中继线路总上限，每间房预留人数上限减一条线路。离线房间可能暂占配额。IdleSeconds 为线路空闲超时，默认 21600 秒。上述上限不代表实测容量。

## Linux 后台开服

首次使用 Ubuntu 时若缺少 screen，可运行 sudo apt install screen。解压后在服务端目录执行：

    ./start.sh

脚本自动读取同目录的 server.json。每个系统用户共用一个名为 m5-lobby 的会话，重复执行只提示已有会话。输入 screen -r m5-lobby 进入控制台。按 Ctrl+A，松开后按 D 可让服务留在后台。进入控制台输入 quit 并回车即可停服。修改配置后请先停服再启动。

脚本只检查后台会话是否存在。看到 lobbyReady 和 listening 才表示两个端口已启动。若启动失败，可在前台运行 ./BetterConnection.M5Lobby --config ./server.json 查看错误。默认只监听本机，公网映射见上文。
