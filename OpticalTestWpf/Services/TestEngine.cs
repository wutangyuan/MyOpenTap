using System.Diagnostics;
using OpticalTestWpf.Devices;
using OpticalTestWpf.Models;

namespace OpticalTestWpf.Services;

/// <summary>
/// 多模块串行测试引擎。
/// 默认构建 8 个模块槽位，每个模块一套完整配方（23 项），
/// 按界面勾选的模块依次串行执行；不直接引用任何 UI 元素。
/// </summary>
public sealed class TestEngine
{
    public const int ModuleCount = 8;

    private readonly IDeviceSet _devices;

    public TestEngine(IDeviceSet devices)
    {
        _devices = devices;
        Modules = BuildModules();
        Items = BuildRecipe();
        Phases = BuildPhases();
    }

    public IReadOnlyList<ModuleSlot> Modules { get; }
    /// <summary>全部模块的全部测试项（列表按勾选模块过滤后显示）</summary>
    public IReadOnlyList<TestItem> Items { get; }
    public IReadOnlyList<TestPhase> Phases { get; }

    public event Action<ModuleSlot>? ModuleStarted;
    public event Action<ModuleSlot>? ModuleFinished;
    public event Action<TestItem>? ItemStarted;
    public event Action<TestItem>? ItemFinished;
    public event Action<RunLog>? Log;
    public event Action<bool>? Completed;

    private void Emit(LogLevel level, string text) => Log?.Invoke(new RunLog(DateTime.Now, level, text));

    private static List<ModuleSlot> BuildModules()
        => Enumerable.Range(1, ModuleCount).Select(i => new ModuleSlot { Index = i }).ToList();

    /// <summary>按配方构建测试项：8 个模块 × 每模块 23 项</summary>
    private static List<TestItem> BuildRecipe()
    {
        var list = new List<TestItem>();

        for (int mod = 1; mod <= ModuleCount; mod++)
        {
            // 阶段 1：上电与识别
            list.Add(NewItem(mod, "D1", "EEPROM 读取 / 厂商 ID", "初始化", InstrumentKind.I2c, null, null, "可识别且校验通过", 300));
            list.Add(NewItem(mod, "D2", "供电电压", "初始化", InstrumentKind.PowerSupply, 3.135, 3.465, "3.3V ±5%", 200, "V"));

            // 阶段 2：TX 发射端（T1-T5，每条 lane 一次）
            for (int lane = 0; lane < 4; lane++)
            {
                list.Add(NewItem(mod, $"T1-L{lane}", $"平均光功率 L{lane}", "TX", InstrumentKind.PowerMeter, -1.0, 4.0, "-1.0 ~ +4.0 dBm", 250, "dBm"));
                list.Add(NewItem(mod, $"T2-L{lane}", $"消光比 ER L{lane}", "TX", InstrumentKind.Oscilloscope, 8.0, null, "≥ 8 dB", 900, "dB"));
                list.Add(NewItem(mod, $"T3-L{lane}", $"OMA L{lane}", "TX", InstrumentKind.Oscilloscope, 0.1, 4.5, "0.1 ~ 4.5 dBm", 900, "dBm"));
                list.Add(NewItem(mod, $"T5-L{lane}", $"中心波长 L{lane}", "TX", InstrumentKind.Osa, null, null, "LAN-WDM ±0.5nm", 700, "nm"));
            }

            // 阶段 3：RX 接收端
            list.Add(NewItem(mod, "R1", "接收灵敏度（BER 扫描）", "RX", InstrumentKind.Bert, null, -21.4, "OMA ≤ -21.4 dBm @ BER 5E-5", 3000, "dBm"));
            list.Add(NewItem(mod, "R3", "接收过载", "RX", InstrumentKind.Bert, -4.5, null, "≥ -4.5 dBm 无误码", 2000, "dBm"));
            list.Add(NewItem(mod, "R4", "LOS 告警", "RX", InstrumentKind.Bert, null, null, "Assert ≤100ms，迟滞正常", 800));

            // 阶段 4：DDM 与终判
            list.Add(NewItem(mod, "D3", "DDM 温度读数", "DDM", InstrumentKind.I2c, -40, 85, "-40 ~ 85℃", 200, "℃"));
            list.Add(NewItem(mod, "D4", "DDM 电压读数", "DDM", InstrumentKind.I2c, 3.135, 3.465, "3.3V ±5%", 200, "V"));
        }

        return list;
    }

    private static TestItem NewItem(int mod, string id, string name, string category, InstrumentKind instrument,
        double? lower, double? upper, string criterion, int nominalMs, string unit = "")
        => new()
        {
            ModuleIndex = mod,
            Id = id,
            Name = name,
            Category = category,
            Instrument = instrument,
            Lower = lower,
            Upper = upper,
            Criterion = criterion,
            NominalMs = nominalMs,
            Unit = unit
        };

    private static List<TestPhase> BuildPhases() => new()
    {
        new TestPhase { Index = 1, Name = "初始化", Detail = "上电 · EEPROM · 供电" },
        new TestPhase { Index = 2, Name = "TX 光学测试", Detail = "功率 / ER / OMA / 波长 ×4 lane" },
        new TestPhase { Index = 3, Name = "RX 接收测试", Detail = "灵敏度扫描 / 过载 / LOS" },
        new TestPhase { Index = 4, Name = "DDM 与终判", Detail = "数字诊断 · 汇总判定" },
    };

