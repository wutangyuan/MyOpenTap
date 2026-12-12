# MyOpenTap

光模块自动化测试台的调度与验证项目。核心是一个 .NET 10 WPF 演示程序 `OpticalTestWpf`，用模拟仪器（接口签名与真实 SCPI/VISA 驱动一致）验证不同层级的测试调度策略：串行基线、任务并发、以及单机台多模块共享光路的分时排程。

## 快速开始

环境要求：Windows + .NET 10 SDK（项目为 `net10.0-windows`，启用 WPF）。

```bash
cd OpticalTestWpf
dotnet build
dotnet run                      # 启动交互窗口
dotnet run -- --selftest        # 无交互自测，串行 + 并行 + 单机台全流程验证
```

自测结果写入系统临时目录下的 `optical_selftest_result.txt`，包含判定、耗时、加速比、甘特几何、仪表互斥与端口合法性等字段。

## 三个页签

| 页签 | 引擎 | 说明 |
|---|---|---|
| 串行测试 | `TestEngine` | 基线：选中模块按序逐个跑完 23 项，完成后打印总耗时 |
| 并行测试 | `ParallelTestEngine` | 8 模块并发 + 单例示波器锁 + 流水线调度，甘特图可回放 |
| 单机台光路切换 | `BenchScheduler` | 4 模块分时共享 1 台 32×16 矩阵光开关与 5 台光路仪表 |

第三个页签对应真实机台场景：一台机柜内 4 个待测模块，共用矩阵光开关、光谱仪、采样示波器、CDR、可调衰减器、BERT，靠光路切换轮流测试。**32×16 是开关端口容量，不是工位数量**——每个模块占 8 个输入端口，5 台仪表各占一个输出端口。

排程要点：

- 5 台共享仪表各一个容量 1 的队列，测试项按需组合申请，固定顺序申请、逆序释放避免死锁；
- 占用仪表后经 `ConnectAsync(输入端口, 输出端口)` 建立光路，测完断开归还，开关双向映射严格校验杜绝串光；
- **CDR 会话**：一台 CDR 一次只恢复一路信号时钟，每模块锁时钟一次并保持光路，会话内 8 项眼图与灵敏度项仅借时钟；
- **阶段轮转错峰**：共享测试分「波长 / 眼图会话 / 过载」三组，按模块轮转起始组，让不同模块同时占用不同仪表；
- 模块独立资源（供电、夹具、功率计、I2C）不进光路队列，直接并行。

最终自测：4 模块全选，判定 PASS，总耗时 36.1 s，加速比 1.60×，平均排队 10.6 s，仪表均利用率 49%，同仪表零时间重叠。

## 目录结构

```
MyOpenTap/
├── README.md
├── SharedInstrumentDeferredExample.cs   # OpenTAP 插件示例（需引用 OpenTap.dll）
├── docs/                                # 设计与配方文档
│   ├── OpticalModule_Test_Recipe.md
│   ├── Parallel_Test_Strategy.md
│   └── L3_Upgrade_Design.md
└── OpticalTestWpf/
    ├── Devices/        # IDevices.cs 设备抽象 + SimulatedDevices.cs 模拟实现
    ├── Models/         # 测试项、甘特段、工位、光路路由模型
    ├── Services/       # 测试引擎、排程引擎、测量执行器、Benchmark
    ├── ViewModels/     # 三个页签的 ViewModel 与可回放时钟
    └── Views/          # MainWindow.xaml、样式与转换器
```

分层依赖：`IDeviceSet` / `IBenchDeviceSet` 定义设备接口，模拟实现与之同签名，替换实现即可接真机；引擎只依赖接口，通过事件把甘特段、路由记录、日志推给 ViewModel。

## 文档索引

| 文档 | 内容 |
|---|---|
| [测试配方](docs/OpticalModule_Test_Recipe.md) | QSFP28-ER4 成品测试的 23 项配方、限值口径与硬件配置 |
| [并行测试方案](docs/Parallel_Test_Strategy.md) | 行业调研、流水线并行设计与加速效果 |
| [L3 架构升级设计](docs/L3_Upgrade_Design.md) | 从 L2 任务并发 + 资源锁到 L3 中心队列 + 工位化调度的设计 |

## 说明

- `ProductionModels.cs` / `ProductionScheduler.cs` / `ProductionViewModel.cs` 是早期「32 工位 × 8 台 DCA」产线级方案的遗留代码，保留供参考但不再实例化；当前第三页签使用 `Bench*`。
- 根目录 `SharedInstrumentDeferredExample.cs` 是面向 OpenTAP 插件类库的独立示例，不属于 WPF 项目编译范围。
- 所有仪器均为模拟实现，用 `Task.Delay` 模拟 IO 延迟，不接硬件即可验证时序。
