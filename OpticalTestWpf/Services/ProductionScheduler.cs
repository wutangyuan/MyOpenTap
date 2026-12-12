using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading.Channels;
using OpticalTestWpf.Devices;
using OpticalTestWpf.Models;

namespace OpticalTestWpf.Services;

/// <summary>
/// 产线级排程引擎（L3：中心队列 + 矩阵光开关动态路由 + 工位独立资源）。
///
/// 四大机制：
///  1) 软件排程共享仪表：8 台 DCA 端口放进 Channel 空闲池；工位的示波器测量任务
///     进入中心队列，从池中取空闲端口，取不到就排队等待——由软件决定谁用哪台仪表。
///  2) 矩阵光开关 32×8：拿到端口后经 IMatrixSwitch.ConnectAsync(工位, 端口) 建立光路，
///     测量完 DisconnectAsync 释放；开关内部严格校验一一对应，杜绝串光。
///  3) 动态路由闲置仪表：端口用完即归还空闲池，下一个排队任务立刻复用——
///     哪台闲就用哪台，无需固定绑定，示波器池自动负载均衡。
///  4) 独立供电/夹具：每个工位的电源、夹具、功率计、I2C 都是专属资源，
///     初始化/DDM 阶段直接并行执行，不进入共享队列、不加锁。
///
/// 所有 IO 均为 async（Task.Delay / Channel / Semaphore），在调用方 UI 同步上下文
/// 以 await 协作式交错推进，任务回调自然回到 UI 线程，不使用 Task.Run。
/// </summary>
public sealed class ProductionScheduler
{
    private readonly IProductionDeviceSet _devices;
    private Stopwatch? _clock;

    public ProductionScheduler(IProductionDeviceSet devices)
    {
        _devices = devices;
        Stations = BuildStations(devices.StationCount);
        Dcas = BuildDcas(devices);
    }

    public IReadOnlyList<StationSlot> Stations { get; }
    public IReadOnlyList<DcaSlot> Dcas { get; }

    /// <summary>工位甘特行（只含勾选工位）</summary>
    public ConcurrentBag<StationGanttRow> Rows { get; private set; } = new();
    /// <summary>当前光路连接快照</summary>
    public ConcurrentDictionary<int, MatrixLink> ActiveLinks { get; } = new(); // key=dca port

    public event Action<StationGanttRow>? RowAdded;
    public event Action<RouteRecord>? RouteAdded;
    public event Action<RouteRecord>? RouteFinished;
    public event Action<StationSlot>? StationChanged;
    public event Action<RunLog>? Log;
    public event Action<ProductionRunSummary>? Completed;

    private void Emit(LogLevel level, string text) => Log?.Invoke(new RunLog(DateTime.Now, level, text));
    private double NowMs => _clock?.Elapsed.TotalMilliseconds ?? 0;

    private static List<StationSlot> BuildStations(int count)
        => Enumerable.Range(1, count).Select(i => new StationSlot { Index = i }).ToList();

    private static List<DcaSlot> BuildDcas(IProductionDeviceSet devices)
        => Enumerable.Range(0, devices.DcaCount).Select(i => new DcaSlot
        {
            Index = i,
            DeviceId = devices.Dcas[i].Id
        }).ToList();

