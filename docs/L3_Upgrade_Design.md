# OpenTAP WPF 测试台 L2 → L3 架构升级设计

> 文档编号：DES-L3-001
> 适用项目：`OpticalTestWpf`（光模块自动化测试台）
> 目标层级：从 **L2 任务并发 + 资源锁** 升级到 **L3 中心队列 + 工位化调度**
> 前置约束：示波器 **公用一台**；设备通过 `IDeviceSet` 模拟，调用签名与真机一致
> 日期：2026-12-12

---

## 0. 一句话定位

**把"每个模块各自抢锁"改成"一个中心调度器把测试项派发给各设备工位"，从而让流水编排显式、可控、公平，并为将来跨进程扩展留出接口——但不承诺比现在更快。**

---

## 1. 背景与现状

### 1.1 当前 L2 实现（已交付）

`ParallelTestEngine` 的实现要点（见源码）：

- 勾选的每个模块启动一个 `RunModuleAsync`，`Task.WhenAll` 等待全部完成；
- 独占设备（示波器 / OSA / BERT）各一把 `SemaphoreSlim(1,1)`，在 `ExecuteItemAsync` 里 `WaitAsync` → 测量 → `Release`；
- 工位独立资源（电源 / 功率计 / I2C）不加锁，直接并发；
- 每项记录"排队段 + 执行段"的墙钟时间轴，供甘特图实时推进与回放；
- 测量与判定复用 `MeasurementExecutor`，与串行引擎口径一致。

### 1.2 L2 的三个结构性问题

| 问题 | 表现 | 后果 |
|---|---|---|
| **调度权在操作系统** | 谁先拿到锁由 `SemaphoreSlim` 等待队列与线程调度决定 | 顺序不确定，无法复现、无法干预 |
| **无全局视图** | 每个模块只看自己下一项，不知道别的模块在等什么 | 不能做瓶颈感知派发，可能把示波器空档浪费在无关任务上 |
| **可能饥饿** | 后到的模块理论上可被持续抢先 | 产线上表现为"某模块迟迟不出结果"，节拍方差大 |

> 注意：这三点都是**可控性 / 确定性**问题，不是**速度**问题。前面已论证：示波器单例锁决定了 8 模块总时长下限 ≈ 57.6 s，当前 ≈ 60 s 已逼近下限。L3 的收益不在这里。

### 1.3 为什么还要升 L3

| 收益 | 说明 |
|---|---|
| 编排显式化 | 甘特图能直接显示"同一时刻 M01 在示波器、M02 在 BERT、M03 在初始化" |
| 确定性 | 派发顺序由策略决定，同输入必得同输出，便于复现与审核 |
| 公平性 | 显式老化（aging）避免饥饿，节拍方差收敛 |
| 可扩展 | 调度器与工位解耦后，未来可把工位搬到独立进程 / 独立机器 |
| 可干预 | 可插入优先级（急单）、跳过、限速等策略而无需改引擎 |

---

## 2. 业界依据

