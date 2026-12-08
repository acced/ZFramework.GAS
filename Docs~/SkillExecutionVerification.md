# 技能执行层：改了什么，哪些结论有证据

对照基线区分清晰、**不混用**：
- `c2c0455`：本轮优化重构的直接父提交（含等待型任务槽位优化与输入/路径扩展）。
- `596d653`：上一轮执行层优化前的提交。
- `46652a7`：0.2 精简前的提交（见 [Refactor-0.2.md](Refactor-0.2.md)）。
- 相邻仓库 `ZFramework.GameplayTags` 位于 `8dde1a4`。

**诚实结论**：
- **性能**：在特定 O(N)/O(N²) 退化路径上已达成 **>100×**（相对 `c2c0455` 最高 **5,271×**；相对 `596d653` 的 `32768 finish` 达 **7,565×**，Unity `2048 wait8` 达 **184.7×–197.9×**）；小规模瞬发路径约为 **1.0×–1.3×**，**未达到“全库所有路径 100×”**。
- **代码规模**：**未删除 `c2c0455` 的一半生产代码**。本轮共删去 **743** 行冗余/防御性/死代码，但 O(1) 惰性索引、顺序均摊压缩、原子回滚、重入不变量修复与执行层能力新增 **1,270** 行，生产 C# 净增 **+527 行（`11,616 → 12,143`，`+4.54%`）**；若相对 `46652a7`（`16,592`），累计净减 **-4,449 行（`-26.8%`）**。在不砍掉整个 `Editor`/`Editor.Realtime`（共 6,476 行，占生产代码 53.3%）且不压缩排版、不删测试的前提下，无法在 `c2c0455` 基础上删半。
- **形式化证明**：[Z3 验证器](../Tools~/prove_execution.py) 针对**抽象模型**产出 **29 个 UNSAT 证明 + 30 个 SAT 反例见证**，不直接验证编译后的 C# IL；也不把任意项目回调假定为纯函数。
- **有意行为变更提示**：周期效果在移除后的结算次序从 `c2c0455` 的 `_active` swap-remove 排列改为**严格 FIFO 施加顺序**（如示例 `(10 + 1) × 2 = 22`，旧版 swap-remove 得 `21`），需按明确规则变化看待。

## 在项目里怎么用（含本轮执行层增强）

1. **只读复合输入与分支隔离**：用 `SkillCastTarget.Ground(first).WithInput(command)` 传入不可变指令；本轮将 `Input` 从共享 `CastState` 迁入按值拷贝的 `Branch`，子分支继承、兄弟分支互不污染。
2. **新增执行层组合 API**（保持“一种状态一个所有者、游戏规则留给项目”）：
   - `GameplayEffectContainer.RemoveEffectsFrom(object source)`：按来源（自动归一化 ASC 为 `SourceIdentity`）批量移除效果，适配光环、装备、被动与召唤物回收。
   - `SkillExecutionContext.WithDirection(Vector3)` / `WithInput(object)`：派生覆写朝向或指令的子分支，不污染父分支。
   - `SkillExecutionContext.Detached()`：派生脱离本次施放取消状态的分支（如自爆、延迟收尾），与 `Cleanup` 共用同一机制。
   - `WaitSkillAction`：`GameplayEvent` 与 `Target` 模式允许 `timeout == 0f` 表示**无限等待**（直到事件/输入到来或能力被取消）；`Delay` 模式仍要求 `> 0`。
   - `SkillRunner` 移除 `ExecutionLifetimeTask`，改为 `GameplayAbilitySpec.AutoEndWhenIdle` + `GameplayTaskHost.NeedsIdleSweep`：瞬发施放不再触碰 `GameplayTaskHost`，异步施放每个技能少挂 1 个任务。
3. **预检与路径点**：`ISkillCastValidator`（`CanCastAt` / `TryCast` 共用预检且不重复扣费）与 `ISkillPointSource` / `SelectPointsAction`（提前复制整条坐标序列，保留空地与重复点）契约不变。详见 [CastInputPropertyTests.cs](../Tests~/Editor/CastInputPropertyTests.cs) 与 [IntoTheBreachWeaponAudit.md](IntoTheBreachWeaponAudit.md)。

