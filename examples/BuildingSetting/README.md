# 给星环共境接入模组建筑设置

这个独立的 RimWorld 1.7 示例为玩家的加热器增加“检查标记”。点一次依次切换无标记、待检查、已检查。标记保存在房主存档中，不改变加热器的温度或耗电。

房主和队友使用同一个按钮。单机或房主直接校验并应用。共管端发送期望值，等房主确认后再显示结果。即使两名队友同时发出相同请求，也只需要应用一次。

**适用场景**　现有玩家建筑的具体 `ThingComp` 上有一个有界整数，例如档位、模式或标记。需要字符串、小型数据对象、宠物或地图操作时，参见 [QuickSync 三行接入](../QuickSync/README.md) 和[通用接口](../../mod/Source/RimSphere.Compat.Api/README.md)。同一个字段只选一套同步方式。

## 已有建筑组件时从这里开始

对照 [Marker.cs](Source/Marker.cs) 找三处代码，分别是 `Marker` 句柄、`RegisterBuildingSetting` 注册和按钮的 `TryRequest`。替换成自己的组件类型、数值范围和房主校验逻辑即可。已有组件挂载和存档逻辑可以继续使用，无需复制示例的 `Patches` 或 `HeaterMarker`。

例如“待检查”对应 1，按钮提交 `setting.TryRequest(component, 1)`。房主收到两次相同请求，仍保留 1。若改成“每次收到请求就递增”，第二次会误改成“已检查”。扣除物资或发起工作等动作请用 [On](../../mod/Source/RimSphere.Compat.Api/README.md#选择接口)，由房主检查当前条件。

## 编译和安装示例

准备 .NET 10 SDK、RimWorld 1.7 和包含 `IBuildingSettingsHost` 的星环共境。在仓库根目录打开 PowerShell，按提示输入目录，无需加引号。使用源码构建的星环共境时，第二项可填 `mod\1.7\Assemblies` 的完整路径。

```powershell
$game = Read-Host 'RimWorld 1.7 游戏目录，包含 Assembly-CSharp.dll 和 UnityStubs.dll'
$lib = Read-Host '星环共境的程序集目录，包含 RimSphere.Compat.Api.dll'
dotnet build examples/BuildingSetting/Source/BuildingSetting.csproj -c Release "-p:RimWorldDir=$game" "-p:ClientLib=$lib" -o examples/BuildingSetting/1.7/Assemblies
```

1. 确认输出仅包含 `RimSphereExample.BuildingSetting.dll`。游戏和联机模组提供依赖，不要给补丁再附一份 `RimSphere.Compat.Api.dll`。
2. 把 `examples/BuildingSetting/` 下的 `About`、`Patches`、`1.7` 复制到两端的 `Mods/RimSphereBuildingExample/`。启用后排在星环共境后面，重启游戏。漏掉 `Patches` 时加热器不会挂载标记组件。
3. 在双方的日志中搜索 `Loaded compat adapter 'rimsphere.example.heater'`。示例应显示已注册 1 个建筑设置。示例增加了存档字段，请在测试存档上运行。
4. 由房主创建加热器，将标记改为“待检查”。让队友进入共管，核对初始值，再由队友点为“已检查”。房主与其他队友应都看到新标记。取消该队友的建筑组件操作权限后，点击不能改变房主或队友的值。
5. 测试暂停、切回自家再返回、重新连接和房主保存读档。检查标记能否保留，重建同位置的加热器是否从“无标记”开始。

## 接入自己的模组

参照 [Marker.cs](Source/Marker.cs)、[项目引用](Source/BuildingSetting.csproj)、[元数据](About/About.xml) 和 [组件挂载](Patches/Heater.xml)。如果已有 `ThingComp`，直接使用现有类型和存档字段。也可以把适配代码单独打成补丁模组，并声明对原模组及星环共境的依赖。

1. 实现具有公共无参构造的 `IRimSphereCompatModule`。指定稳定且唯一的 `ModuleId`，将 `TargetModPackageId` 填为目标模组的实际包名。启动时自动发现，目标未启用时跳过。两端安装相同版本和加载顺序。涉及玩法的模组不要注册为客户端可选项。
2. 在 `Initialize` 中检查 `host is IBuildingSettingsHost`，调用 `RegisterBuildingSetting<T>` 并保存返回的句柄。参数 `T` 必须是实际挂载的具体组件类型。只在本地注册回调，网络不传类型、方法、对象或程序集。请把支持新接口的星环共境作为构建和运行依赖。
3. 从游戏主线程的按钮或窗口调用 `setting.TryRequest(component, desired)`。传入绝对目标值，布尔开关用 0 和 1，有限小数可按固定精度换算为整数。拖动滑条时建议松开后才提交。共管端返回 `true` 只表示已排队，失败或超时都不要在本地补写。等下一次同步刷新显示。
4. 处理自己组件的全部按钮。已注册的类型会退出自动按钮投影。不要再用 XML 给同一状态注册第二条同步规则。

| 回调 | 执行位置 | 约定 |
| --- | --- | --- |
| `read` | 双方 | 只读取当前整数，无副作用。超出范围的状态不会广播。避免每次采样都遍历地图或分配大量内存 |
| `trySet` | 房主和单机 | 按当前对象复核 Def、禁用条件和业务限制，再执行一次。拒绝时返回 `false` 并保持原值。成功时必须马上能从 `read` 读到目标值 |
| `applyReplica` | 队友的镜像地图 | 更新本地显示值及必要缓存。不要结算消耗、生成物品、下发工作或再次发送请求 |

## 版本、权限和冲突

- 模块名、目标包名、设置名用 1 到 80 个 ASCII 字母、数字、点、下划线或短横线，大小写等价。版本号范围为 1 到 65535，取值上下界均包含，最小值须小于最大值。改变数值含义或编码方式时提升设置版本。
- 同名模块首个成功注册的实例保留。一个模块内部不能重复使用设置名。每个模块最多 8 个设置，每种组件最多 12 个，整个客户端最多 256 个。注册异常退出会丢弃这一模块的待发布设置和规则。运行时出错的回调会被隔离并首次记录警告。联机组件无法撤销回调抛错前对游戏造成的更改，必须先校验再修改。
- 只接受当前地图上已生成、可见、隶属玩家的非炮塔建筑。共管请求沿用协议 v7 的 `EditComponent`。服务端核验实时成员和建筑组件权限，房主再核对授权、地图、建筑编号、Def、组件槽位、类型和设置签名。旧式权限使用建造与规划，细分权限使用 `ManageTurretsAndComponents`。
- 设置签名包含目标包、模块、设置名、版本、上下界、组件程序集名和具体类型，以及建筑 Def。未知或不匹配的设置不会执行。组件顺序需要两端一致。签名用于发现结构不匹配，不能替代模组一致性校验或权限检查。
- 每条请求只修改一栋建筑的一个设置。房主对每张地图的扩展请求合计每秒补充 32 次额度，最多积存 64 次。同步沿用 `ReplicaFields.Components`，大地图分批采样。相同值不会重复执行，不同值由房主按处理顺序决定。
- 这个接口适合可重复设置的单值状态。涉及物品交易、人物调度、批量操作、异步确认、跨地图或多个对象的事务，需要单独实现授权和结算。只需要镜像字段、显示武器或人物组件数据时，可参考[原有 XML 适配说明](../../mod/Source/RimSphere.Client.Core/Compat/README.md)。

## 维护者回归

在仓库根目录运行 `dotnet test mod/Source/RimSphere.Tests --filter FullyQualifiedName~BuildingSettings`，检查注册失败回滚、类型限制、版本冲突、重复操作、回调隔离、快照序列化和真实本机服务端授权。

双端游戏测试使用 [ExtensionChecks.cs](../../tools/RealCoopProbe/ExtensionChecks.cs) 注册另一个独立组件设置，在 FullOps 中核对房主写入、客机拒绝越界值、请求后不提前改值，以及房主结果回传。客机记录 `OPS_EXTENSION_ROUNDTRIP` 才表示该轮检查完成。

要一起测试示例，把上面编译出的模组放到隔离游戏的 `Mods` 目录，在 `-WorkshopList` 指定的清单中加入 `rimsphere.example.buildingsetting`，以 `-CheckFullOps` 启动 [Probe.ps1](../../tools/LocalCoopLab/Probe.ps1)。脚本会自动安排星环共境、示例和测试助手的顺序。两端都应记录 `OPS_HEATER_EXAMPLE_ROUNDTRIP`。该步骤通过实际加热器的按钮提交，检查状态文字和温度。存档与读档仍应单独验证。