| 来源 | 做法 | 对 L3 的启示 |
|---|---|---|
| [EXFO CTP10 共享配置应用笔记](https://www.exfo.com/contentassets/2a1f5ac8511b4c8dbb62144c34e73759/exfo_anote375_ctp10-test-platform-sharing-configuration_v1_en.pdf) | server-client 架构，所有测量请求集中到 server 的 FIFO 队列，与各工位并行通信；原文称其 "more robust, flexible and deterministic" | **中心队列 + 确定性派发**是产线公认的进阶路径 |
| [Keysight FlexOTO 应用说明](https://helpfiles.keysight.com/scopes/FlexDCA-UG/Content/Topics/Apps/FlexOTO-app.htm) | "不按线性顺序执行测试"，而是解析测试算法、按时序需求分发到 DUT fixture / DCA-M / switch | 派发应由**策略**决定，而非线程调度；为 L4 预留算法级编排入口 |
| [能光智翼 800G 终测配置](https://www.wingoptics.com/topic/optical-module-test-calculation) | 32 槽位共享 8 台 DCA，靠软件排程把仪器闲置率压到最低 | 工位化共享是产线标准配比思路 |
| [OpenTAP Developer Guide v9.30](https://github.com/opentap/opentap/releases/download/v9.30.0/OpenTAP.Developer.Guide.pdf) | Parallel Step + Lock Step + Deferred Processing；跨 Session 共享用 system-wide lock | L2 用的是其"锁"路径；L3 是中心队列路径，与其 server-client 建议同向 |

---

## 3. L3 架构设计

### 3.1 核心概念（先统一名词）

本项目里"工位"一词有歧义，文档中严格区分：

| 名词 | 定义 | 现有对应物 |
|---|---|---|
| **模块槽位** ModuleSlot | 放 DUT 的物理位置，1..8 | `ModuleSlot` |
| **设备工位** StationWorker | 占用某类仪器并执行测量的**逻辑执行单元** | 新增，替代 `SemaphoreSlim` |
| **测试任务** TestJob | 可调度的最小单元 = 某模块的某一测试项 | 由 `TestItem` 派生 |
| **模块工件** ModuleJob | 一个模块在流水线中的进度与状态 | 新增 |

### 3.2 数据流

```
配方 BuildRecipe()
      │
      ▼
 JobFactory 拆分 ──► TestJob[]（每个模块 × 每测试项 = 一个任务）
      │
      ▼
 ┌───────────────────────────────────────────┐
 │  中心调度器 TestScheduler                  │
 │  ┌─────────────────────────────────────┐  │
 │  │ ReadyQueue（每个模块当前的"下一项"）  │  │
 │  └─────────────────────────────────────┘  │
 │         │  IDispatchPolicy.Select(...)     │
 └─────────┼─────────────────────────────────┘
           │ 按资源类别派发
     ┌─────┼──────┬─────────┬──────────┐
     ▼     ▼      ▼         ▼          ▼
 ScopeW   OsaW   BertW   LocalW×8   （更多工位…）
 (1串行) (1串行) (1串行)   (并行N)
     │     │      │         │
     └─────┼──────┴─────────┘
           ▼ 完成事件
   ModuleJob 推进 → 下一项回 ReadyQueue
           ▼
   甘特图 Segments（执行段 / 排队段）+ 工位视图
```

### 3.3 用工位 worker 替代锁（关键等价性）

这是 L3 相对 L2 最重要的一处改造：

| L2（锁模式） | L3（工位模式） |
|---|---|
| 多个 Task 竞争 `SemaphoreSlim(1,1)` | 一个 `StationWorker` 用 `Channel<TestJob>` 串行消费 |
| 互斥由信号量许可保证 | 互斥由**单消费者**天然保证 |
| "谁下一个"由线程调度决定 | "谁下一个"由**入队顺序 / 策略**决定 |
| 排队时间靠 `WaitAsync` 前后计时 | 排队时间靠 `job.EnqueuedAt → job.StartedAt` 计算 |

**结论**：两者互斥效果完全等价，但工位模式把调度权从运行时收回到代码里——这正是 L3 的价值来源。独占设备设 `Concurrency = 1`；工位独立资源设 `Concurrency = N`（= 槽位数），保持并行。

### 3.4 组件职责

| 组件 | 职责 | 状态 |
|---|---|---|
| `TestScheduler` | 主调度循环；收集就绪任务、调用策略派发、等待完成事件、推进模块 | 新增 |
| `IDispatchPolicy` | 派发策略接口（`FifoPolicy` / `BottleneckAwarePolicy` / `PriorityPolicy`） | 新增 |
| `StationWorker` | 每类资源一个；内部 `Channel` + `Concurrency` 个消费者，串行/并行执行任务 | 新增 |
| `ModuleJob` | 模块的阶段游标、待办队列、完成标志 | 新增 |
| `JobFactory` | 把 `TestItem[]` 拆成 `TestJob[]`，建立同模块内阶段依赖 | 新增 |
| `MeasurementExecutor` | 测量与判定 | **复用，不改** |
| `GanttRow` / `GanttSegment` | 时间轴记录与回放 | **复用，不改** |
| `ParallelViewModel` | 增加队列视图、工位视图、策略切换 | 改造 |
| `TestEngine`（串行页） | 完全不动 | 保持 |

---

## 4. 调度策略

### 4.1 接口

```csharp
public interface IDispatchPolicy
{
    /// <summary>从就绪任务中挑一个派发；返回 null 表示本轮不派发。</summary>
    TestJob? Select(IReadOnlyList<TestJob> ready, IReadOnlyStations stations);
}
```

### 4.2 三种内置策略

| 策略 | 规则 | 用途 |
|---|---|---|
| `FifoPolicy` | 按 `EnqueuedAt` 升序 | 基线，可复现 |
| `BottleneckAwarePolicy` | 示波器工位空闲时优先派发需要示波器的任务；其余 FIFO | 减少瓶颈工位空档（收益小，但语义正确） |
| `FairnessPolicy` | 以 `LastDispatchedAt` 老化排序，优先最久未服务的模块 | 消除饥饿，收敛节拍方差 |

默认 `FairnessPolicy`（叠加瓶颈感知）。策略可运行时切换，便于演示对比。

### 4.3 调度主循环（伪代码）

```
初始化：每个未完成模块取第一项 → ReadyQueue

while (未完成模块 > 0):
    // 1) 尽量填满空闲工位
    while (ReadyQueue 非空 且 存在空闲工位):
        job   = policy.Select(ReadyQueue, stations)   // 按策略挑选
        worker = stations[job.Resource].IdleWorker()
        if worker == null: break
        worker.Dispatch(job)                          // 入 Channel，记录 EnqueuedAt
        ReadyQueue.Remove(job)

    // 2) 等任意一个工位完成任务
    done = await Task.WhenAny(allWorkerCompletionSources)

    // 3) 推进完成任务的模块
    job = done.Job
    记录执行段（StartedAt → FinishedAt）、判定结果
    job.ModuleJob.Advance()
    if 模块还有下一项: ReadyQueue.Add(模块下一项)
    else: 标记模块完成
```

**要点**：循环里没有锁、没有 `Task.Run`。所有工位消费者在 UI 同步上下文以 `await` 协作式推进，延续 L2 已验证的线程安全做法（见 `ParallelTestEngine` 注释）。

### 4.4 依赖约束

- **同模块内**：`初始化 → TX → RX → DDM` 严格顺序（`ModuleJob` 一次只暴露"下一项"）；
- **跨模块**：无约束，任意交错；
- **阶段内同 lane**：T2/T3 都依赖示波器，由工位串行化，无需额外依赖声明。

---

## 5. 核心数据结构

```csharp
// 可调度任务
public sealed record TestJob(
    int ModuleIndex,
    string ItemId,
    InstrumentKind Resource,
    int PhaseOrder,
    int StepOrder)
{
    public long EnqueuedAt { get; set; }
    public long StartedAt { get; set; }
    public long FinishedAt { get; set; }
    public ModuleJob? Owner { get; init; }
}

// 模块工件：只暴露"下一项"
public sealed class ModuleJob
{
    public int ModuleIndex { get; init; }
    public IReadOnlyList<TestJob> Jobs { get; init; } = Array.Empty<TestJob>();
    private int _cursor;
    public TestJob? Current => _cursor < Jobs.Count ? Jobs[_cursor] : null;
    public bool Completed => _cursor >= Jobs.Count;
    public void Advance() => _cursor++;
}

// 设备工位：Concurrency=1 即独占，=N 即工位独立
public sealed class StationWorker
{
    public InstrumentKind Resource { get; init; }
    public int Concurrency { get; init; }
    public int BusyWorkers { get; }
    public bool HasIdleWorker => BusyWorkers < Concurrency;
    public void Dispatch(TestJob job);          // 入 Channel<TestJob>
    public event Action<TestJob>? JobFinished;  // 完成事件，供调度器推进
}

// 调度器
public sealed class TestScheduler
{
    public TestScheduler(IDeviceSet devices, IDispatchPolicy policy);
    public event Action<GanttSegment>? SegmentFinished;
    public event Action<RunLog>? Log;
    public Task<ParallelRunSummary> RunAsync(
        IReadOnlyList<int> selectedModules, long serialBaselineMs, CancellationToken ct = default);
}
```

> 数据结构与现有 `TestItem` / `TestPhase` 解耦：`TestJob` 只保存调度所需的键，`TestItem` 仍是数据与判定的载体，通过 `(ModuleIndex, ItemId)` 关联。

---

## 6. 与现有代码的映射

| 现有文件 / 类 | L3 处理 | 说明 |
|---|---|---|
| `Services/ParallelTestEngine.cs` | **拆分重构**为 `TestScheduler` + `StationWorker` + `ModuleJob` + `JobFactory` | 保留对外的事件签名与 `RunAsync` 入口 |
| `Services/MeasurementExecutor.cs` | 不变 | 单一真相源 |
| `Services/Benchmark.cs` | 不变 | 加速比基准 |
| `Services/TestEngine.cs` | 不变 | 串行页完全保留 |
| `Models/TestModels.cs` | 小改：`GanttSegment` 增 `StationName` 字段（工位视图用） | 时间轴结构复用 |
| `ViewModels/ParallelViewModel.cs` | 改造：加队列/工位视图数据、策略切换命令 | 回放时钟逻辑不动 |
| `Views/MainWindow.xaml` | 并行页加"工位视图"与"就绪队列"面板 | 串行页不动 |
| `Views/Converters.cs` / `Styles.xaml` | 新增工位视图样式 | — |
| `Views/MainWindow.xaml.cs` | 自测扩展：验证 FIFO/公平策略、无饥饿、判定一致 | — |

**兼容性承诺**：`ParallelViewModel` 暴露给界面的既有属性（`Rows`、`PlayheadMs`、`Devices`、`Speedup`、`ReplayReady` 等）保持名称不变，避免 UI 大面积返工。

---

## 7. UI 变化

并行页新增两个面板（串行页零改动）：

### 7.1 工位视图（Station View）

每个设备工位一行，显示：

```
示波器 (×1)   ████████░░░░  [M01 T2-L2]  忙 73%
光谱仪 OSA    ███░░░░░░░░░  [M03 T5-L0]  忙 31%
误码仪 BERT   █████░░░░░░░  [M02 R1]     忙 48%
本地工位 ×8   ████████      [8 路并发]    忙 92%
```

直接呈现"同刻不同模块在不同工位"——这是 L2 甘特图讲不清、L3 能讲清的部分。

### 7.2 就绪队列面板

显示当前 `ReadyQueue` 中的任务（模块号 + 项 Id + 等待时长 + 所需工位），并按选中的派发策略高亮"下一个将被派发"的任务。可切换策略观察顺序变化。

### 7.3 甘特图增强

- 保留"每模块一行"视图与回放；
- 段 ToolTip 增加工位名与排队时长；
- 可切换到"每工位一行"视图（同一时间轴，行维度不同）。

---

## 8. 实施步骤

| 阶段 | 内容 | 交付物 | 验证点 |
|---|---|---|---|
| P1 | `TestJob` / `ModuleJob` / `JobFactory` 数据结构 | 模型层 | 单模块拆出 23 个任务，阶段顺序正确 |
| P2 | `StationWorker`（Channel + Concurrency） | 调度层 | 独占工位串行、本地工位并行；等价性测试 |
| P3 | `TestScheduler` 主循环 + `FifoPolicy` | 调度层 | 2 模块跑通，判定与 L2 一致 |
| P4 | `BottleneckAwarePolicy` / `FairnessPolicy` | 策略层 | 可切换，无饥饿，顺序可复现 |
| P5 | UI 工位视图 / 队列面板 / 甘特切换 | 界面层 | 可视化正确，回放仍可用 |
| P6 | 自测扩展与回归 | 测试 | 全量验证（见 §9） |
| P7 | 旧引擎标记 `[Obsolete]`，串行页保持 | 收尾 | 编译 0 错误 0 警告 |

> 建议每阶段单独提交，P3 结束时先做一次判定一致性回归，避免错误累积。

---

## 9. 验证标准

自测模式（`--selftest`）扩展为同时跑串行基线、L2 对照、L3 新引擎：

| 校验项 | 通过标准 |
|---|---|
| **判定一致性** | 同一批模块在 L2 / L3 下每项 `Status`、`DisplayValue` 完全相同（46/46 PASS） |
| **无饥饿** | 各模块完成时刻的最大差值 < 单模块总时长的 40% |
| **确定性** | 同一策略连跑两次，派发序列（Job 的 StartedAt 排序）完全一致 |
| **互斥正确性** | 示波器工位上任意两执行段的时间区间无重叠 |
| **不提速承诺** | L3 总时长 ≥ 理论下限 57.6 s（8 模块），且不显著劣于 L2（差距 < 10%） |
| **甘特完整性** | 执行段与排队段数量与任务数匹配，所有段宽度非零 |
| **回放可用** | 播放头可推进、可拖动、可变速，段裁剪同步 |
| **线程安全** | 日志中无 `CollectionView` / `并行测试异常` 字样 |

---

## 10. 风险与取舍

| 风险 | 应对 |
|---|---|
| **复杂度上升** | 新增 4 个类 + 3 个策略；用 P1–P7 分步落地，P3 即回归 |
| **不提速（必须明说）** | 本方案不追求节拍下降；若目标是提速，应改示波器测量参数（见 §11） |
| **调度器死锁** | 模块 job 一次只暴露一项，无环依赖；自测加"超时未完成"哨兵 |
| **UI 线程约束** | 延续 L2 做法：不用 `Task.Run`，全 `await` 协作式；所有集合更新在 UI 线程 |
| **Channel 完成信号遗漏** | 用 `TaskCompletionSource` 池记录每个在途 job，调度器 `WhenAny` 监听 |
| **与 L2 行为差异** | 保留旧引擎一个版本做 A/B 对照，确认无回归后再移除 |

---

## 11. 明确不在 L3 范围内

以下是 L4 或硬件层内容，本设计不实现：

- **算法级全局编排**（FlexOTO 式的测试算法解析与时序优化）；
- **矩阵光开关硬件路由**（32×8 光路切换、插损一致性补偿）；
- **跨进程 / 跨机 server-client 部署**（仅在 `IDispatchPolicy` / `StationWorker` 接口上预留扩展点）；
- **TDECQ / PAM4 合规测量、校准追溯**（计量层，与调度架构解耦）；
- **缩短示波器测量时间**——那是参数优化，不是本设计目标。若要提速，单独做"7.2 s → 4 s 平均次数优化"，收益远大于本次重构。

---

## 12. 从 L3 到 L4 的演进路径（备查）

1. **策略升级**：`IDispatchPolicy` 的输入加入"测量算法 DAG"，实现按时序依赖的全局优化 → 对标 FlexOTO；
2. **工位外置**：`StationWorker` 改为通过 gRPC 连接远端设备服务 → 对标 EXFO server-client；
3. **硬件路由**：新增 `OpticalSwitchStation`，派发时附带光路端口映射 → 对标矩阵光开关产线；
4. **计量层**：任务记录校准有效期、通道插损，判定前自动补偿 → 量产合规。

L3 的接口设计已为以上四点预留扩展点，届时无需重写调度内核。

---

## 13. 结论

L3 是一次**可控性重构**，不是性能重构。它把 L2 里"由线程调度隐式决定"的执行顺序，变成"由中心队列 + 显式策略决定"，从而得到确定性、公平性、可观测性和未来可扩展性。代价是约 4 个新类、3 个策略与一轮 UI 改造；收益是调度逻辑从此可读、可改、可审计。

在"示波器一台"的硬约束下，节拍下限不会因本次升级而下降——这一点必须作为共识写入验收标准，避免对 L3 产生错误预期。