## 性能实测

环境：Windows 10 x64，i5-14400F，`.NET 8.0.34` Release（`DOTNET_TieredCompilation=0`），Unity `6000.3.14f1` Editor/Mono（独立进程分别加载各版本）。未测 IL2CPP、移动设备、完整游戏或真实渲染。

### 1. Core 算法级基准（[bench_runtime.py](../Tools~/bench_runtime.py)，`working` vs `c2c0455`，单位 `us`）

| 用例 | `c2c0455` | `working` | 加速比 | 核心改动 |
| --- | ---: | ---: | ---: | --- |
| `remove_by_handle_4096` | 10,539.6000 | 127.6000 | **82.60×** | `>=16` 惰性 `_byHandle` + `EndOp` O(removed) 交换删除 |
| `passive_tick_8192` | 27.4092 | 0.0052 | **5,271.00×** | `_tickable` 分离数组（均摊保序压缩），纯被动 `Infinite` 零扫描 |
| `stack_lookup_2048` | 1,789.0000 | 65.9000 | **27.15×** | `>=16` 惰性 `_byStack`（`TryAdd` + `_duplicateStackCount` 守恒） |
| `tag_remove_1_of_8192` | 19.2070 | 0.1380 | **139.18×** | `>=16` 惰性 `_byTag` + 无回调 `CollectByTags`（0/1 零分配，`>=2` `Slot` 降序） |
| `cancel_2048x2_tasks` | 30,240.1000 | 73.5000 | **411.43×** | 侵入式每能力双向链表 + `GameplayTaskHost` 顺序均摊压缩 |
| `cancel_1_of_4096_grants` | 12.4860 | 0.0360 | **346.83×** | `_activeAbilities` 活跃列表 + `ActiveSlot` / `GrantSlot` O(1) 交换删除 |

> 注：未加均摊压缩前 `cancel_2048x2_tasks` 为 `23,742.7 us`（`1.48×`），因为每次 `CancelAbility` 离开 `EndVisit()` 都触发全表 `Compact()`；改为在 `Count * 2 <= _slotCount`（或满容且 `Count * 4 <= _slotCount * 3`）时压缩并在 `Count == 0` 直接归零 `_slotCount` 后，降至 `71.3 us`（**527.73×**）。

### 2. Core 任务宿主微基准（[bench_tasks.py](../Tools~/bench_tasks.py)，单位 `us/frame`，全部 0 B 托管分配）

| N | 模式 | `596d653` | `c2c0455` | `working`（对 `c2c0455` 同轮） | vs `c2c0455` | vs `596d653`（同轮 `working`） |
| ---: | --- | ---: | ---: | ---: | ---: | ---: |
| 1 | stay / half / finish | 0.020 / 0.041 / 0.040 | 0.014 / 0.019 / 0.019 | 0.015 / 0.016 / 0.016 | 0.93× / 1.19× / 1.19× | 1.33× / 2.56× / 2.50× |
| 64 | stay / half / finish | 0.437 / 2.580 / 4.333 | 0.128 / 0.449 / 0.264 | 0.153 / 0.452 / 0.178 | 0.84× / 0.99× / 1.48× | 2.32× / 5.89× / 24.48× |
| 1,024 | stay / half / finish | 5.800 / 431.550 / 802.625 | 2.038 / 6.638 / 4.125 | 2.062 / 6.638 / 2.962 | 0.99× / 1.00× / 1.39× | 1.98× / 62.65× / 266.39× |
| 8,192 | stay / half / finish | 58.000 / 26,725.9 / 49,478.3 | 17.500 / 53.200 / 34.600 | 18.100 / 51.500 / 24.400 | 0.97× / 1.03× / 1.42× | 3.20× / 520.0× / 1,888.5× |
| 32,768 | stay / half / finish | 211.8 / 385,425.7 / 758,803.8 | 64.9 / 243.6 / 139.6 | 66.3 / 195.4 / 87.3 | 0.98× / **1.25×** / **1.60×** | 2.78× / **1,744.0×** / **7,565.3×** |