    /// <summary>运行产线排程。serialBaselineMs 为同批工位串行基线，用于加速比。</summary>
    public async Task RunAsync(IReadOnlyList<int> selectedStations, long serialBaselineMs, CancellationToken ct = default)
    {
        if (selectedStations.Count == 0)
        {
            Emit(LogLevel.Warn, "未勾选任何工位，排程未启动");
            Completed?.Invoke(new ProductionRunSummary(false, 0, serialBaselineMs, 1, 0, 0, 0, 0, 0, 0, 0));
            return;
        }

        Reset(selectedStations);
        _clock = Stopwatch.StartNew();

        // 8 台 DCA 端口空闲池：Channel 自动实现 FIFO 排队 + 异步等待，无需锁
        var freePorts = Channel.CreateBounded<int>(new BoundedChannelOptions(_devices.DcaCount)
        {
            SingleReader = false, SingleWriter = false
        });
        for (int p = 0; p < _devices.DcaCount; p++)
            freePorts.Writer.TryWrite(p);

        Emit(LogLevel.Info, $"=== 产线排程开始 · {selectedStations.Count} 工位 · 矩阵 {_devices.StationCount}×{_devices.DcaCount} · {_devices.DcaCount} 台 DCA 共享 ===");
        Emit(LogLevel.Info, "资源策略：DCA 经矩阵开关动态路由（空闲即分配）；电源/夹具/功率计/I2C 工位独立并行");

        try
        {
            await _devices.OpenAllAsync(ct);
            Emit(LogLevel.Info, "矩阵开关 + 8 台 DCA + 32 套工位资源已就绪");

            // 每个工位一个异步任务，协作式并发；单项异常在工位内捕获不拖垮其他工位。
            var tasks = selectedStations.Select(st => RunStationAsync(st, freePorts, ct)).ToArray();
            await Task.WhenAll(tasks);

            _clock.Stop();
            long totalMs = (long)_clock.Elapsed.TotalMilliseconds;
            var set = selectedStations.ToHashSet();
            var slots = Stations.Where(s => set.Contains(s.Index)).ToList();
            bool allPass = slots.All(s => s.FailCount == 0);
            int pass = slots.Sum(s => s.PassCount);
            int fail = slots.Sum(s => s.FailCount);
            double speedup = totalMs <= 0 ? 0 : serialBaselineMs * 1.0 / totalMs;

            foreach (var d in Dcas) d.SpanMs = Math.Max(1, totalMs);
            var avgUtil = Dcas.Average(d => d.UtilizationPct);
            int routes = Dcas.Sum(d => d.JobCount);
            int switches = ((SimMatrixSwitch)_devices.Switch).SwitchCount;
            double avgWait = slots.Count > 0 ? slots.Average(s => s.WaitMs) : 0;

            Emit(allPass ? LogLevel.Pass : LogLevel.Fail,
                allPass
                    ? $"=== 排程完成 · {pass} 项通过 · 总耗时 {totalMs} ms · 加速比 {speedup:F2}× · 路由 {routes} 次 · 开关切换 {switches} 次 ==="
                    : $"=== 排程完成 · {fail} 项失败 · 总耗时 {totalMs} ms ===");

            Completed?.Invoke(new ProductionRunSummary(
                allPass, totalMs, serialBaselineMs, speedup, selectedStations.Count,
                pass, fail, routes, switches, avgUtil, avgWait));
        }
        catch (OperationCanceledException)
        {
            Emit(LogLevel.Warn, "产线排程被用户中止");
            Completed?.Invoke(new ProductionRunSummary(false, (long)NowMs, serialBaselineMs, 1,
                selectedStations.Count, 0, 0, 0, 0, 0, 0));
        }
        catch (Exception ex)
        {
            Emit(LogLevel.Fail, $"产线排程异常：{ex.Message}");
            Completed?.Invoke(new ProductionRunSummary(false, (long)NowMs, serialBaselineMs, 1,
                selectedStations.Count, 0, 0, 0, 0, 0, 0));
        }
        finally
        {
            ActiveLinks.Clear();
            await _devices.CloseAllAsync();
            Emit(LogLevel.Info, "所有光路断开，设备已关闭");
        }
    }

