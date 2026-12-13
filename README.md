# Better Connection for STS

《杀戮尖塔 2》联机模组。支持从游戏菜单创建局域网房间、按地址加入、断线后回到原座位，以及由原房主从检查点续局。房间默认四席，可设至八席，两人即可开局。大厅和对局中可查看往返延迟。

**本模组由 AI 开发。**

**当前验证的游戏版本为 Windows `v0.115.0`（构建 `5b7e59a8`）。** 房主与队友使用同一份模组包。以下联机指引适用于 ENet 局域网联机。

## 安装

1. 退出游戏。从发布页获取对应游戏版本的试玩 ZIP。若发布页暂无安装包，可按下方步骤从源码构建。 [GitHub Releases](https://github.com/Tenkawuso/BetterConnectionForSTS/releases)
2. 将 ZIP 中的 `BetterConnectionForSts` 文件夹解压到游戏根目录的 `mods` 下。更新时，把旧版文件夹先移出 `mods`。确认 `mods/BetterConnectionForSts/mod_manifest.json` 存在。
3. 启动游戏，按提示允许加载模组，并在模组列表中确认 **Better Connection for STS** 已启用。

## 建房、加入和续局

| 场景 | 操作 |
|---|---|
| 房主建房 | 打开「多人模式」→「局域网联机」→「创建局域网房间」。默认在本机所有 IPv4 接口监听 UDP `25565`。按需指定网卡或修改端口。 |
| 队友加入 | 在「加入地址」填房主的局域网 IPv4 和端口，例如 `192.168.1.20:25565`，再点「通过地址加入」。使用 UDP 穿透时，填写服务提供的域名或 IP 和外部端口。 |
| 客机掉线 | 保持房主运行，等待自动重连。客机重启后，从主菜单点「重返上一局」。刚开局中断时，若出现「重返刚开局的局域网房间」，按原加入地址和时间选房。 |
| 房主退出 | 原房主从主菜单点「从检查点重新开房」，按提示确认恢复位置。队友点「重返上一局」，沿用原加入地址。 |

确认房主分享的是队友可达的地址。`127.0.0.1` 适合同机访问或同机 UDP 转发。局域网入口没有显示时，先确认模组已启用、游戏版本匹配，以及安装目录只有一层 `BetterConnectionForSts`。局域网显示名称优先使用可读取的 Steam 昵称，Steam 不可用时可在多人菜单设置本地名称。 [详细试玩说明](docs/M4-playtest.md)

## 从源码构建

准备 .NET 8 SDK、PowerShell 和受支持版本的 Windows 游戏安装。在游戏根目录的 `release_info.json` 核对游戏版本与构建号。把下方路径换成你的游戏目录，并从仓库根目录执行。

```powershell
$env:STS2_GAME_DIR = 'C:\Games\Slay the Spire 2'
dotnet build BetterConnectionForSts.sln -c Release
```

构建结果在 `src/ModEntry/bin/Release/net8.0/`。在游戏 `mods` 下创建 `BetterConnectionForSts` 目录，将该输出目录中的 `BetterConnection*.dll` 和 `mod_manifest.json` 放入其中。组包时使用相同目录结构。构建从本机游戏引用程序集。

## 问题反馈

反馈问题时请附模组版本、游戏构建号、复现步骤和必要的脱敏日志。模组日志默认位于 `%LOCALAPPDATA%\BetterConnectionForSts\logs`，座位凭据和存档请留在本机。 [提交问题](https://github.com/Tenkawuso/BetterConnectionForSTS/issues)

## 许可证

本项目的原创代码采用 **BSD Zero Clause License（`0BSD`）**。游戏程序集及第三方内容适用各自的授权条款。 [许可证全文](LICENSE)
