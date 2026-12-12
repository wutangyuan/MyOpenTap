using System.Collections.Concurrent;
using System.Diagnostics;
using OpticalTestWpf.Devices;
using OpticalTestWpf.Models;

namespace OpticalTestWpf.Services;

/// <summary>
/// 并行测试引擎（方案 B：阶段流水线 + 资源池调度）。
///
/// 关键设计：
///  - 勾选的每个模块各跑一个并发 Task，按配方 4 阶段顺序推进；
///  - 全局独占设备（示波器/OSA/BERT）各一把 SemaphoreSlim(1,1) 单例锁，
///    同一时刻只服务一个模块 —— 示波器只有一台，是天然瓶颈；
///  - 工位独立资源（电源/功率计/I2C）不加锁，可真正并行；
///  - 每个测试项记录"排队等待段 + 执行段"的真实墙钟时间轴，供甘特图实时推进与结束后回放；
///  - 测量与判定复用 MeasurementExecutor，与串行引擎结果口径完全一致。
/// 不直接引用任何 UI 元素。
/// </summary>
public sealed class ParallelTestEngine
{
    public const int ModuleCount = 8;

    private readonly IDeviceSet _devices;
    private readonly Dictionary<InstrumentKind, SemaphoreSlim> _resourceLocks = new();
    private Stopwatch? _clock;

    public ParallelTestEngine(IDeviceSet devices)
    {
        _devices = devices;
        Modules = BuildModules();
        Items = BuildRecipe();
        // 独占资源：单例许可（示波器公用一台）
        foreach (var kind in new[] { InstrumentKind.Oscilloscope, InstrumentKind.Osa, InstrumentKind.Bert })
            _resourceLocks[kind] = new SemaphoreSlim(1, 1);
    }

    public IReadOnlyList<ModuleSlot> Modules { get; }
    public IReadOnlyList<TestItem> Items { get; }
    public IReadOnlyList<TestPhase> Phases { get; } = BuildPhases();

    /// <summary>甘特图行集合（只含勾选模块），引擎在 Run 开始时构建</summary>
    public ConcurrentBag<GanttRow> Rows { get; private set; } = new();
    /// <summary>各独占设备忙时累计（ms），用于利用率统计</summary>
    public ConcurrentDictionary<InstrumentKind, long> BusyByInstrument { get; } = new();

    public event Action<GanttRow>? RowAdded;
    public event Action<GanttSegment>? SegmentAdded;
    public event Action<GanttSegment>? SegmentFinished;
    public event Action<ModuleSlot>? ModuleStarted;
    public event Action<ModuleSlot>? ModuleFinished;
    public event Action<TestItem>? ItemStarted;
    public event Action<TestItem>? ItemFinished;
    public event Action<RunLog>? Log;
    public event Action<ParallelRunSummary>? Completed;

    private void Emit(LogLevel level, string text) => Log?.Invoke(new RunLog(DateTime.Now, level, text));
    private double NowMs => _clock?.Elapsed.TotalMilliseconds ?? 0;

    private static List<ModuleSlot> BuildModules()
        => Enumerable.Range(1, ModuleCount).Select(i => new ModuleSlot { Index = i }).ToList();

    private static List<TestItem> BuildRecipe()
    {
        var list = new List<TestItem>();
        for (int mod = 1; mod <= ModuleCount; mod++)
        {
            list.Add(NewItem(mod, "D1", "EEPROM 读取 / 厂商 ID", "初始化", InstrumentKind.I2c, null, null, "可识别且校验通过", 300));
            list.Add(NewItem(mod, "D2", "供电电压", "初始化", InstrumentKind.PowerSupply, 3.135, 3.465, "3.3V ±5%", 200, "V"));

            for (int lane = 0; lane < 4; lane++)
            {
                list.Add(NewItem(mod, $"T1-L{lane}", $"平均光功率 L{lane}", "TX", InstrumentKind.PowerMeter, -1.0, 4.0, "-1.0 ~ +4.0 dBm", 250, "dBm"));
                list.Add(NewItem(mod, $"T2-L{lane}", $"消光比 ER L{lane}", "TX", InstrumentKind.Oscilloscope, 8.0, null, "≥ 8 dB", 900, "dB"));
                list.Add(NewItem(mod, $"T3-L{lane}", $"OMA L{lane}", "TX", InstrumentKind.Oscilloscope, 0.1, 4.5, "0.1 ~ 4.5 dBm", 900, "dBm"));
                list.Add(NewItem(mod, $"T5-L{lane}", $"中心波长 L{lane}", "TX", InstrumentKind.Osa, null, null, "LAN-WDM ±0.5nm", 700, "nm"));
            }

            list.Add(NewItem(mod, "R1", "接收灵敏度（BER 扫描）", "RX", InstrumentKind.Bert, null, -21.4, "OMA ≤ -21.4 dBm @ BER 5E-5", 3000, "dBm"));
            list.Add(NewItem(mod, "R3", "接收过载", "RX", InstrumentKind.Bert, -4.5, null, "≥ -4.5 dBm 无误码", 2000, "dBm"));
            list.Add(NewItem(mod, "R4", "LOS 告警", "RX", InstrumentKind.Bert, null, null, "Assert ≤100ms，迟滞正常", 800));

            list.Add(NewItem(mod, "D3", "DDM 温度读数", "DDM", InstrumentKind.I2c, -40, 85, "-40 ~ 85℃", 200, "℃"));
            list.Add(NewItem(mod, "D4", "DDM 电压读数", "DDM", InstrumentKind.I2c, 3.135, 3.465, "3.3V ±5%", 200, "V"));
        }
        return list;
    }