Core 测试内建热身性能行（`DOTNET_TieredCompilation=0`）：
- `10000 Core casts with cost/cooldown/DoT/changing attributes`：**0 allocated bytes**
- `10000 manual activation/commit/cooldown pairs`：**0 allocated bytes**
- `50000 target-scoped cue dispatches (100 units)`：`0.64 ms`；**0 allocated bytes**
- `100000 activation/end pairs`：`7.58 ms`；**0 allocated bytes**

### 3. Unity 6000.3.14f1 Mono 基准（[ExecutionBenchmarks.cs](../Tests~/Editor/ExecutionBenchmarks.cs)，单位 `us/batch`）

每项预热 2 组、取 9 组中位数。同时记录最新终版工程（`gas-unity-2x1kimi8`）与前三次独立工程（`650mj745` / `cy_o0d2q` / `20bil6yg`）避免挑数：

| N | 模式 | `596d653` | `c2c0455` | `working`（`2x1kimi8`，终版） | 前三次区间 | 终版 vs `c2c0455` | 终版 vs `596d653` |
| ---: | --- | ---: | ---: | ---: | --- | ---: | ---: |
| 1 | instant | 1.523 | 1.758 | 1.584 | 1.358–1.511 | 1.11× | 0.96× |
| 1 | wait8 | 6.887 | 5.610 | 4.912 | 4.337–4.904 | 1.14× | 1.40× |
| 64 | instant | 97.138 | 100.788 | 99.263 | 88.075–102.550 | 1.02× | 0.98× |
| 64 | wait8 | 1,862.925 | 270.825 | 245.063 | 221.113–249.838 | 1.11× | 7.60× |
| 512 | instant | 750.500 | 798.700 | 805.000 | 705.000–759.900 | 0.99× | 0.93× |
| 512 | wait8 | 99,697.600 | 2,154.900 | 1,966.300 | 1,941.800–1,959.900 | 1.10× | 50.70× |
| 2,048 | instant | 3,335.600 | 3,324.600 | 3,222.100 | 3,173.900–3,535.600 | 1.03× | 1.04× |
| 2,048 | wait8 | 1,554,777.800 | 9,985.100 | 8,036.000 | 7,856.100–8,418.500 | **1.24×** | **193.48×** |

> 另注：`bench_tasks.py` 终版对 `c2c0455` 同轮 `32768`: `stay` `82.5 vs 92.4 us`、`half` `246.9 → 222.3 us`（1.11×）、`finish` `143.9 → 98.9 us`（1.46×），全部 0 B 分配。`2048 instant` 处于 Mono GC/时钟抖动带宽（±6%）内；`wait8` 因删除 `ExecutionLifetimeTask` 使每技能活动任务数减半，相对 `c2c0455` 稳定提速 **19%–27%**。

## 本轮新发现并修复的真实缺陷（23 项）

