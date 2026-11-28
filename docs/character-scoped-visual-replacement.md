# 按本地角色替换技能演出

ATR 按本地施放者和技能 ID 匹配预设。Lumina 提供游戏原值和资源路径。Dalamud Hook 在客户端选择演出资源时传入替换编号，游戏继续负责播放时序、附着位置和受击目标。共享 `Action` 行始终只读。

## 预设字段

| 字段 | 编号 | 替换位置 |
| --- | --- | --- |
| `AnimationStart` | `ActionCastTimeline` 行号 | 客户端解析起手条目前替换编号。所选条目的 `Name` 指向起手时间轴，`VFX` 可以指定附带的起手特效。 |
| `AnimationEnd` | `ActionTimeline` 行号 | 在释放演出处理里替换。动作结果处理中的释放分支也传入同一个预设值。 |
| `ActionTimelineHit` | `ActionTimeline` 行号 | 在即时和延迟命中派发前替换。规则按施放者匹配，受击目标沿用客户端原有列表。 |
| `CastVfx` | `ActionCastVFX` 行号 | 在独立读条特效创建时替换。客户端按所选行解析 `VFX` 资源。 |

`.tmb` 可以包含动作、VFX、音效和飘字设置。具体播放内容取决于所选条目。[预设字段定义](../Hookers/ActionOffsetDefinition.cs) · [VFXEditor 的技能资源解析](https://github.com/0ceal0t/Dalamud-VFXEditor/blob/main/VFXEditor/Select/Tabs/Actions/ActionRowVfx.cs)

## 实现

- [预设模型](../Models/ActionOffsetModel.cs) 在字段、开关或优先级变化时更新 [生效值](../Hookers/ActionOffsetAction.cs)。每个技能和字段选用已启用的最高优先级预设。新增条目和恢复默认值共用 Lumina 字段映射。
- [施放者识别](../Hookers/LocalActionVisualHooks.cs) 在起手、释放、动作结果接收和延迟命中入口建立本次调用的替换范围。`ActionEffectHandler.Receive` 提供即时命中的施放者实体和技能 ID。延迟命中在客户端记录的施放者和来源序号一致时使用对应的技能 ID。嵌套调用结束后恢复外层范围。
- [资源选择](../Hookers/VisualSelectionHooks.cs) 由 Dalamud 扫描签名定位，在匹配数量和原指令字节通过检查后安装 Hook。Iced 解析延迟 Hit 的栈位置并生成机器码。替换保留原调用的目标和其他参数，卸载时恢复插件安装的指令跳转。客户端版本仍需通过兼容性检查。

公开的 `PlayTimeline` 和 `PlayActionTimeline` 接口提供播放者和时间轴 ID。部分起手演出直接进入更底层的播放函数，独立施法 VFX 也有自己的创建分支。ATR 在这些分支各自选择资源的位置接入，并沿用上游传递的技能上下文。[PlayTimeline](https://github.com/aers/FFXIVClientStructs/blob/main/FFXIVClientStructs/FFXIV/Client/Game/Control/ActionTimelineSequencer.cs) · [TimelineContainer](https://ffxiv.wildwolf.dev/api/FFXIVClientStructs.FFXIV.Client.Game.Character.TimelineContainer.html)

## 验证范围

- 已核对国际服客户端 `2026.11.03.0000.0000` 和 Dalamud `15.0.4.1`。
- 游戏内 Fire（`141`）日志确认起手 `32`、释放 `449`、读条 VFX `8` 均被选择。客户端响应序号匹配时，延迟命中选中了 `1875`。该资源的 TMB 只包含飘字设置。
- 另一次 Fire 的延迟命中进入客户端时，响应序号尚未匹配，客户端在选择命中资源前结束了该分支。ATR 沿用客户端的派发条件。