    /// <summary>单个工位：独立资源阶段直接并行；共享 DCA 阶段经中心队列动态路由。</summary>
    private async Task RunStationAsync(int st, Channel<int> freePorts, CancellationToken ct)
    {
        var slot = Stations.First(s => s.Index == st);
        var rig = _devices.Rigs[st - 1];
        var row = new StationGanttRow { Station = st };
        Rows.Add(row);
        RowAdded?.Invoke(row);

        slot.State = StationState.Running;
        slot.PassCount = 0; slot.FailCount = 0; slot.ElapsedMs = 0; slot.WaitMs = 0;
        StationChanged?.Invoke(slot);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        Emit(LogLevel.Info, $"[S{st:D2}] 开始（夹具/供电/功率计/I2C 工位独立并行）");

        try
        {
            // ---------- 阶段 1：工位独立资源，无需共享、无需排队 ----------
            await rig.Fixture.ClampAsync(ct);
            await rig.Power.SetVoltageAsync(3.3, ct);
            await rig.Power.ReadCurrentAsync(ct);
            var eeprom = await rig.I2c.ReadEepromAsync(0, 16, ct);
            CheckAndRecord(row, slot, st, "D1", "EEPROM 识别", InstrumentKind.I2c,
                eeprom.Length >= 16 ? null : 0, null, null, ct, shared: false);

            var ddm = await rig.I2c.ReadDdmAsync(ct);
            CheckAndRecord(row, slot, st, "D2", "供电电压", InstrumentKind.PowerSupply,
                ddm.VoltageV, 3.135, 3.465, ct, shared: false);
            await rig.PowerMeter.MeasurePowerDbmAsync(0, ct);

            // ---------- 阶段 2：TX 光学测量，需共享 DCA → 中心队列 + 动态路由 ----------
            for (int lane = 0; lane < 4; lane++)
            {
                // 每 lane 两项：ER、OMA，都走示波器
                foreach (var (id, name, pick) in new[]
                {
                    ($"T2-L{lane}", $"消光比 ER L{lane}", (Func<EyeResult, double>)(e => e.ExtinctionRatioDb)),
                    ($"T3-L{lane}", $"OMA L{lane}", (Func<EyeResult, double>)(e => e.OmaDbm))
                })
                {
                    double lower = id.StartsWith("T2") ? 8.0 : 0.1;
                    double? upper = id.StartsWith("T3") ? 4.5 : (double?)null;
                    await MeasureViaDcaAsync(row, slot, st, id, name, lane,
                        pick, lower, upper, freePorts, ct);
                }
            }

            // ---------- 阶段 3：DDM 终判 + 松开夹具（工位独立） ----------
            var ddm2 = await rig.I2c.ReadDdmAsync(ct);
            CheckAndRecord(row, slot, st, "D3", "DDM 温度", InstrumentKind.I2c,
                ddm2.TemperatureC, -40, 85, ct, shared: false);
            CheckAndRecord(row, slot, st, "D4", "DDM 电压", InstrumentKind.I2c,
                ddm2.VoltageV, 3.135, 3.465, ct, shared: false);
            await rig.Fixture.UnclampAsync(ct);

            sw.Stop();
            slot.ElapsedMs = sw.ElapsedMilliseconds;
            slot.State = slot.FailCount == 0 ? StationState.Pass : StationState.Fail;
            row.State = slot.State;
            StationChanged?.Invoke(slot);
            Emit(slot.FailCount == 0 ? LogLevel.Pass : LogLevel.Fail,
                $"[S{st:D2}] {slot.State} · {slot.PassCount} 项通过 · 排队 {slot.WaitMs} ms · 跨度 {slot.ElapsedMs} ms");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            slot.FailCount++;
            slot.State = StationState.Fail;
            Emit(LogLevel.Fail, $"[S{st:D2}] 异常：{ex.Message}");
        }
    }