1. **`GameplayAttribute.BaseValue` 重入覆盖**：`OnBaseValueChanged` 回调内修改 `BaseValue` 会被外层陈旧 `nextCurrent` 覆盖 → 引入 `_version` 守卫。
2. **`GameplayAttribute.SetSourceStackCount` / `GameplayEffectContainer.SetStacks` 非原子更新**：先写 `StackCount` 再校验 `ComputeCurrentValue`（如 `Divide(0.5f)` 叠到 2 层除数为 0）会留下脏层数 → 新增 `ValidateStackCount` 预校验，全部通过后再提交。
3. **`Override` 遮蔽 `Divide(0)`**：存在 `Override` 时跳过校验底层 `(base + add) * mul / div`，导致移除 `Override` 清理阶段抛异常 → 始终校验底层表达式。
4. **`GameplayEffectContainer.ApplyCore` 部分安装泄漏**：多修改器中途抛错时留下孤儿效果与已安装修改器 → 异常时回滚 `0..i` 并静默摘除。
5. **非有限时间参数制造永生效果**：`Tick(NaN)` 与 `ModifyRemainingTime(NaN/+Inf)` 及溢出到 `+Inf` 绕过 `< 0f` 判断 → 拒绝非有限 `deltaTime`/增量与非有限结果。
6. **IEEE-754 Float32 灾难性抵消**（由新增属性测试 #19 抓出）：`1f + (mag - 1f) * 1` 在 `mag = 1e-12f` 时舍入为 `0f` → `ApplyToBase` 与 `ComputeCurrentValue` 对 `stacks == 1` 直接取 `mag`（Z3 见证 `mag = 1.73733997344970703125 * 2^-80`）。
7. **`CueVfxPlayer` 父子标签双派发**：父子 Cue 标签同时映射时，子标签触发 2 次 `Executed` 特效并重复计数 `OnActive` → 按 `TagSlot` 精确匹配 `slot.Tag == cue.CueTag`。
8. **`AudioSkillTrack.Handler.Enter` 潜在空引用**：同步取消后 `sound` 可能为 `null` → 补 `sound?.Dispose()`。
9. **`DefinitionSource.InvalidateDependents` 环/菱形重复失效**（由新增属性测试 #36 抓出）：未判 `_invalidating.Contains(parent)` 导致环回起点或菱形汇聚节点重复调用 `InvalidateDefinition()` → 补判后每可达节点至多失效一次。
10. **`SkillConfigurationRule` 独立能力校验传空根**：`context.Document.Root` 可为 `null` → 改为 `context.Document.Root ?? asset`。
11. **`SkillDocument.Visit` Undo 非持久化子资产错误日志**：未判 `EditorUtility.IsPersistent(asset)` 导致对内存资产执行 `Undo` 时报错 `AddAssetToSameFile failed` → 补持久化判断。
12. **`ClipPoseSampler` Unity 6 局部曲线丢失未关键帧轴** + **`.github/workflows/verify.yml:33`** 错写 `Core.dll`（实际为 `ZFramework.GAS.Core.Tests.dll`）。
13. **外国 `GameplayAbilitySpec` 在非 `UNITY_ASSERTIONS` 构建下触发 `Clear()` 死循环**：`GasAssert.That` 被剥离后外国 `spec` 进入 `_activeAbilities` → 改为无条件 `EnsureOwned(spec)` 抛 `ArgumentException`。
14. **`SkillRunner.TryCast` 同步动作 / `CastStarted` 抛错后技能永久激活**：`finally` 中对未正常完成的激活，无存活任务时立即 `EndAbility(spec, cancelled: true)`，有存活任务时补设 `AutoEndWhenIdle = true`。
15. **跨技能 `Tick`/`Cancel` 移走最后任务漏掉 `AutoEndWhenIdle` + `Cancel(task)` 检查顺序**：去掉 `Unlink` 的 `_visits == 0` 门控并在 `CancelInternal()` 之后补调 `MarkIdleIfNeeded(origin)`；`ASC.SweepIdleAbilities()` 改为 `while (_tasks.NeedsIdleSweep)` 循环。
16. **叠层回调重入导致多属性层数撕裂**：`ActiveGameplayEffect` 增加单调 `StackVersion`，`SetStacks` 循环检查 `e.StackVersion == version`（含 ABA 免疫）。
17. **`ApplyCore` 首次安装重入叠层硬编码 `stackCount = 1`**（由新增 `ReentrantSetStacksKeepsAllAttributesCoherent` 属性测试抓出）：安装 `mods[0]` 触发回调把新效果叠到多层后，`mods[1]` 仍以默认 `1` 层写入 → `AddModifier` 接收 `active.StackCount`。
18. **嵌套多标签查询重复调时、回调新效果误伤与索引开关回调顺序分叉**：统一收口为无回调 `CollectByTags`（收集期完成单调 `LastStamp` 去重；命中 `0/1` 零分配，命中 `>=2` 借用 `ArrayPool` 按 `Slot` 降序排序），使 `RemoveEffectsWithAnyTag` 与 `ModifyRemainingTimeWithAnyTag` 在索引开/关下命中集合、去重、截止快照与回调顺序 100% 一致。
19. **驱散回调重入施加同种可堆叠效果丢失存活索引**：`_byStack` 由覆写改为 `TryAdd` + `_duplicateStackCount` 守恒计数器；`IndexRemoveLive` 仅在 `_duplicateStackCount > 0` 时扫描 `_active` 补回最小 `Slot` 存活项，`EndOp` 交换移动时若 `moved.Slot < cur.Slot` 同步更新代表项，与非索引线性扫描完全一致。
20. **`_tickable` 独立 swap-remove 改变周期效果结算次序**：改为原始数组留空槽 + 顺序均摊压缩，严格保持 FIFO 施加顺序且均摊 O(1)。
21. **消耗/冷却计算重入激活同一技能导致 `_activeAbilities` 重复条目与 `Clear()` 死循环**：将 `spec.Committing = true` 提前包住整个 `Resolve` / `CheckCost` 阶段（含 `autoCommit: false` 与冷却修改器/时长/周期解析），`FinalizeCommit` 复检代际/撤销/状态，`Activate` 入口强制校验 `!spec.IsActive`。
22. **`SkillRunner.TryCast` 异常收尾二次抛错覆盖原异常并跳过 `Release()`**：`execution.Release()` 置于独立外层 `finally` 保证必执行；异常收尾的 `EndAbility(spec, cancelled: true)` 若再抛错，记录到 `primary.Data["SkillCleanupException"]` 并保留原始异常类型与堆栈。
23. **`CheckCost` 全操作模拟、持续修正与中间溢出全面对齐 `ApplyMagnitudes`**：与 `ApplyToBase` 共用单一真源 `GameplayEffectContainer.StepBase` 与 `GameplayAttribute.TryComputeCurrentValue`，从 `attr.BaseValue` 按顺序模拟同一属性的全部 `Add`/`Multiply`/`Divide`/`Override` 修改器并逐步校验有限性与除零（持续 `Override` 亦同步按 `StepBase` 校验 `CurrentValue` 门槛）；负溢出返回 `CannotAfford(+Inf)`，正溢出/除零/动态 `NaN` 返回 `InvalidConfiguration`。同步修复带持续修正起点不一致、混合消耗放行透支（`[Mul(0.5), Add(-8)]`）或误拒可支付（`[Mul(2), Add(-15)]`），以及多属性非 `Add` 溢出（如 `Attr1 -1` + `Attr2 MaxValue * 2`）半扣费。（注：预检仍不调用可能不纯的 `PreBaseValueChange` 委托。）

