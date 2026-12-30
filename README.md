[简体中文](README_zh.md) · **English**　 · 　RimWorld 1.7　 · 　v0.1.9

<p align="center">
  <img src="mod/About/Preview.png" width="660" alt="星环共境 · RimSphere">
</p>

**RimSphere** lets you run a RimWorld colony together or settle on different tiles of the same planet. One player can plan the kitchen while another sows rice. When a raid arrives, call on a neighboring colony for help.

[Download the mod](https://github.com/GuYuan-V/RimSphere/releases/download/v0.1.9/RimSphere_v0.1.9_RW1.7.zip) · [Server & tools](https://github.com/GuYuan-V/RimSphere/releases/tag/v0.1.9) · [Harmony](https://steamcommunity.com/sharedfiles/filedetails/?id=2009463077)

**Play together** · Load a save, open **RimSphere** on the bottom bar, choose **Start server** and open co-op. Friends choose **RimSphere Multiplayer → Join a colony** from the main menu. The host grants access and keeps the map running.

<details>
<summary><strong>Co-op in motion · 2 GIFs</strong></summary>

Follow the same colonists on both screens. The host is on the left.

![Follow the same colonists on both screens. The host is on the left.](docs/media/en/coop.gif)

See who your teammate selected and read their message on the map.

![See who your teammate selected and read their message on the map.](docs/media/en/selection.gif)

</details>

<details>
<summary><strong>From lobby to colony · 5 screenshots</strong></summary>

Open the colony to friends

![Open the colony to friends](docs/media/en/room.png)

Find a colony in the room

![Find a colony in the room](docs/media/en/join.png)

Coordinate work on the map

![Coordinate work on the map](docs/media/en/colony.png)

View players and send messages

![View players and send messages](docs/media/en/chat.png)

Inspect latency and movement updates

![Inspect latency and movement updates](docs/media/en/network.png)

</details>

<details>
<summary><strong>Install, connect and choose a mode</strong></summary>

1. Back up your save. Extract the mod into `RimWorld/Mods` so the folder contains `RimSphere/About/About.xml`. Enable Harmony before RimSphere. Match game versions, DLC and gameplay mods with the host.
2. Connect to the host address. The default direct port is TCP `25670`. For a separate server, see the [server guide in Chinese](mod/Server/README.md).
3. In co-op, the host chooses who can control pawns, build or manage supplies. For separate colonies, pick different tiles to settle, exchange goods and send help.

Both Chinese game settings use the same Chinese text. Other languages use English. Player names and chat keep their original spelling. The gallery uses the base game and all five official expansions. Expansion-specific actions require their DLC.

</details>

<details>
<summary><strong>For mod authors · build and test</strong></summary>

For a C# mod, start with [QuickSync](examples/QuickSync/README.md) and the [extension API](mod/Source/RimSphere.Compat.Api/README.md). The [building example](examples/BuildingSetting/README.md) shows a saved setting. The host validates changes and sends the result to teammates.

Build on Windows with the .NET 10 SDK and PowerShell 7.3+. Set `RIMWORLD_DIR` to the folder containing `Assembly-CSharp.dll` and `HARMONY_DLL` to the file `0Harmony.dll`.

```powershell
dotnet build mod/RimSphere.sln -c Release
dotnet test mod/RimSphere.sln -c Release --no-build
dotnet publish mod/Source/RimSphere.Server -c Release -o mod/Server
pwsh -File mod/Package-Release.ps1 -Version local
pwsh -File mod/Package-Servers.ps1 -Version local
pwsh -File mod/Package-Servers.ps1 -Version local -Gui
```

Packages go to `dist`. Use [LocalCoopLab](tools/LocalCoopLab/使用说明.md) for isolated two-client sessions and network simulations. Test custom menus and generated objects in the actual game.

</details>
