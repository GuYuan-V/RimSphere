# 星环共境 · RimSphere

RimWorld 1.7 联机模组。你可以和朋友一起经营一个殖民地，也可以在同一颗星球上各自建家。共管时，拥有存档的玩家负责运行殖民地，其他人通过游戏里的面板一起操作。

[下载游戏模组](https://github.com/GuYuan-V/RimSphere/releases/download/v0.1.3.1/RimSphere_v0.1.3.1_RW1.7.zip) · [Windows 与 Linux 独立服务端](https://github.com/GuYuan-V/RimSphere/releases/tag/v0.1.3.1) · [部署与管理](mod/Server/README.md)

## Linux 一键安装

适用于 Linux x86-64（glibc、systemd），需要 Bash、curl、tar、sha256sum 和 Python 3.9+。新服务器任选一条命令执行。脚本直接下载 v0.1.3.1 服务端，校验 SHA-256 后安装，无需查询 GitHub API。

**GitHub 直连**

```bash
curl -fsSL https://raw.githubusercontent.com/GuYuan-V/RimSphere/main/install.sh -o rimsphere-install.sh && sudo bash rimsphere-install.sh
```

**加速下载**

```bash
curl -fsSL --retry 2 https://gh-proxy.com/https://raw.githubusercontent.com/GuYuan-V/RimSphere/v0.1.3.1/install.sh -o rimsphere-install.sh && echo "e68a97a181b882d1c133bd0993f3f3db97cc7f68a3ac9b94090f0dbb3fa40e87  rimsphere-install.sh" | sha256sum -c - && sudo bash rimsphere-install.sh install fast
```

安装后输入 `sudo rimsphere` 打开全局菜单。选 **4** 管理游戏端口和上传人数，选 **5 → 1** 开启网页面板并设置用户名、密码和端口。日后用 `sudo rimsphere update` 检查更新。在线检查依赖 GitHub API，若遇限流可在菜单中选离线更新。

程序装在 `/opt/rimsphere`，配置和数据放在 `/var/lib/rimsphere`。默认只监听 `127.0.0.1:25670`，网页面板和公开展示默认关闭。请先完成管理员首登并设置房间密码，再开放外部访问。

**从内部测试版升级**　已安装 v6.33 或 v6.34 的服务器，请先备份，再按[升级说明](mod/Server/README.md#从-v633-升级)迁移。无需卸载或清空数据。

## 和朋友一起玩

1. 双方启用 Harmony 和同版星环共境。请先对齐影响玩法和世界生成的模组及加载顺序。
2. 房主载入存档，打开「星环共境」，选择「开启服务端」，填写房间名称、介绍和端口。按需打开局域网发现或本次 Steam 公开展示，然后开放共管。
3. 队友在主菜单选「加入他人殖民地」。可以点列表中的「连接」，也可以手动输入域名或 IP，例如 `play.example.com:25670`。
4. 房主在批准时选择权限，加入后可在「总览与聊天」的玩家名字旁调整。开发者工具需要房主单独授权。管理员可带着开发者模式登录受限服务器，操作他人存档仍需授权。具体范围见[共管权限](mod/Server/README.md#共管权限)。

从主菜单重返自己建的殖民地，选择「我的殖民地（继续或新建）」并连接原服务器。自由模式会列出本服本地存档，点击「继续」即可。换过地址或旧档没有记录地址时，点「手动选择本地存档」。严格模式下如果已有批准版，确认载入服务器版本即可。

**v0.1.3.1 更新亮点**：精简客户端、房主与服务端的冗余连接与周期诊断日志，新增连续重复日志自动折叠（`×N`）、日志页与模组设置中的「详细日志」开关，以及服务端 `/verboselog on|off` 指令（默认关闭，排查问题时按需开启）。

**v0.1.3 更新亮点**：严格联机档新增本地校验缓存，重连时存档未变可免下载直接载入；共管模组不一致时支持备份并一键对齐房主模组顺序后重启；商队交易改为驱动原版交易窗口，兼容常见排序、搜索及交易辅助界面；补齐非玩家角色派系/敌对关系、购买/驯服动物阵营与训练状态、双向改名、局中新出生婴儿/新成员完整数据同步，以及定时激活器/机械集群等非玩家功能建筑的按需状态说明。同时包含地块独占、门的保持敞开、野生动物标记与短暂掉线 30 秒只读保留重连。详见[共管同步与重连](mod/Server/README.md#共管同步与重连)与[离线据点与攻防](mod/Server/README.md#离线据点与攻防)。

在模组设置中可调整视野缓存、人物路线、快传、进度条、聊天提醒和世界地图指针。网络监控显示本机上传下载和共管视野上报情况。世界地图指针会向同服新版本玩家共享鼠标所在的世界格，可在设置中关闭。

客户端可识别 Cloudflare 橙云域名并自动使用 WSS。服主先配置 WebSocket 转发，玩家填 `play.example.com` 或 `wss://play.example.com`。共管中的人物位置可以经独立 UDP 中继传输，丢包断流时自动由主连接接替。具体记录和反代示例见[域名与快传](mod/Server/README.md#域名与快传)。

共管队友可以点选蓝图或施工框架取消建造，也能拖框取消。普通开采和矿脉开采分别处理。灯光、断电标记、电池和电缆读数随房主更新。点击右侧警报定位本地图的相关人物或物品，反复点击可切换目标。

乘员登机后仍会出现在顶部小人栏。点头像定位，世界地图上的菱形标出飞行目的地。选中飞行标记可查看进度，落地成队后可按权限移动、补充燃料或返航。飞行中只提供查看。穿梭机功能需要启用奥德赛。

共管端使用本机的画面和声音设置。房主发送动作和短音效的触发信息，队友使用各自安装的模组资源播放。请让游戏两端及独立服务端一起更新。

Steam 列表只帮助查找房间。公网直连需让游戏端口可达，域名可以解析到地址。关闭展示后，已知地址的人仍可直连。独立服务器的部署、密码和管理员设置见[搭建说明](mod/Server/README.md)。

Linux x64 可以将 `rimsphere.sh`、CLI 压缩包与同名校验文件放在一起，运行 `sudo bash rimsphere.sh` 安装。以后使用 `sudo rimsphere` 启停、更新、配置下载加速或回退程序。详见[托管安装](mod/Server/README.md#linux-托管安装)。

网页支持亮色、深色及跟随系统，也可在「账户设置」直接更换用户名或密码。

v0.1.0 提供可选的[严格联机存档](mod/Server/README.md#联机存档)。服主可在网页「联机存档」审核首次导入、恢复历史版本和调整同时上传人数。默认仍为自由模式。启用严格模式后，每位独立玩家保留最近 5 份，默认全服总量不限，每次 1 人上传，自动存档分批错峰。

## 从源码构建

在 Windows 上使用 .NET 10 SDK、PowerShell 7.3 或更新版本，以及本机 RimWorld 1.7 和 Harmony 的程序集。若默认路径不匹配，设置环境变量 `RIMWORLD_DIR` 指向含 Assembly-CSharp.dll 的目录，`HARMONY_DLL` 指向 0Harmony.dll。

```powershell
dotnet build mod/RimSphere.sln -c Release
dotnet test mod/RimSphere.sln -c Release --no-build
dotnet publish mod/Source/RimSphere.Server/RimSphere.Server.csproj -c Release -o mod/Server
pwsh -File mod/Package-Release.ps1 -Version local
pwsh -File mod/Package-Servers.ps1 -Version local
pwsh -File mod/Package-Servers.ps1 -Version local -Gui
```

模组包和独立服务端包位于 `dist`。最后两条命令分别构建命令行版和图形版服务端。已有同名包时请换用其他版本名或输出目录。仓库仅包含源码、构建脚本和模组自身所需的资源。

## 测试

- `mod/Source/RimSphere.Tests` 包含本机网络、权限和数据同步测试。
- `tools/CoopDesk` 和 [LocalCoopLab](tools/LocalCoopLab/使用说明.md) 用于本机双开和弱网模拟。
- `tools/RealCoopProbe` 只用于临时测试环境，正常游戏无需启用。

在实际游戏中还需核对所用模组的自定义菜单、特殊物品和地图生成效果。两端使用同一套世界参数不保证已有存档中的所有任务地点和道路变化都能还原。