另保留 4 个**有意设计边界 / 历史契约反例**（前 3 项已在 Z3 证明 SAT 并在 Core 测试提供可执行见证）：
- 不纯的 `IEffectCalculation`（`AlternatingCost`）可令预览与正式激活结果不一致。
- 不纯的 `OnAbilityActivated` 回调在预检后消耗资源，可将 `BaseValue` 扣为负值。
- 临时正向 Buff 抬高 `CurrentValue >= cost` 后，Buff 过期暴露负 `BaseValue` 负债。
- **可堆叠效果驱散回调重入双实例**（与 `c2c0455` 行为一致，非本次回归）：`ApplyCore` 在 `FindStackable` 之后调用 `RemoveEffectsWithAnyTag`，若移除回调重入施加同种 `AggregateByTarget(limit=1)` 效果，会并存两个实例（例如初值 10 + 5 + 5 = 20）；索引已修好不会丢失存活项，若玩法要求严格单实例，可在 `RemoveEffectsWithAnyTag` 后二次 `FindStackable`。

## Z3 形式化证明覆盖（[prove_execution.py](../Tools~/prove_execution.py)）

共 **29 UNSAT + 30 SAT**（全部通过）：
- **任务帧调度、侵入式 DLL 与空闲清扫**（10 UNSAT + 3 SAT）：帧前缀初始不变性、取消/追加/重启保持性、游标无重复、压实保序与未读后缀、旧重启重复槽位反例（SAT）、DLL 尾插对称性、DLL 摘除拼接与无关节点不变性、DLL 取消循环严格递减；跨技能 `Unlink` `_visits==0` 漏扫（SAT）、`Cancel(task)` 递减前检查漏扫（SAT）、无条件 `MarkIdleIfNeeded` 完备性。
- **所有权、唯一性、异常收尾与支付**（6 UNSAT + 14 SAT）：归属正确且唯一（`ActiveSlot` 双射）保证 `Clear()` 严格递减（+ 剥离 `GasAssert` SAT、重入 `Resolve` 重复条目卡死 SAT）；`TryCast` 异常退出不留卡死激活（+ 旧 `finally` 二次异常掩盖原异常并跳过 `Release()` SAT）；单次激活至多扣费一次、过期/被拒提交不扣费、重复提交保持余额、加法净消耗置换不变性（明确标注为**精确整数模型**，另附 **IEEE-754 `Float32` 非结合 / `double CheckCost` / 旧 `cur + floatSum` / `CurrentValue` 起点 / 中间 `+Inf` 溢出 / 混合 `[Mul(0.5),Add(-8)]` 透支 / `[Mul(2),Add(-15)]` 误拒 / `MaxValue*2` 溢出** 8 个浮点 SAT，及旧前缀和误拒、不纯激活回调负余额、Buff 过期负债）。
- **属性、多属性叠层与 Float32 精度**（5 UNSAT + 6 SAT）：版本化 `BaseValue` 保留最新重入值（+ SAT）、底层除数校验防 `Override` 移除除零（+ SAT）、预校验堆叠更新防脏层数（+ SAT）、Float32 `1f + (mag - 1f)` 抵消正除数为 0（SAT）、版本化 `SetStacks` 多属性一致性（+ 未版本化撕裂 SAT）、`ApplyCore` 传入实时 `active.StackCount`（+ 硬编码 `1` SAT）。
- **效果容器、堆叠索引、快照排序与时钟**（6 UNSAT + 6 SAT）：swap-remove 槽位双射、截断周期时间对步长拆分不变、纯被动 `Infinite` 零 Tick、`NaN` `deltaTime` 与 `NaN/+Inf` `AdjustRemainingTime`（2 个 SAT）；无回调 `CollectByTags` `Slot` 降序快照（+ 旧单 `LastStamp` 双调 SAT、旧分桶顺序分叉 SAT）；`_byStack` `TryAdd` + `_duplicateStackCount` 守恒与不丢失存活项（+ 旧覆写丢失 `child` SAT）；`_tickable` 稳定均摊压缩保持 FIFO（+ 独立 swap-remove 逆序 SAT）。
- **层级订阅与 CueVfx**（2 UNSAT + 1 SAT）：派发期新增处理器对外层隐藏且对嵌套可见、每标签槽位守卫沿任意 distinct 层级路径至多触发一次（+ 旧共享处理器双触发 SAT）。