    private static TestItem NewItem(int mod, string id, string name, string category, InstrumentKind instrument,
        double? lower, double? upper, string criterion, int nominalMs, string unit = "")
        => new()
        {
            ModuleIndex = mod, Id = id, Name = name, Category = category,
            Instrument = instrument, Lower = lower, Upper = upper,
            Criterion = criterion, NominalMs = nominalMs, Unit = unit
        };

    private static List<TestPhase> BuildPhases() => new()
    {
        new TestPhase { Index = 1, Name = "初始化", Detail = "上电 · EEPROM · 供电" },
        new TestPhase { Index = 2, Name = "TX 光学测试", Detail = "功率 / ER / OMA / 波长 ×4 lane" },
        new TestPhase { Index = 3, Name = "RX 接收测试", Detail = "灵敏度扫描 / 过载 / LOS" },
        new TestPhase { Index = 4, Name = "DDM 与终判", Detail = "数字诊断 · 汇总判定" },
    };

    /// <summary>执行并行测试。serialBaselineMs 为同批模块串行基线，用于算加速比。</summary>
    public async Task RunAsync(IReadOnlyList<int> selectedModules, long serialBaselineMs, CancellationToken ct = default)
    {
        if (selectedModules.Count == 0)
        {
            Emit(LogLevel.Warn, "未勾选任何模块，测试未启动");
            Completed?.Invoke(new ParallelRunSummary(false, 0, serialBaselineMs, 1, 0, 0, 0));
            return;
        }

        Reset(selectedModules);
        _clock = Stopwatch.StartNew();
        var names = string.Join("、", selectedModules.Select(m => $"M{m:D2}"));
        Emit(LogLevel.Info, $"=== 并行测试开始 · {selectedModules.Count} 模块同时推进（{names}）===");
        Emit(LogLevel.Info, "资源池：示波器 ×1（共享独占）／OSA ×1／BERT ×1；电源·功率计·I2C 工位独立");

        try
        {
            await _devices.OpenAllAsync(ct);
            Emit(LogLevel.Info, "所有仪器已连接并打开");

            // 每个模块一个并发任务；单项异常在模块内捕获，不拖垮其他模块。
            // 关键：设备调用全是 async IO（Task.Delay / SemaphoreSlim.WaitAsync），
            // 不占用线程即可并发。绝不能用 Task.Run 丢到后台线程——甘特图绑定的
            // ObservableCollection（GanttRow.Segments / Rows）只能从 UI 线程修改，
            // 后台线程 Add 会触发 "CollectionView 不支持从非 UI 线程更改" 异常。
            // 在调用方 UI 同步上下文直接启动多个任务，await 时各自让出控制权，
            // 形成协作式流水线并发，既真并行又全部回调在 UI 线程。
            var tasks = selectedModules.Select(mod => RunModuleAsync(mod, ct)).ToArray();
            await Task.WhenAll(tasks);

            _clock.Stop();
            var totalMs = (long)_clock.Elapsed.TotalMilliseconds;
            var selectedSet = selectedModules.ToHashSet();
            var selectedItems = Items.Where(i => selectedSet.Contains(i.ModuleIndex)).ToList();
            bool allPass = selectedItems.All(i => i.Status == TestStatus.Pass);
            int failed = selectedItems.Count(i => i.Status is TestStatus.Fail or TestStatus.Error);
            double speedup = totalMs <= 0 ? 0 : serialBaselineMs * 1.0 / totalMs;

            Emit(allPass ? LogLevel.Pass : LogLevel.Fail,
                allPass
                    ? $"=== 全部并行测试通过 · 总耗时 {totalMs} ms · 加速比 {speedup:F2}× ==="
                    : $"=== 并行测试未通过 · {failed} 项失败 · 总耗时 {totalMs} ms ===");

            Completed?.Invoke(new ParallelRunSummary(
                allPass, totalMs, serialBaselineMs, speedup,
                selectedModules.Count, selectedItems.Count - failed, failed));
        }
        catch (OperationCanceledException)
        {
            Emit(LogLevel.Warn, "并行测试被用户中止");
            Completed?.Invoke(new ParallelRunSummary(false, (long)NowMs, serialBaselineMs, 1, selectedModules.Count, 0, 0));
        }
        catch (Exception ex)
        {
            Emit(LogLevel.Fail, $"并行测试异常：{ex.Message}");
            Completed?.Invoke(new ParallelRunSummary(false, (long)NowMs, serialBaselineMs, 1, selectedModules.Count, 0, 0));
        }
        finally
        {
            await _devices.CloseAllAsync();
            Emit(LogLevel.Info, "所有仪器已关闭");
        }
    }

