# 星环共境 · RimSphere

RimWorld 1.7 联机模组。你可以和朋友一起经营一个殖民地，也可以在同一颗星球上各自建家。共管时，拥有存档的玩家负责运行殖民地，其他人通过游戏里的面板一起操作。

## 和朋友一起玩

1. 双方启用 Harmony 和同版星环共境。请先对齐影响玩法和世界生成的模组及加载顺序。
2. 房主载入存档，打开「星环共境」，选择「开启服务端」，填写房间名称、介绍和端口。按需打开局域网发现或本次 Steam 公开展示，然后开放共管。
3. 队友在主菜单选「加入他人殖民地」。可以点列表中的「连接」，也可以手动输入域名或 IP，例如 `play.example.com:25670`。
4. 房主在批准时选择权限，加入后可在「总览与聊天」的玩家名字旁调整。开发者工具需要房主单独授权。管理员可带着开发者模式登录受限服务器，操作他人存档仍需授权。具体范围见[共管权限](mod/Server/README.md#共管权限)。

在模组设置中可调整视野缓存、人物路线、快传、进度条、聊天提醒和世界地图指针。网络监控显示本机上传下载和共管视野上报情况。世界地图指针会向同服新版本玩家共享鼠标所在的世界格，可在设置中关闭。

v6.32 可识别 Cloudflare 橙云域名并自动使用 WSS。服主先配置 WebSocket 转发，玩家填 `play.example.com` 或 `wss://play.example.com`。共管中的人物位置可以经独立 UDP 中继传输，丢包断流时自动由主连接接替。具体记录和反代示例见[域名与快传](mod/Server/README.md#域名与快传)。

共管队友可以点选蓝图或施工框架取消建造，也能拖框取消。普通开采和矿脉开采分别处理。灯光、断电标记、电池和电缆读数随房主更新。点击右侧警报定位本地图的相关人物或物品，反复点击可切换目标。

乘员登机后仍会出现在顶部小人栏。点头像定位，世界地图上的菱形标出飞行目的地。选中飞行标记可查看进度，落地成队后可按权限移动、补充燃料或返航。飞行中只提供查看。穿梭机功能需要启用奥德赛。

共管端使用本机的画面和声音设置。房主发送动作和短音效的触发信息，队友使用各自安装的模组资源播放。请让游戏两端及独立服务端一起更新。

Steam 列表只帮助查找房间。公网直连需让游戏端口可达，域名可以解析到地址。关闭展示后，已知地址的人仍可直连。独立服务器的部署、密码和管理员设置见[搭建说明](mod/Server/README.md)。

Linux x64 可以将 `rimsphere.sh`、CLI 压缩包与同名校验文件放在一起，运行 `sudo bash rimsphere.sh` 安装。以后使用 `sudo rimsphere` 启停、更新、配置下载加速或回退程序。详见[托管安装](mod/Server/README.md#linux-托管安装)。

已用 v6.33 脚本安装的服务器可以[离线升级到独立服务端 v6.34](mod/Server/README.md#从-v633-升级)。终端菜单选 4 管理游戏、选 5 设置网页面板端口和登录账户。网页支持亮色、深色及跟随系统，也可在「账户设置」直接更换用户名或密码。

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
