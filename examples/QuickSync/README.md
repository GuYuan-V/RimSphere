# 地图集合点 · 三行接入共管

这个例子给地图左上方加了两个按钮。点“集合点”在基地和东门之间切换。点“集合信号”让房主把计数加一，所有队友都能看到新数字。示例只改变这两个值，不会移动小人，读档后会重置。

## 直接用现有模组项目

已有 C# 模组时可直接改原项目，跳过下方独立编译。参考 [About.xml](About/About.xml)，在自己的 `modDependencies` 和 `loadAfter` 中加入 `rimsphere.multiplayer`。两端都要启用相同版本。

按 [QuickSync.csproj](Source/QuickSync.csproj) 在原项目的 `ItemGroup` 中加入以下引用。`ClientLib` 指向星环共境的 `1.7/Assemblies` 文件夹，可在构建时用 `-p:ClientLib=目录` 指定。只打包自己的 DLL。

```xml
<Reference Include="RimSphere.Compat.Api" HintPath="$(ClientLib)\RimSphere.Compat.Api.dll" Private="false" />
```

以 [Rally.cs](Source/Rally.cs) 里的 `Adapter` 类为模板。保留 `using RimSphere.Compat.Api;`，换成自己的唯一 `ModuleId`，把 `TargetModPackageId` 填为原模组 About.xml 的包名。若项目已有 `IRimSphereCompatModule`，复用其 `Initialize` 即可。下面三行分别放在字段声明、初始化和按钮点击处，`Rally` 是示例的地图组件，`Point` 是要同步的字符串。

```csharp
internal static IModRequest<Rally, string>? Choice; // Adapter 类的字段
Choice = host.Sync<Rally, string>("point", c => c.Point, (c, v) => c.Point = v, valid: v => v is "基地" or "东门"); // Initialize 内
bool accepted = Adapter.Choice?.TryRequest(this, Point == "基地" ? "东门" : "基地") == true; // Rally 组件的按钮点击处
```

只想同步一个设置时，保留 `Choice` 及其注册即可。把 `Rally` 换成自己的组件类型，将 `Point` 换成对应字段，再换掉按钮中的选项和 `valid` 白名单。按钮在别的类里时，将 `this` 换为实际挂载的目标组件。原模组需要在未安装星环共境时照常运行，可将适配代码放到依赖双方的独立补丁中。

| 想实现的行为 | 看 [Rally.cs](Source/Rally.cs) 里的哪一行 | 使用方式 |
| --- | --- | --- |
| 双方修改同一设置 | `host.Sync` | 传入目标值。点击后等待房主确认，再显示新值 |
| 让房主执行一次动作 | `host.On` | 房主校验后执行，例如计数加一。需要消耗资源时也在这里检查和扣除 |
| 给队友显示最新结果 | `host.Mirror` | 房主读取计数，客机直接赋值。重复收到同一数值也不会多加一次 |

适配器未加载时句柄可能为空，注册中途失败时句柄即使存在也无法使用。`accepted` 为 `false` 时保留原值，可提示玩家检查[注册和权限](../../mod/Source/RimSphere.Compat.Api/README.md#接入排查)。队友端返回 `true` 只表示请求已排队，房主仍可拒绝。按钮不要先写 `Point`，也不要在等待期间每帧补发。读写都放在游戏主线程。单次 JSON 包含引号和转义字符在内最多 1024 个 UTF-8 字节。

要给某只宠物或某栋建筑改设置，直接选对应的 `Pawn`、`Building` 或具体 `ThingComp`。示例使用地图目标，所需权限更多。详见[目标与权限](../../mod/Source/RimSphere.Compat.Api/README.md#目标与权限)。需要在存档里保留选项，可参考[加热器示例的 PostExposeData](../BuildingSetting/Source/Marker.cs)。

## 单独编译并试玩

使用 .NET 10 SDK，在仓库根目录运行以下 PowerShell 命令。按提示输入目录，无需加引号。使用源码构建的星环共境时，第二项可填 `mod\1.7\Assemblies` 的完整路径。

```powershell
$game = Read-Host 'RimWorld 1.7 游戏目录，包含 Assembly-CSharp.dll 和 UnityStubs.dll'
$lib = Read-Host '星环共境的程序集目录，包含 RimSphere.Compat.Api.dll'
dotnet build examples/QuickSync/Source/QuickSync.csproj -c Release "-p:RimWorldDir=$game" "-p:ClientLib=$lib" -o examples/QuickSync/1.7/Assemblies
```

1. 将 `examples/QuickSync/` 下的 `About` 和编译生成的 `1.7` 放到两端的 `Mods/QuickSync/` 中。`1.7/Assemblies/` 内只需要 `RimSphereExample.QuickSync.dll`。
2. 双方启用示例并重启游戏。在日志中搜索 `Loaded compat adapter 'rally'`，应看到 `3 sync channels`。找不到时按[接入排查](../../mod/Source/RimSphere.Compat.Api/README.md#接入排查)核对依赖、包名和程序集版本。
3. 让队友加入已有的测试殖民地，授予查看、控制房主角色、管理炮塔与组件、管理清单与禁用四项权限。若游戏左侧已有模组面板，先收起面板，再看左上角两个按钮。
4. 房主切换到东门，队友点击一次集合信号。预期两端均显示“东门”和计数 1。改为只读权限后，队友点击应无法更改两端的值。