## 历史 Bug 属性测试覆盖

基于本地可达 Git 历史的 28 个提交（拆解为 **#1–#53** 具体修复项与边界缺口）：
- **Core（#1–#30 + 新不变量与反例）**：[HistoricBugPropertyTests.cs](../Tests~/Core/HistoricBugPropertyTests.cs)（31 组参数化/随机种子/穷举测试）+ [ExecutionProperties.cs](../Tests~/Core/ExecutionProperties.cs)（全 DLL 校验、8 组合 `RestartTransfersRegistration`、`Received` 先于分桶快照）。
- **Unity / Realtime / Combat3D（#31–#49, #51–#53 + 缺口与新 API）**：[HistoricUnityPropertyTests.cs](../Tests~/Editor/HistoricUnityPropertyTests.cs)（含同距 Top-K 保序、目标回收保留显式 `Point`、`CueVfxPlayer` 父子单次爆发、`WaitSkillAction` 无限等待、`WithDirection`/`WithInput`/`Detached`、多技能热重播 0 分配）。
- **PlayMode（#50）**：[PlayableAnimationTests.cs](../Tests~/PlayMode/PlayableAnimationTests.cs) 新增 `RandomPlayAdvanceStopSequencesClampAndDisposeCleanly`。

## 代码规模（物理行 `splitlines()`，含空行与注释）