    private async Task RunModuleAsync(int mod, CancellationToken ct)
    {
        var slot = Modules.First(m => m.Index == mod);
        var row = new GanttRow { ModuleIndex = mod, State = ModuleState.Running };
        Rows.Add(row);
        RowAdded?.Invoke(row);

        slot.State = ModuleState.Running;
        slot.PassCount = 0; slot.FailCount = 0; slot.ElapsedMs = 0;
        ModuleStarted?.Invoke(slot);

        var sw = Stopwatch.StartNew();
        Emit(LogLevel.Info, $"[{slot.Name}] 开始（与其他模块并行推进）");

        var modItems = Items.Where(i => i.ModuleIndex == mod).ToList();
        string[] ids(string cat) => modItems.Where(i => i.Category == cat).Select(i => i.Id).ToArray();

        await RunPhaseAsync(row, mod, ids("初始化"), ct);
        await RunPhaseAsync(row, mod, ids("TX"), ct);
        await RunPhaseAsync(row, mod, ids("RX"), ct);
        await RunPhaseAsync(row, mod, ids("DDM"), ct);

        sw.Stop();
        slot.ElapsedMs = sw.ElapsedMilliseconds;
        slot.PassCount = modItems.Count(i => i.Status == TestStatus.Pass);
        slot.FailCount = modItems.Count(i => i.Status is TestStatus.Fail or TestStatus.Error);
        slot.State = slot.FailCount == 0 ? ModuleState.Pass : ModuleState.Fail;
        row.State = slot.State;
        row.ElapsedMs = slot.ElapsedMs;
        row.PassCount = slot.PassCount;
        row.FailCount = slot.FailCount;
        ModuleFinished?.Invoke(slot);
        Emit(slot.State == ModuleState.Pass ? LogLevel.Pass : LogLevel.Fail,
            $"[{slot.Name}] {slot.State} · {slot.PassCount}/{modItems.Count} 项通过 · 单模块跨度 {slot.ElapsedMs} ms");
    }

    private async Task RunPhaseAsync(GanttRow row, int mod, string[] itemIds, CancellationToken ct)
    {
        foreach (var id in itemIds)
        {
            ct.ThrowIfCancellationRequested();
            var item = Items.First(x => x.ModuleIndex == mod && x.Id == id);
            await ExecuteItemAsync(row, item, ct);
        }
    }