    /// <summary>经中心队列申请一台空闲 DCA，动态路由后测量，最后释放回队列。</summary>
    private async Task MeasureViaDcaAsync(
        StationGanttRow row, StationSlot slot, int st, string id, string name, int lane,
        Func<EyeResult, double> pick, double? lower, double? upper,
        Channel<int> freePorts, CancellationToken ct)
    {
        slot.CurrentItem = id;
        slot.State = StationState.Running;

        // 排队段：从申请到获得空闲仪表
        double tRequest = NowMs;
        int port = await freePorts.Reader.ReadAsync(ct);   // 中心队列：空闲即分配，否则等待
        double queueMs = Math.Max(0, NowMs - tRequest);
        slot.WaitMs += (long)queueMs;

        var dca = Dcas[port];
        dca.ServingStation = st;
        dca.CurrentItem = id;
        slot.ServingDca = port;
        StationChanged?.Invoke(slot);

        var rec = new RouteRecord
        {
            Station = st, Dca = port, ItemId = id, ItemName = name,
            Instrument = InstrumentKind.Oscilloscope, StartMs = NowMs, QueueMs = queueMs
        };
        row.Segments.Add(rec);
        RouteAdded?.Invoke(rec);
        Emit(LogLevel.Info, $"  路由 S{st:D2} → DCA-{port:D2} [{id}] · 排队 {queueMs:F0} ms");

        try
        {
            // 矩阵开关建立光路：工位输入 → DCA 端口
            await _devices.Switch.ConnectAsync(st, port, ct);
            ActiveLinks[port] = new MatrixLink(st, port, id);

            var eye = await _devices.Dcas[port].MeasureEyeAsync(lane, ct);
            double value = pick(eye);
            bool pass = (lower is null || value >= lower) && (upper is null || value <= upper);

            if (pass) slot.PassCount++; else slot.FailCount++;
            rec.Status = pass ? TestStatus.Pass : TestStatus.Fail;
            Emit(pass ? LogLevel.Pass : LogLevel.Fail,
                $"  S{st:D2} {id} {name}: {value:F2} [{rec.Status}] @DCA-{port:D2}");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            slot.FailCount++;
            rec.Status = TestStatus.Error;
            Emit(LogLevel.Fail, $"  S{st:D2} {id} 异常：{ex.Message}");
        }
        finally
        {
            rec.DurationMs = Math.Max(0, NowMs - rec.StartMs);
            dca.BusyMs += (long)rec.DurationMs;
            dca.JobCount++;
            dca.ServingStation = null;
            dca.CurrentItem = "";
            slot.ServingDca = null;
            ActiveLinks.TryRemove(port, out _);
            await _devices.Switch.DisconnectAsync(port, CancellationToken.None);
            await freePorts.Writer.WriteAsync(port, CancellationToken.None); // 释放回空闲池
            RouteFinished?.Invoke(rec);
        }
    }

    /// <summary>工位独立资源的判定项：直接判定并记录时间轴（shared=false，不占 DCA）</summary>
    private void CheckAndRecord(StationGanttRow row, StationSlot slot, int st,
        string id, string name, InstrumentKind kind, double? value,
        double? lower, double? upper, CancellationToken ct, bool shared)
    {
        slot.CurrentItem = id;
        var rec = new RouteRecord
        {
            Station = st, Dca = -1, ItemId = id, ItemName = name, Instrument = kind,
            StartMs = NowMs
        };
        bool pass;
        if (value is null) { pass = true; rec.Status = TestStatus.Pass; }
        else
        {
            pass = (lower is null || value >= lower) && (upper is null || value <= upper);
            rec.Status = pass ? TestStatus.Pass : TestStatus.Fail;
        }
        if (pass) slot.PassCount++; else slot.FailCount++;
        rec.DurationMs = Math.Max(1, NowMs - rec.StartMs);
        row.Segments.Add(rec);
        RouteAdded?.Invoke(rec);
        RouteFinished?.Invoke(rec);
    }

    private void Reset(IReadOnlyList<int> selected)
    {
        var set = selected.ToHashSet();
        foreach (var s in Stations)
        {
            if (!set.Contains(s.Index)) continue;
            s.State = StationState.Selected;
            s.PassCount = 0; s.FailCount = 0; s.ElapsedMs = 0; s.WaitMs = 0;
            s.ServingDca = null; s.CurrentItem = "";
        }
        foreach (var d in Dcas) { d.BusyMs = 0; d.JobCount = 0; d.ServingStation = null; }
        Rows = new ConcurrentBag<StationGanttRow>();
        ActiveLinks.Clear();
    }
}
