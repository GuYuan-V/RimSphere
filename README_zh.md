**简体中文** · [English](README.md)　 · 　RimWorld 1.7　 · 　v0.1.9

<p align="center">
  <img src="mod/About/Preview.png" width="660" alt="星环共境 · RimSphere">
</p>

**星环共境**让你和朋友一起经营一座殖民地，也可以在同一颗星球上各自选址。一个人搭厨房，另一个人在门口种水稻。遇到袭击，还能向邻居请求增援。

[下载模组](https://github.com/GuYuan-V/RimSphere/releases/download/v0.1.9/RimSphere_v0.1.9_RW1.7.zip) · [独立服与工具](https://github.com/GuYuan-V/RimSphere/releases/tag/v0.1.9) · [Harmony](https://steamcommunity.com/sharedfiles/filedetails/?id=2009463077)

**一起开局**　房主读档后，在底栏点 **星环共境 → 开启服务端**，开放共管。朋友从主菜单点 **星环共境联机 → 加入他人殖民地**，连接后申请。房主批准并分配权限，游玩期间保持地图运行。

<details>
<summary><strong>实机演示 · 2 段动图</strong></summary>

左侧是房主，右侧是队友。两端可以同时跟随殖民者的移动。

![左侧是房主，右侧是队友。两端可以同时跟随殖民者的移动。](docs/media/zh/coop.gif)

留在地图上就能看到队友选中的角色和发来的消息。

![留在地图上就能看到队友选中的角色和发来的消息。](docs/media/zh/selection.gif)

</details>

<details>
<summary><strong>从房间到殖民地 · 5 张截图</strong></summary>

房主开放共管

![房主开放共管](docs/media/zh/room.png)

队友选择殖民地

![队友选择殖民地](docs/media/zh/join.png)

在地图上分工

![在地图上分工](docs/media/zh/colony.png)

玩家与聊天

![玩家与聊天](docs/media/zh/chat.png)

查看延迟和移动更新

![查看延迟和移动更新](docs/media/zh/network.png)

</details>

<details>
<summary><strong>安装、连接与玩法</strong></summary>

1. 备份存档。把模组解压到 `RimWorld/Mods`，确认有 `RimSphere/About/About.xml`。先启用 Harmony，再启用星环共境。双方核对游戏版本、启用的 DLC、玩法模组与加载顺序。
2. 填写房主地址。直连默认使用 TCP `25670`。单独开服可参阅[部署与管理](mod/Server/README.md)。
3. 共管时，房主可以分别授权小人控制、建造与后勤。想各自发展，可以选择不同地块建立殖民地，交易物资、互派增援。

界面跟随游戏语言。简中、繁中共用一套中文文案，其他语言显示英文。玩家昵称和聊天保留原文。演示使用原版和五款官方 DLC，资料片专属玩法需要对应 DLC。

</details>

<details>
<summary><strong>模组作者 · 扩展、构建与测试</strong></summary>

C# 模组可参考 [QuickSync](examples/QuickSync/README.md) 和[扩展接口](mod/Source/RimSphere.Compat.Api/README.md)。[建筑示例](examples/BuildingSetting/README.md)演示如何保存设置。由房主校验操作并将结果发给队友。

使用 Windows、.NET 10 SDK 和 PowerShell 7.3 以上版本。将 `RIMWORLD_DIR` 指向含 `Assembly-CSharp.dll` 的目录，`HARMONY_DLL` 指向 `0Harmony.dll`。

```powershell
dotnet build mod/RimSphere.sln -c Release
dotnet test mod/RimSphere.sln -c Release --no-build
dotnet publish mod/Source/RimSphere.Server -c Release -o mod/Server
pwsh -File mod/Package-Release.ps1 -Version local
pwsh -File mod/Package-Servers.ps1 -Version local
pwsh -File mod/Package-Servers.ps1 -Version local -Gui
```

包输出到 `dist`。用 [LocalCoopLab](tools/LocalCoopLab/使用说明.md) 隔离双开或模拟弱网。自定义菜单、特殊物品和地图生成效果请在游戏中验证。

</details>
