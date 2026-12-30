# 为 RimSphere 添加共管操作

已有 C# 模组可在原项目中直接接入。最短路径见 [QuickSync 的三行改动](../../../examples/QuickSync/README.md)。示例里的“集合点”提交设置，“集合信号”请求房主执行动作，队友看到房主更新后的计数。

| 你的需求 | 从哪里开始 |
| --- | --- |
| 现有组件只需显示几个数字或开关 | 先看[普通开关与 XML 字段](../RimSphere.Client.Core/Compat/README.md)，部分情况无需写 C# |
| 建筑已有整数档位，希望接入建筑按钮和存档 | [加热器检查标记](../../../examples/BuildingSetting/README.md)，包含组件挂载、存档和操作验证 |
| 自定义选项、只读信息、触发操作，或其他地图对象 | 下方的 [Sync、Mirror、On](#选择接口)，按[目标与权限](#目标与权限)选类型 |

本指南对应当前源码中的 [SyncExtensions.cs](SyncExtensions.cs)。两端和独立服务端需使用支持这些接口的配套版本。项目里已有旧版 API 引用时，先确认能找到 `SyncExtensions` 和 `IModRequest`。

## 接入步骤

1. 直接在已有的 1.7 模组项目中声明依赖 `rimsphere.multiplayer` 并排在它后面。若想保留原模组独立运行的能力，也可把适配单独打包，排在星环共境和原模组之后。双方都启用同一版本。游戏逻辑模组请保留在一致性校验范围内。
2. 按 [示例项目](../../../examples/QuickSync/Source/QuickSync.csproj) 引用 `RimSphere.Compat.Api.dll` 和所需的游戏、目标模组程序集，引用设为 `Private="false"`。发布时只打包自己的程序集。
3. 写一个有公开无参构造器的 `IRimSphereCompatModule`，在 `Initialize` 里注册。把按钮中的直接赋值改为 `TryRequest`。适配器随游戏启动自动发现，客户端日志里会列出加载的模块和通道数。

假设你的模组有 `MyThermostat` 这个具体的 `ThingComp`，其中 `int Target` 保存目标温度。将类型、字段和允许的范围替换成自己的。`TargetModPackageId` 填原模组 About.xml 的 packageId，`ModuleId` 填自己稳定且唯一的模块名。

```csharp
using RimSphere.Compat.Api;

public sealed class HeatingAdapter : IRimSphereCompatModule
{
    public string ModuleId => "alice.heating.adapter";
    public string TargetModPackageId => "alice.heating";
    internal static IModRequest<MyThermostat, int>? SetTemp;

    public void Initialize(IRimSphereCompatHost host)
    {
        SetTemp = host.Sync<MyThermostat, int>("temperature", c => c.Target,
            (c, v) => c.Target = v, valid: v => v is >= -30 and <= 50);
    }
}
```

按钮调用 `HeatingAdapter.SetTemp?.TryRequest(component, 21)`，其中 `component` 是当前建筑实际挂载的组件。单机和房主端会在本机验证并执行。共管端返回 `true` 只表示请求已排队，界面应等待房主传回结果。句柄为空或返回 `false` 时保留当前值。如果调温还要消耗燃料或触发其他操作，请加 `trySet` 执行这些检查和结算。

**建筑按钮只选一条路径。** 若原生 `Command_Toggle` 的取值和切换回调都直接绑定在同一个建筑组件上，共管端可能会[自动接管这个按钮](../RimSphere.Client.Core/Compat/README.md)。注册 `Sync` 或 `On` 仍会保留自动接管。想让自己的按钮直接调用 `TryRequest`，可用未在 XML `switches` 中声明的 `Command_Action`。若想自行处理该组件的全部按钮，整数或布尔设置可用 [RegisterBuildingSetting](../../../examples/BuildingSetting/README.md)，它会关闭该具体组件类型的自动按钮接管。

## 选择接口

| 需要什么 | 注册方式 | 回调在何处运行 |
| --- | --- | --- |
| 双向开关、模式、数值 | `handle = host.Sync<T,V>(key, read, apply, valid, trySet, filter, version)` | 房主采集，队友应用。没有传入 `trySet` 时房主也调用 `apply` |
| 只读显示、进度、统计 | `host.Mirror<T,V>(key, read, apply, filter, version)` | 房主采集，队友应用。此通道拒绝写入指令 |
| 一次性操作、触发技能 | `handle = host.On<T,V>(key, execute, valid, filter, version)` | 只有房主执行 `execute`。另用 `Mirror` 返回需要显示的结果 |
| 全局殖民地/世界设置（`GameComponent`、`WorldComponent` 等） | `handle = host.SyncGlobal<V>(key, read, apply, valid, trySet, version)` | 房主采集，队友应用；最高 16 KB JSON，空闲 0 字节 |
| 全局只读镜像 | `host.MirrorGlobal<V>(key, read, apply, version)` | 房主采集，队友应用；拒绝写入指令 |
| 全局一次性操作 | `handle = host.OnGlobal<V>(key, execute, valid, version)` | 仅房主校验并执行 `execute` |

`T` 是本机已存在的目标类型，`V` 是传输的小数据类型。例如 `Sync<MyThermostat, int>` 的网络消息只携带目标标识、通道标识和整数值。表中出现的 `valid`、`trySet`、`filter` 和 `version` 均可省略。修改值语义、字段结构或单位时，递增 `version`，避免旧适配器把载荷解释成另一种含义。

- `read(T)` 返回当前值，`filter(T)` 限定适用目标。两者都应轻量、无副作用。例如 `filter: p => p.RaceProps.Animal` 可限定动物。
- `valid(V)` 检查可接受的值，如温度范围和允许的选项。它也会检查房主采集的状态。
- `apply(T,V)` 写入显示所需的完整状态。周期补发可能再次应用同一个值。使用赋值，避免在这里扣资源、生成物品、重复加一或发送其他指令。
- `trySet(T,V)` 和 `execute(T,V)` 在房主端先检查当前游戏条件，例如电力、费用、次数、冷却，再执行动作。成功返回 `true`。拒绝前保持原值。不要信任队友传入的数量或对象 ID。
- 在游戏主线程调用 `TryRequest`。从后台线程调用或在通用通道回调中嵌套请求都会返回 `false`。回调抛出异常时该次操作失败，模组已造成的副作用无法自动撤销。每个通道只警告一次。接收时的 `JsonException` 会直接拒绝，不写警告。
- `Sync` 重复提交相同值仍可能调用 `trySet`。涉及扣费时，先检查当前值，已经达到目标就直接返回 `true`。若按钮只需改一项建筑整数且希望框架自动跳过相同值，可用上面的建筑专用接口。

### 把一次操作和结果分开

以下两行取自 [Rally.cs](../../../examples/QuickSync/Source/Rally.cs) 的注册逻辑。`Ping` 是适配器中的可空字段 `IModRequest<Map, bool>?`。按钮点击时用 `Adapter.Ping?.TryRequest(map, true) == true` 判断能否提交。

```csharp
Ping = host.On<Map, bool>("ping", (m, _) => { m.GetComponent<Rally>().Signals++; return true; }, valid: v => v);
host.Mirror<Rally, int>("count", c => c.Signals, (c, v) => c.Signals = v);
```

第一行只让房主或单机执行加一。第二行负责传回最新总数。即使重连后收到两次 5，队友看到的还是 5。写成 `(c, v) => c.Signals++` 就会把补发误算成新操作。`On` 的返回值不会自动传给请求方，重复提交也可能触发多次执行。涉及费用、奖励或冷却时，由房主再次检查是否允许本次操作。

## 目标与权限

以下权限用于队友发起操作。只读显示可用 `Mirror`。请优先选实际受影响的对象，例如管理一只宠物时以该宠物为目标，保留房主锁定人物的检查。

| T 的种类 | 可用范围 | 自定义功能的接入示例 | 队友操作所需权限 |
| --- | --- | --- | --- |
| `Pawn` 或其子类 | 本方人物、奴隶、殖民地囚犯 | `Sync<Pawn, int>` 设置照料档位。仅限囚犯时用 `filter: p => p.IsPrisonerOfColony`，仅限奴隶时用 `p.IsSlaveOfColony` | 查看和角色控制，房主锁定的角色拒绝操作 |
| 宠物也使用 `Pawn` | 本方动物 | `Mirror<Pawn, int>` 显示训练进度，配合 `filter: p => p.RaceProps.Animal` | 需要操作时同人物 |
| `Building` 或其子类 | 玩家建筑 | `Sync<MyBuilding, bool>` 设置节能模式，`On` 请求启动一次生产 | 查看和炮塔、组件管理 |
| 地面 `Thing` 或具体物品类型 | 可搬运的无主或本方普通物品 | `Sync<Thing, bool>` 设置检查标志，配合 `filter: t => t.def.defName == "MyCrate"` | 查看和清单、禁用管理 |
| `Plant` 或其子类 | 本方或无主植物 | `Mirror<Plant, int>` 显示成熟阶段，限定自己的植物 Def | 查看和清单、禁用管理 |
| 具体 `ThingComp` | 上述目标的已挂载组件 | 直接读写组件字段，如上方温控示例 | 沿用所属对象 |
| `Map`、具体 `MapComponent` | 当前共管地图及其已挂载组件 | `Sync<Rally, string>` 修改集合点，`On<Map, bool>` 发出集合信号 | 查看、角色控制、炮塔与组件、清单与禁用四项都要有 |

使用 `Thing` 基类时请加 `filter` 限定需要的目标。组件按所注册类型在所属对象中的出现顺序匹配。双方相同类型的多个组件需保持相同顺序。共管请求会重新核对地图、物体 ID、定义、类别、组件序号、通道和当前权限。

把稳定的适用条件放在 `filter` 中，例如动物类别或 Def。它会在双方执行。如果用“温控器已经开启”过滤，处于关闭状态的队友会错过开启消息。电力、材料余量和冷却等变化的条件应交给房主的 `trySet` 或 `execute`。

目标必须仍在地图上并已揭开迷雾。物品不含尸体、打包建筑、半成品、空降中的物体和背包内物品。敌方、野生动物、世界地图对象、独立对话框不直接作为此通道的操作目标。涉及跨对象操作时，适配器需要在房主端独立检查每个受影响目标和实际游戏规则。禁止把通道做成任意字段写入、脚本执行或绕过其他权限的入口。

## 小数据与版本

- `V` 可用布尔值、数字、已定义枚举值、字符串、短数组和有明确结构的小型数据对象。例如 `public sealed record Preset(int Level, string Name);`。对象使用 System.Text.Json，包含公开字段和属性，区分大小写。建议用必填构造参数，配合 `valid` 校验可选字段。脚本型模组可用字符串传递模式名，配合固定选项白名单。
- 单次 JSON 最多 1024 个 UTF-8 字节，包含引号和转义字符，嵌套最多 8 层。默认拒绝非有限浮点数、未知字段、重复属性和缺少必填构造参数的数据。不要传入游戏对象、存档、完整清单或可执行内容。
- 顶层值不能为 `null`。顶层枚举用 `Enum.IsDefined` 检查，未单独命名的组合标志也会被拒绝。对象内部的枚举、可空成员、数组元素和数量需自行检查。例如 `Preset` 可传 `valid: p => p.Level is >= 0 and <= 5 && p.Name is { Length: > 0 and <= 32 }`。`Mirror` 没有 `valid` 参数，需在读取和应用时自行检查。
- 模块 ID、目标包 ID 和键各用 1 至 80 个 ASCII 字母、数字、点、短横线或下划线。键在模块内忽略大小写且唯一，版本范围 1 至 65535，默认 1。每模块最多 32 个通道，合计最多 256 个。初始化抛出异常时，整组注册作废。
- 通道标识由模块、目标包、键、版本、目标与值的程序集名及类型全名、读写方向生成。标识不匹配时会拒绝操作或忽略状态。它不会比对同名类型的字段、单位或业务规则。这些内容变化时，请在两端同时更新版本，例如在注册调用末尾加 `version: 2`。需要读档后保留的字段由适配模组自行保存。
- 房主通常每秒分批采样。地图、人物、建筑、物品和植物分别轮询。已接受的双向设置和选中对象会优先尝试采样，未变化的值在 5 秒后再次轮到时补发。大量对象、首次建图或重连时可能要经过多轮。通用通道的队友操作在房主端按地图共享限额，每秒补充 24 次，最多积存 48 次。滑条在松手时提交，避免逐帧发送。
- 仅需同步少数简单组件字段时，也可查看[已有的 XML 规则](../RimSphere.Client.Core/Compat/README.md)。

## 接入排查

| 现象 | 先检查什么 |
| --- | --- |
| 编译时找不到 `Sync` | 引入 `using RimSphere.Compat.Api;`，核对项目引用的 DLL 和实际加载的版本。不要随补丁打包第二份 API |
| 日志没有 `Loaded compat adapter` | 查双方是否启用了目标包及适配器，`TargetModPackageId` 应填 packageId。检查公开无参构造、重复的模块 ID、重复键和 `failed safely and was skipped` 日志 |
| 请求直接返回 `false` | 检查主线程、当前地图、对象是否仍存在、权限、`filter`、`valid` 和序列化后的字节数 |
| 请求排队后没有变化 | 先看房主是否拒绝。再查版本、组件顺序、目标是否被拆除或离开地图、`On` 是否另有结果同步。避免反复点击造成重复消费 |
| 进游戏能看到值，读档后丢失 | 为原模组字段实现存档读写。见 [HeaterMarker.PostExposeData](../../../examples/BuildingSetting/Source/Marker.cs) |

## 联机验收

在独立存档上让队友加入已建立的殖民地。先确认双方日志都列出了同一个适配器，再由队友操作一次，核对房主和队友最终值。测试只读权限、撤销权限、锁定人物、删除物体、返回自己基地及断开重连。重点检查拒绝的操作没有在客机生效，重复收到状态也不会重复消耗或触发动作。