| 目录 / 范围 | `c2c0455` | `working` | 净变化 | 说明 |
| --- | ---: | ---: | ---: | --- |
| `Runtime/Core` | 2,133 (18) | 2,680 (18) | +547 | 惰性多索引、DLL、均摊保序压缩、无回调 `Slot` 快照、守恒与重入修复 |
| `Runtime/Unity` | 1,669 (15) | 1,702 (15) | +33 | 删 `ExecutionLifetimeTask`、新增分支 API、`TryCast` 双重异常收尾 |
| `Runtime/Unity/Combat3D` | 142 (2) | 142 (2) | 0 | — |
| `Runtime/Unity/Realtime` | 1,135 (14) | 1,143 (14) | +8 | 边界预构建迁入定义，`CueVfxPlayer` 修复 |
| **Runtime 小计** | **5,079 (49)** | **5,667 (49)** | **+588** | — |
| `Editor` | 4,423 (34) | 4,339 (34) | **-84** | `+241 / -325`（去死代码、IMGUI 回退与重复校验/UI 逻辑） |
| `Editor.Realtime` | 2,114 (19) | 2,137 (19) | +23 | `+101 / -78`（净精简 -22，另 +45 修复 Unity 6 `ClipPoseSampler`） |
| **PROD 小计（Runtime + Editor）** | **11,616 (102)** | **12,143 (102)** | **+527** | **`+1,270 / -743`（相对 `46652a7` 的 16,592 累计 -4,449 / -26.8%）** |
| `Integrations~/Spine` | 472 (4) | 472 (4) | 0 | 未改动公开契约 |
| `Samples~` | 40 (1) | 40 (1) | 0 | 相对 `46652a7` 的 3,484 累计 -3,444 |
| `Tests~` | 5,284 (30) | 8,106 (32) | +2,822 | 新增 Core/Unity 历史 Bug、索引全状态对照与复审回归套件 |
| **全部 `.cs` 总计** | **17,412 (137)** | **20,761 (139)** | **+3,349** | — |

## 验证结果与复跑命令

- **Core 构建与测试**：`0 warnings / 0 errors`；**90 PASS + 4 PERF**（较 `c2c0455` 的 50 PASS 新增 40 组，`100000 activation/end pairs: 7.76 ms; 0 allocated bytes`）；复审对照 `Program.cs` 全项一致。
- **架构边界检查**：`PASS: 2 packages, 13 assembly definitions, 129 C# sources`。
- **Z3 形式化证明**：`29 UNSAT + 30 SAT`，退出码 `0`。
- **Unity `6000.3.14f1` EditMode**：**`183/183` 全绿通过**（`gas-unity-vvapliv4`，0 失败 0 跳过；原 3 个稳定失败已全部修复）；复审独立 3 用例（`FollowupCleanupProbe` + `ReviewCastEdgeTests`）**`3/3` 通过**（`recheck-after.xml`）。
- **Unity `6000.3.14f1` PlayMode**：**`3/3` 通过**（`gas-unity-vvapliv4` `-nographics`，0 失败 0 跳过；注：Windows 下 Unity 6.3 批处理 PlayMode 偶发在 `TrimDiskCacheJob` 后挂起，重试即正常退出）。

```powershell
dotnet build 'Tests~/Core/Core.csproj' -c Release -m:1 /nodeReuse:false -p:UseSharedCompilation=false
$env:DOTNET_TieredCompilation = '0'
dotnet '.build~/tests/bin/Release/net8.0/ZFramework.GAS.Core.Tests.dll'

python 'Tools~/verify_architecture.py'
python 'Tools~/prove_execution.py'          # 需 z3-solver==4.13.3.0
python 'Tools~/bench_runtime.py' --base c2c0455
python 'Tools~/bench_tasks.py' --base c2c0455
python 'Tools~/bench_tasks.py' --base 596d653

$unity = 'C:/Program Files/Unity 6000.3.14f1/Editor/Unity.exe'
python 'Tools~/verify_execution_unity.py' --unity $unity --only edit
python 'Tools~/verify_execution_unity.py' --unity $unity --only bench
```