    /// <summary>执行选中模块的测试（异步，不阻塞 UI）</summary>
    public async Task RunAsync(IReadOnlyList<int> selectedModules, CancellationToken ct = default)
    {
        if (selectedModules.Count == 0)
        {
            Emit(LogLevel.Warn, "未勾选任何模块，测试未启动");
            Completed?.Invoke(false);
            return;
        }

        Reset(selectedModules);
        var overallSw = Stopwatch.StartNew();
        var names = string.Join("、", selectedModules.Select(m => $"M{m:D2}"));
        Emit(LogLevel.Info, $"=== 开始测试 · 选中 {selectedModules.Count} 个模块（{names}） ===");

        try
        {
            await _devices.OpenAllAsync(ct);
            Emit(LogLevel.Info, "所有仪器已连接并打开");

            foreach (var mod in selectedModules)
            {
                ct.ThrowIfCancellationRequested();
                await RunModuleAsync(mod, ct);
            }

            overallSw.Stop();
            var selectedSet = selectedModules.ToHashSet();
            var selectedItems = Items.Where(i => selectedSet.Contains(i.ModuleIndex)).ToList();
            bool allPass = selectedItems.All(i => i.Status == TestStatus.Pass);
            int failed = selectedItems.Count(i => i.Status is TestStatus.Fail or TestStatus.Error);
            Emit(allPass ? LogLevel.Pass : LogLevel.Fail,
                allPass ? $"=== 全部模块测试通过 · 总耗时 {overallSw.ElapsedMilliseconds} ms ==="
                        : $"=== 测试未通过 · {failed} 项失败 · 总耗时 {overallSw.ElapsedMilliseconds} ms ===");
            Completed?.Invoke(allPass);
        }
        catch (OperationCanceledException)
        {
            Emit(LogLevel.Warn, "测试被用户中止");
            Completed?.Invoke(false);
        }
        catch (Exception ex)
        {
            Emit(LogLevel.Fail, $"测试异常：{ex.Message}");
            Completed?.Invoke(false);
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
        slot.State = ModuleState.Running;
        slot.PassCount = 0;
        slot.FailCount = 0;
        slot.ElapsedMs = 0;
        ModuleStarted?.Invoke(slot);

        var sw = Stopwatch.StartNew();
        Emit(LogLevel.Info, $"---------- {slot.Name}（{slot.Serial}）开始 ----------");

        // 每个模块内部复用同一套阶段显示，阶段状态逐模块重置
        ResetPhases();
        var modItems = Items.Where(i => i.ModuleIndex == mod).ToList();
        string[] ids(string cat) => modItems.Where(i => i.Category == cat).Select(i => i.Id).ToArray();

        await RunPhaseAsync(mod, 0, ids("初始化"), ct);
        await RunPhaseAsync(mod, 1, ids("TX"), ct);
        await RunPhaseAsync(mod, 2, ids("RX"), ct);
        await RunPhaseAsync(mod, 3, ids("DDM"), ct);

        sw.Stop();
        slot.ElapsedMs = sw.ElapsedMilliseconds;
        slot.PassCount = modItems.Count(i => i.Status == TestStatus.Pass);
        slot.FailCount = modItems.Count(i => i.Status is TestStatus.Fail or TestStatus.Error);
        slot.State = slot.FailCount == 0 ? ModuleState.Pass : ModuleState.Fail;
        ModuleFinished?.Invoke(slot);
        Emit(slot.State == ModuleState.Pass ? LogLevel.Pass : LogLevel.Fail,
            $"---------- {slot.Name} {slot.State} · {slot.PassCount}/{modItems.Count} 项通过 · {slot.ElapsedMs} ms ----------");
    }

    private async Task RunPhaseAsync(int mod, int phaseIndex, string[] itemIds, CancellationToken ct)
    {
        var phase = Phases[phaseIndex];
        phase.State = PhaseState.Running;
        var sw = Stopwatch.StartNew();
        Emit(LogLevel.Info, $"[M{mod:D2}] [{phase.Index}/{Phases.Count}] {phase.Name} 开始");

        foreach (var id in itemIds)
        {
            ct.ThrowIfCancellationRequested();
            var item = Items.First(x => x.ModuleIndex == mod && x.Id == id);
            await ExecuteItemAsync(item, ct);
        }

        sw.Stop();
        phase.ElapsedMs = sw.ElapsedMilliseconds;
        phase.State = PhaseState.Done;
        Emit(LogLevel.Info, $"[M{mod:D2}] [{phase.Index}/{Phases.Count}] {phase.Name} 完成 · {phase.ElapsedMs} ms");
    }

    private async Task ExecuteItemAsync(TestItem item, CancellationToken ct)
    {
        item.Status = TestStatus.Running;
        ItemStarted?.Invoke(item);
        var sw = Stopwatch.StartNew();

        try
        {
            double? value = await MeasureAsync(item, ct);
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
        }
        catch (Exception ex)
        {
            item.Status = TestStatus.Error;
            item.Message = ex.Message;
            item.DisplayValue = "ERROR";
        }

        sw.Stop();
        item.ElapsedMs = sw.ElapsedMilliseconds;
        ItemFinished?.Invoke(item);
        Emit(item.Status == TestStatus.Pass ? LogLevel.Pass : LogLevel.Fail,
            $"  M{item.ModuleIndex:D2} {item.Id} {item.Name}: {item.DisplayValue} [{item.Status}] ({item.ElapsedMs}ms)");
    }

    /// <summary>测量分派：委托给共享实现，与并行引擎口径完全一致。</summary>
    private Task<double?> MeasureAsync(TestItem item, CancellationToken ct)
        => MeasurementExecutor.MeasureAsync(_devices, item, ct);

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
            module.PassCount = 0;
            module.FailCount = 0;
            module.ElapsedMs = 0;
        }
        ResetPhases();
    }

    private void ResetPhases()
    {
        foreach (var phase in Phases)
        {
            phase.State = PhaseState.Pending;
            phase.ElapsedMs = 0;
        }
    }
}