    /// <summary>
    /// 执行单项：先按仪器类别申请资源锁（记录排队段），测量与判定（记录执行段），最后释放锁。
    /// </summary>
    private async Task ExecuteItemAsync(GanttRow row, TestItem item, CancellationToken ct)
    {
        item.Status = TestStatus.Running;
        ItemStarted?.Invoke(item);

        var kind = MeasurementExecutor.InstrumentOf(item);
        bool shared = MeasurementExecutor.IsShared(kind);
        SemaphoreSlim? gate = shared ? _resourceLocks[kind] : null;

        GanttSegment? waitSeg = null;
        double tRequest = NowMs;

        // 1) 申请独占资源 —— 排队时间单独记录为一段
        if (gate is not null)
        {
            waitSeg = new GanttSegment
            {
                ModuleIndex = item.ModuleIndex, ItemId = item.Id, Name = item.Name,
                Category = item.Category, Instrument = kind, Resource = ResourceClass.Shared,
                Kind = SegmentKind.Wait, Status = TestStatus.Running,
                StartMs = tRequest, DurationMs = 0,
                Detail = "等待单例设备空闲"
            };
            row.Segments.Add(waitSeg);
            SegmentAdded?.Invoke(waitSeg);

            await gate.WaitAsync(ct);
            waitSeg.DurationMs = Math.Max(0, NowMs - tRequest);
            waitSeg.Status = TestStatus.Pass;
            SegmentFinished?.Invoke(waitSeg);
        }

        // 2) 执行测量（记录执行段）
        var execSeg = new GanttSegment
        {
            ModuleIndex = item.ModuleIndex, ItemId = item.Id, Name = item.Name,
            Category = item.Category, Instrument = kind,
            Resource = shared ? ResourceClass.Shared : ResourceClass.Local,
            Kind = SegmentKind.Execute, Status = TestStatus.Running,
            StartMs = NowMs, DurationMs = 0, Detail = ""
        };
        row.Segments.Add(execSeg);
        SegmentAdded?.Invoke(execSeg);

        try
        {
            double? value = await MeasurementExecutor.MeasureAsync(_devices, item, ct);
            item.Measured = value;

            if (value is null)
            {
                item.Status = TestStatus.Pass;
                item.DisplayValue = "OK";
            }
            else
            {
                bool pass = (item.Lower is null || value >= item.Lower) &&
                            (item.Upper is null || value <= item.Upper);
                item.Status = pass ? TestStatus.Pass : TestStatus.Fail;
                item.DisplayValue = $"{value:F2} {item.Unit}".Trim();
            }
            item.Message = item.Status == TestStatus.Pass ? "符合规格" : "超出规格";
            execSeg.Detail = $"{item.DisplayValue} · {item.Message}" + (shared ? " · 持有独占锁" : " · 工位独立");
        }
        catch (Exception ex)
        {
            item.Status = TestStatus.Error;
            item.Message = ex.Message;
            item.DisplayValue = "ERROR";
            execSeg.Detail = $"异常：{ex.Message}";
        }
        finally
        {
            execSeg.DurationMs = Math.Max(0, NowMs - execSeg.StartMs);
            execSeg.Status = item.Status;
            SegmentFinished?.Invoke(execSeg);
            if (shared)
                BusyByInstrument.AddOrUpdate(kind, (long)execSeg.DurationMs, (_, old) => old + (long)execSeg.DurationMs);
            gate?.Release();
        }

        ItemFinished?.Invoke(item);
        Emit(item.Status == TestStatus.Pass ? LogLevel.Pass : LogLevel.Fail,
            $"  M{item.ModuleIndex:D2} {item.Id} {item.Name}: {item.DisplayValue} [{item.Status}] ({execSeg.DurationMs:F0}ms)");
    }

    /// <summary>按仪器汇总独占设备忙时（供利用率面板）</summary>
    public IReadOnlyList<DeviceUsage> BuildDeviceUsages(double totalMs)
    {
        var result = new List<DeviceUsage>();
        foreach (var kind in new[] { InstrumentKind.Oscilloscope, InstrumentKind.Osa, InstrumentKind.Bert })
        {
            var busy = BusyByInstrument.TryGetValue(kind, out var v) ? v : 0;
            result.Add(new DeviceUsage
            {
                Name = kind switch
                {
                    InstrumentKind.Oscilloscope => "示波器（×1 共享）",
                    InstrumentKind.Osa => "光谱仪 OSA（×1）",
                    InstrumentKind.Bert => "误码仪 BERT（×1）",
                    _ => kind.ToString()
                },
                Instrument = kind,
                BusyMs = busy,
                SpanMs = totalMs,
                IsBottleneck = kind == InstrumentKind.Oscilloscope
            });
        }
        return result;
    }

    private void Reset(IReadOnlyList<int> selectedModules)
    {
        var set = selectedModules.ToHashSet();
        foreach (var item in Items)
        {
            if (!set.Contains(item.ModuleIndex)) continue;
            item.Status = TestStatus.Pending;
            item.Measured = null;
            item.DisplayValue = "—";
            item.Message = "";
            item.ElapsedMs = 0;
        }
        foreach (var module in Modules)
        {
            if (!set.Contains(module.Index)) continue;
            module.State = ModuleState.Selected;
            module.PassCount = 0; module.FailCount = 0; module.ElapsedMs = 0;
        }
        Rows = new ConcurrentBag<GanttRow>();
        BusyByInstrument.Clear();
    }
}
