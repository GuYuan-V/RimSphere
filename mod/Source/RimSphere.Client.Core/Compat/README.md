# 共管地图的模组适配

房主运行游戏逻辑，队友的操作交给房主校验，所有共管端接收结果。先看模组沿用了哪套游戏操作，同一套操作只需要接入一次。

| 模组提供的功能 | 接入方式 |
| --- | --- |
| 原版规则的配方、作物、武器、工作台 | 沿用对应的联机操作。自定义参数需另查 |
| Explicit Timings 的袭击预报 | 房主读取该模组生成的文字、说明与危险等级。队友通过本机模组绘制，保留颜色变化和悬停说明。右键只在本机隐藏，房主隐藏后仍给队友更新 |
| 玩家建筑的组件说明、普通独立开关 | 选中后会向房主查询，符合下文条件的按钮可以直接用 |
| 支持范围内的进度、储量、开关状态 | 使用下方 XML 规则，适合少量布尔值、整数或有限浮点数字段 |
| 人物、宠物、建筑、物品、植物或地图的自定义选项与操作 | [QuickSync 三行接入](../../../../examples/QuickSync/README.md) 和 [Sync、Mirror、On 接口指南](../../RimSphere.Compat.Api/README.md) |
| 全局殖民地/世界状态（`GameComponent`、`WorldComponent`、列表、策略） | `host.SyncGlobal<V>(key, read, apply, valid, trySet)` / `MirrorGlobal<V>` / `OnGlobal<V>`（单通道最高 16 KB JSON，空闲 0 字节） |
| 用普通动作按钮切换一个开关 | XML 里额外声明按钮和状态的对应关系 |
| 自定义建筑按钮、模式、档位、整数滑条 | 用 [IBuildingSettingsHost 和独立示例](../../../../examples/BuildingSetting/README.md) 注册可写设置。队友提交目标值，房主校验后将结果同步给全体共管端 |
| 自定义窗口、多步选目标、世界地图炮击、会改变多个对象的操作 | 需要单独处理选项、权限、有效目标和执行结果。参考 [TurretCommands.cs](TurretCommands.cs) 和 [CombatExtendedLoadouts.cs](CombatExtendedLoadouts.cs) |

## 只读字段与普通开关的 XML 示例

在双方启用、依赖星环共境的模组或兼容补丁的 `Defs` 目录下放一个 XML 文件。以下类型和字段均为示例，请替换为目标组件实际使用的名字。只需要显示数值时可以省略整个 `switches` 节点。内置用例见 [RimSphere_Defs.xml](../../../Common/Defs/RimSphere_Defs.xml)。已有 C# 适配器负责同一字段时，请保留一处注册，避免两条路径重复写入。

```xml
<?xml version="1.0" encoding="utf-8"?>
<Defs>
  <RimSphere.Client.Compat.ComponentSyncDef>
    <defName>Example_ReservoirStatus</defName>
    <component>Example.CompReservoir</component>
    <fields>
      <li>stored</li>
      <li>markedForTransfer</li>
    </fields>
    <switches>
      <li>
        <button>transferGizmo</button>
        <state>markedForTransfer</state>
      </li>
    </switches>
  </RimSphere.Client.Compat.ComponentSyncDef>
</Defs>
```

- `component` 填声明这些字段的 ThingComp 子类全名，派生组件也会使用该规则。每条规则用唯一的 `defName`。两边规则、字段顺序、模组版本要一致。
- `fields` 可列 1 至 12 个可写的实例字段，支持 bool、int 和有限 float。不要写属性、指针、物品引用、集合或运行时缓存。只选择能独立用于显示的状态。房主把数据传给队友，队友不会向房主回写字段。
- 当前采集范围为本图玩家建筑、已生成的玩家角色及所持主武器、可同步的地面搬运物品。大地图会分批更新。储物容器内部、完整管网、世界对象和所有模组的私有逻辑不在这条路径里。
- 普通开关要求原生 Command_Toggle，两个回调均直接绑定当前建筑的同一模组组件，且最终可见按钮中只有一个对应项。炮塔使用专门的战斗操作。
- `switches` 适用于保存在组件字段中的原生 Command_Action。每个 `state` 必须是本规则已列出的 bool，`button` 必须是该组件同名字段里实际保存的按钮，操作必须直接绑定该组件。只声明按一次确实会切换此状态的独立按钮。带确认窗口、消耗品或多步输入的操作不要这样声明。
- 队友请求的是期望状态，房主按当前对象和当前按钮重新检查，再按需触发一次。未选中、隐藏、禁用、重名冲突、权限不足、换图和旧请求需要分别测试。已执行的生产、伤害和资源消耗只能由房主结算一次。

## 复测建议

双方先分别修改同一项，检查房主的任务、资源和存档结果。再让队友保持选中，房主切换状态、禁用或拆除建筑，检查过期命令没有落到其他对象上。最后检查旁观、暂停、重连、未安装目标模组的存档和游戏日志。
