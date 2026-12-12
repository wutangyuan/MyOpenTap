using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading.Channels;
using OpticalTestWpf.Devices;
using OpticalTestWpf.Models;

namespace OpticalTestWpf.Services;

/// <summary>
/// 单机台光路切换排程引擎：4 模块 + 32×16 矩阵开关 + 5 台共享仪表分时共享。
///
/// 核心机制：
///  1) 分时共享光路：示波器/光谱仪/CDR/衰减器/BERT 各是一个容量 1 的 Channel 队列。
///     模块要测某项时，先申请该项所需的全部仪表；被占用就排队等待，拿到才测，用完即归还。
///     由软件决定拓扑与时序——这就是"软件排程共享仪表"。
///  2) 32×16 矩阵开关：每个模块占 8 个输入端口（base..base+4 对应 5 台仪表），
///     每台仪表占一个输出端口。占用仪表后经 ConnectAsync(输入端口, 输出端口) 建光路，
///     测完 DisconnectAsync 断开。开关双向映射严格校验，杜绝两模块串到同一仪表。
///  3) 多仪表组合占用：眼图=示波器（借 CDR 恢复时钟），灵敏度=衰减器+BERT（借 CDR 时钟）。
///     按固定枚举顺序申请、逆序释放，杜绝死锁。
///  4) CDR 会话：一台 CDR 一次只恢复一路信号的时钟。模块进入眼图/BER 阶段前申请一个
///     「CDR 会话」，锁时钟一次并保持光路，会话内 8 个眼图项 + 灵敏度项仅借用该时钟，
///     会话结束才断开归还给下一模块。避免 36 个测试项反复抢同一台 CDR 把示波器段与
///     BERT/衰减器段串行耦合（旧模型加速比仅 1.21× 的根因）。
///  5) 阶段轮转错峰：共享光路测试分三组（波长/眼图会话/过载），按模块轮转起始组，
///     让不同模块同时占用不同仪表，避免同构同步争用把各仪表段串成一条长链。
///  4) 模块独立资源：供电/夹具/功率计/I2C 每模块专属，直接并行不进光路队列。
///
/// 所有 IO 均为 async，在调用方 UI 同步上下文以 await 协作式交错推进，不使用 Task.Run。
/// </summary>
public sealed class BenchScheduler
{
    private readonly IBenchDeviceSet _devices;
    private Stopwatch? _clock;
    /// <summary>5 台共享仪表各自的容量 1 队列（本次运行内有效）</summary>
    private Dictionary<BenchInstrument, Channel<bool>> _gates = new();

    public BenchScheduler(IBenchDeviceSet devices)
    {
        _devices = devices;
        Modules = BuildModules(devices.ModuleCount, devices.MatrixInputs);
        Instruments = BuildInstruments(devices);
    }

    public IReadOnlyList<BenchModuleSlot> Modules { get; }
    public IReadOnlyList<SharedInstrumentSlot> Instruments { get; }

    public ConcurrentBag<BenchGanttRow> Rows { get; private set; } = new();
    public ConcurrentDictionary<int, BenchMatrixCell> ActiveLinks { get; } = new(); // key = (input-1)*16+output

    public event Action<BenchGanttRow>? RowAdded;
    public event Action<OpticalRouteRecord>? RouteAdded;
    public event Action<OpticalRouteRecord>? RouteFinished;
    public event Action<RunLog>? Log;
    public event Action<BenchRunSummary>? Completed;

    private void Emit(LogLevel level, string text) => Log?.Invoke(new RunLog(DateTime.Now, level, text));
    private double NowMs => _clock?.Elapsed.TotalMilliseconds ?? 0;

    private static List<BenchModuleSlot> BuildModules(int count, int matrixInputs)
    {
        int perModule = matrixInputs / count;
        return Enumerable.Range(1, count).Select(i => new BenchModuleSlot
        {
            Index = i,
            InputPorts = $"IN{(i - 1) * perModule + 1:D2}–IN{i * perModule:D2}"
        }).ToList();
    }

    private static List<SharedInstrumentSlot> BuildInstruments(IBenchDeviceSet d)
    {
        (BenchInstrument kind, string name)[] defs =
        {
            (BenchInstrument.Scope, "采样示波器"),
            (BenchInstrument.Osa, "光谱仪 OSA"),
            (BenchInstrument.Cdr, "时钟恢复 CDR"),
            (BenchInstrument.Voa, "可调衰减器"),
            (BenchInstrument.Bert, "误码仪 BERT")
        };
        return defs.Select(x => new SharedInstrumentSlot
        {
            Instrument = x.kind, Name = x.name, OutputPort = d.InstrumentPorts[x.kind]
        }).ToList();
    }

    /// <summary>模块 m 的第 k 台仪表所用的矩阵输入端口（每台仪表在模块内有独立光口）</summary>
    private int InputPortFor(int module, BenchInstrument inst)
    {
        int basePort = (module - 1) * 8 + 1;
        return basePort + (int)inst; // Scope=+0, Osa=+1, Cdr=+2, Voa=+3, Bert=+4
    }

    private static readonly BenchInstrument[] AcquireOrder =
    {
        BenchInstrument.Scope, BenchInstrument.Osa, BenchInstrument.Cdr,
        BenchInstrument.Voa, BenchInstrument.Bert
    };

    /// <summary>
    /// 运行排程。serialBaselineMs 为同批模块逐个串行（不共享光路）的基线，用于加速比。
    /// </summary>
    public async Task RunAsync(IReadOnlyList<int> selectedModules, long serialBaselineMs, CancellationToken ct = default)
    {
        if (selectedModules.Count == 0)
        {
            Emit(LogLevel.Warn, "未勾选任何模块，排程未启动");
            Completed?.Invoke(new BenchRunSummary(false, 0, serialBaselineMs, 1, 0, 0, 0, 0, 0, 0, 0));
            return;
        }

        Reset(selectedModules);
        _clock = Stopwatch.StartNew();

        // 5 台共享仪表各一个容量 1 的队列：Channel 天然实现 FIFO 等待，无需锁
        _gates = new Dictionary<BenchInstrument, Channel<bool>>();
        foreach (var inst in AcquireOrder)
        {
            var ch = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { SingleReader = false, SingleWriter = false });
            ch.Writer.TryWrite(true);
            _gates[inst] = ch;
        }

        Emit(LogLevel.Info, $"=== 单机台排程开始 · {selectedModules.Count} 模块 · 矩阵 {_devices.MatrixInputs}×{_devices.MatrixOutputs} · 5 台光路仪表分时共享 ===");
        Emit(LogLevel.Info, "仪表占用：眼图=示波器(借CDR时钟) · 波长=光谱仪 · 灵敏度=衰减器+BERT(借CDR时钟) · 过载=衰减器+BERT");
        Emit(LogLevel.Info, "CDR 会话：每模块锁时钟一次、会话内保持光路，8 项眼图 + 灵敏度复用，避免反复争用");
        Emit(LogLevel.Info, "阶段轮转：波长/眼图会话/过载三组按模块错峰起始，不同模块同时占用不同仪表");

        try
        {
            await _devices.OpenAllAsync(ct);
            Emit(LogLevel.Info, "矩阵开关 + 5 台共享仪表 + 4 套模块独立资源已就绪");

            var tasks = selectedModules.Select(m => RunModuleAsync(m, ct)).ToArray();
            await Task.WhenAll(tasks);

            _clock.Stop();
            long totalMs = (long)_clock.Elapsed.TotalMilliseconds;
            var set = selectedModules.ToHashSet();
            var slots = Modules.Where(s => set.Contains(s.Index)).ToList();
            bool allPass = slots.All(s => s.FailCount == 0);
            int pass = slots.Sum(s => s.PassCount);
            int fail = slots.Sum(s => s.FailCount);
            double speedup = totalMs <= 0 ? 0 : serialBaselineMs * 1.0 / totalMs;

            foreach (var ins in Instruments) ins.SpanMs = Math.Max(1, totalMs);
            double avgUtil = Instruments.Average(i => i.UtilizationPct);
            int routes = Instruments.Sum(i => i.JobCount);
            int switches = ((SimMatrixSwitch)_devices.Switch).SwitchCount;
            double avgWait = slots.Count > 0 ? slots.Average(s => s.WaitMs) : 0;

            Emit(allPass ? LogLevel.Pass : LogLevel.Fail,
                allPass
                    ? $"=== 排程完成 · {pass} 项通过 · 总耗时 {totalMs} ms · 加速比 {speedup:F2}× · 光路路由 {routes} 次 · 开关切换 {switches} 次 ==="
                    : $"=== 排程完成 · {fail} 项失败 · 总耗时 {totalMs} ms ===");

            Completed?.Invoke(new BenchRunSummary(
                allPass, totalMs, serialBaselineMs, speedup, selectedModules.Count,
                pass, fail, routes, switches, avgUtil, avgWait));
        }
        catch (OperationCanceledException)
        {
            Emit(LogLevel.Warn, "单机台排程被用户中止");
            Completed?.Invoke(new BenchRunSummary(false, (long)NowMs, serialBaselineMs, 1,
                selectedModules.Count, 0, 0, 0, 0, 0, 0));
        }
        catch (Exception ex)
        {
            Emit(LogLevel.Fail, $"单机台排程异常：{ex.Message}");
            Completed?.Invoke(new BenchRunSummary(false, (long)NowMs, serialBaselineMs, 1,
                selectedModules.Count, 0, 0, 0, 0, 0, 0));
        }
        finally
        {
            ActiveLinks.Clear();
            await _devices.CloseAllAsync();
            Emit(LogLevel.Info, "所有光路断开，设备已关闭");
        }
    }

    /// <summary>单模块：独立资源阶段直接并行；共享仪表阶段进光路队列分时占用。</summary>
    private async Task RunModuleAsync(int m, CancellationToken ct)
    {
        var slot = Modules.First(s => s.Index == m);
        var rig = _devices.ModuleRigs[m - 1];
        var row = new BenchGanttRow { Module = m };
        Rows.Add(row);
        RowAdded?.Invoke(row);

        slot.State = BenchModuleState.Running;
        slot.PassCount = 0; slot.FailCount = 0; slot.ElapsedMs = 0; slot.WaitMs = 0;
        var sw = Stopwatch.StartNew();
        Emit(LogLevel.Info, $"[M{m:D2}] 开始（供电/夹具/功率计/I2C 模块独立并行）");

        try
        {
            // ---------- 阶段 1：独立资源，不占光路 ----------
            await rig.Fixture.ClampAsync(ct);
            await rig.Power.SetVoltageAsync(3.3, ct);
            await rig.Power.ReadCurrentAsync(ct);
            var eeprom = await rig.I2c.ReadEepromAsync(0, 16, ct);
            LocalCheck(row, slot, m, "D1", "EEPROM 识别", eeprom.Length >= 16 ? null : 0, null, null);

            var ddm0 = await rig.I2c.ReadDdmAsync(ct);
            LocalCheck(row, slot, m, "D2", "供电电压", ddm0.VoltageV, 3.135, 3.465);
            await rig.PowerMeter.MeasurePowerDbmAsync(0, ct);

            // ---------- 阶段 2~3：共享光路测试组，按模块轮转起始组错峰 ----------
            // 4 个模块同构同步执行会同时抢同一台仪表，导致光谱仪段(11.2s) 与
            // CDR 会话链(32.8s) 完全串行。按模块轮转起始测试组，让不同模块在
            // 同一时刻占用不同仪表，把仪表利用率拉满（真实机台即如此动态排程）。
            await _devices.Bert.ConfigureAsync("PRBS31", 25.78, ct);

            async Task GroupOsa()
            {
                // T5：4 lane 波长/SMSR，走光谱仪
                for (int lane = 0; lane < 4; lane++)
                    await MeasureWithInstrumentsAsync(row, slot, m,
                        $"T5-L{lane}", $"波长 L{lane}",
                        new[] { BenchInstrument.Osa },
                        async () =>
                        {
                            var spec = await _devices.Osa.MeasureSpectrumAsync(lane, ct);
                            double[] nominal = { 1295.56, 1300.05, 1304.58, 1309.14 };
                            return (spec.WavelengthNm, nominal[lane] - 0.5, (double?)nominal[lane] + 0.5);
                        });
            }

            async Task GroupCdrSession()
            {
                // CDR 会话：锁一次，会话内 8 个眼图项 + 灵敏度仅借时钟
                await RunCdrSessionAsync(row, slot, m, ct, async () =>
                {
                    for (int lane = 0; lane < 4; lane++)
                    {
                        int ln = lane;
                        await MeasureWithInstrumentsAsync(row, slot, m,
                            $"T2-L{lane}", $"消光比 ER L{lane}",
                            new[] { BenchInstrument.Scope },
                            async () =>
                            {
                                var v = await EyeValueAsync(ln, e => e.ExtinctionRatioDb, ct);
                                return (v, 8.0, (double?)null);
                            });
                        await MeasureWithInstrumentsAsync(row, slot, m,
                            $"T3-L{lane}", $"OMA L{lane}",
                            new[] { BenchInstrument.Scope },
                            async () =>
                            {
                                var v = await EyeValueAsync(ln, e => e.OmaDbm, ct);
                                return (v, 0.1, (double?)4.5);
                            });
                    }

                    // R1：接收灵敏度，衰减器 + BERT；BER 测量借用会话内 CDR 恢复的时钟
                    await MeasureWithInstrumentsAsync(row, slot, m,
                        "R1", "接收灵敏度",
                        new[] { BenchInstrument.Voa, BenchInstrument.Bert },
                        async () =>
                        {
                            await _devices.Voa.SetAttenuationAsync(12.0, ct);
                            double ber = await _devices.Bert.MeasureBerAsync(TimeSpan.FromMilliseconds(800), ct);
                            return (ber <= 5e-5 ? -22.3 : -18.0, -100.0, (double?)-21.4);
                        });
                });
            }

            async Task GroupOverload()
            {
                // R3：RX 过载（无需恢复时钟，会话外可与其它模块并行）
                await MeasureWithInstrumentsAsync(row, slot, m,
                    "R3", "接收过载",
                    new[] { BenchInstrument.Voa, BenchInstrument.Bert },
                    async () =>
                    {
                        await _devices.Voa.SetAttenuationAsync(0, ct);
                        double ber = await _devices.Bert.MeasureBerAsync(TimeSpan.FromMilliseconds(600), ct);
                        return (ber <= 5e-5 ? -3.8 : -5.0, -4.5, (double?)null);
                    });
            }

            var groups = new Func<Task>[] { GroupOsa, GroupCdrSession, GroupOverload };
            int shift = (m - 1) % groups.Length;
            Emit(LogLevel.Info, $"[M{m:D2}] 阶段轮转：起始测试组 {shift}（错峰占用共享仪表）");
            for (int i = 0; i < groups.Length; i++)
                await groups[(i + shift) % groups.Length]();

            // ---------- 阶段 4：DDM 终判 + 松开夹具（独立） ----------
            var ddm2 = await rig.I2c.ReadDdmAsync(ct);
            LocalCheck(row, slot, m, "D3", "DDM 温度", ddm2.TemperatureC, -40, 85);
            LocalCheck(row, slot, m, "D4", "DDM 电压", ddm2.VoltageV, 3.135, 3.465);
            await rig.Fixture.UnclampAsync(ct);

            sw.Stop();
            slot.ElapsedMs = sw.ElapsedMilliseconds;
            slot.State = slot.FailCount == 0 ? BenchModuleState.Pass : BenchModuleState.Fail;
            row.State = slot.State;
            Emit(slot.FailCount == 0 ? LogLevel.Pass : LogLevel.Fail,
                $"[M{m:D2}] {slot.State} · {slot.PassCount} 项通过 · 排队 {slot.WaitMs} ms · 跨度 {slot.ElapsedMs} ms");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            slot.FailCount++;
            slot.State = BenchModuleState.Fail;
            Emit(LogLevel.Fail, $"[M{m:D2}] 异常：{ex.Message}");
        }
    }

    /// <summary>眼图取值：CDR 时钟由调用方的会话保证已锁定，此处直接采样，不重复锁时钟。</summary>
    private async Task<double> EyeValueAsync(int lane, Func<EyeResult, double> pick, CancellationToken ct)
    {
        var eye = await _devices.Scope.MeasureEyeAsync(lane, ct);
        return pick(eye);
    }

    /// <summary>
    /// CDR 会话：一台 CDR 一次只恢复一路信号的时钟。
    /// 申请 CDR → 建光路 → 锁时钟一次，会话期间保持光路与占用，
    /// body 内 8 个眼图项 + 灵敏度项仅借用该时钟，结束才断开归还给下一模块重新锁定。
    /// 会话整体生成一条 CDR 甘特/路由记录，便于在回放里看到「锁一次、后续借时钟」。
    /// </summary>
    private async Task RunCdrSessionAsync(
        BenchGanttRow row, BenchModuleSlot slot, int m, CancellationToken ct, Func<Task> body)
    {
        slot.State = BenchModuleState.Queued;
        slot.CurrentItem = "CDR-LOCK";

        double tRequest = NowMs;
        await _gates[BenchInstrument.Cdr].Reader.ReadAsync(ct);   // 会话级排队，容量 1
        double queueMs = Math.Max(0, NowMs - tRequest);
        slot.WaitMs += (long)queueMs;
        slot.State = BenchModuleState.Running;

        double startMs = NowMs;
        int inPort = InputPortFor(m, BenchInstrument.Cdr);
        int outPort = _devices.InstrumentPorts[BenchInstrument.Cdr];
        var cdrSlot = Instruments.First(s => s.Instrument == BenchInstrument.Cdr);
        var rec = new OpticalRouteRecord
        {
            Module = m, InputPort = inPort, OutputPort = outPort, Instrument = BenchInstrument.Cdr,
            ItemId = "CDR-LOCK", ItemName = "时钟锁定（会话保持）", StartMs = startMs,
            QueueMs = queueMs, IsPrimary = true
        };

        try
        {
            await _devices.Switch.ConnectAsync(inPort, outPort, ct);
            int key = (inPort - 1) * _devices.MatrixOutputs + outPort;
            ActiveLinks[key] = new BenchMatrixCell { Input = inPort, Output = outPort, ModuleLabel = $"M{m:D2}" };
            cdrSlot.ServingModule = m;
            cdrSlot.CurrentItem = "时钟锁定";
            row.Segments.Add(rec);
            RouteAdded?.Invoke(rec);

            // 每换一个模块都需重新锁定：CDR 恢复的是当前接入光路的那一路信号
            await _devices.Cdr.LockAsync(25.78, ct);
            slot.ServingInstrument = "CDR 时钟会话";
            Emit(LogLevel.Info,
                $"[M{m:D2}] CDR 会话建立 · IN{inPort:D2} → CDR(OUT{outPort:D2}) · 锁时钟一次，后续眼图/BER 仅借时钟 · 排队 {queueMs:F0} ms");

            cdrSlot.CurrentItem = "时钟保持（借用中）";
            await body();
            rec.Status = TestStatus.Pass;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            rec.Status = TestStatus.Error;
            slot.FailCount++;
            Emit(LogLevel.Fail, $"[M{m:D2}] CDR 会话异常：{ex.Message}");
        }
        finally
        {
            double dur = Math.Max(1, NowMs - startMs);
            rec.DurationMs = dur;
            cdrSlot.BusyMs += (long)dur;
            cdrSlot.JobCount++;
            cdrSlot.ServingModule = null;
            cdrSlot.CurrentItem = "";
            int key = (inPort - 1) * _devices.MatrixOutputs + outPort;
            ActiveLinks.TryRemove(key, out _);
            RouteFinished?.Invoke(rec);

            await _devices.Switch.DisconnectAsync(outPort, CancellationToken.None);
            _gates[BenchInstrument.Cdr].Writer.TryWrite(true);
            slot.ServingInstrument = "";
            Emit(LogLevel.Info, $"[M{m:D2}] CDR 会话结束 · 时钟保持 {dur:F0} ms · 光路断开，CDR 归还下一模块");
        }
    }

    /// <summary>
    /// 申请组合仪表 → 建光路 → 执行测量委托 → 判定 → 断开并归还。
    /// 按 AcquireOrder 固定顺序申请，逆序释放，杜绝死锁。
    /// </summary>
    private async Task MeasureWithInstrumentsAsync(
        BenchGanttRow row, BenchModuleSlot slot, int m,
        string id, string name, BenchInstrument[] needed,
        Func<Task<(double Value, double? Lower, double? Upper)>> measure,
        CancellationToken ct = default)
    {
        slot.CurrentItem = id;
        slot.State = BenchModuleState.Queued;

        // 按固定顺序申请全部所需仪表，记录最长排队时长
        var acquired = new List<BenchInstrument>();
        double tRequest = NowMs;
        try
        {
            foreach (var inst in AcquireOrder)
            {
                if (!needed.Contains(inst)) continue;
                await _gates[inst].Reader.ReadAsync(ct);
                acquired.Add(inst);
            }
        }
        catch (OperationCanceledException)
        {
            foreach (var inst in acquired) _gates[inst].Writer.TryWrite(true);
            throw;
        }

        double queueMs = Math.Max(0, NowMs - tRequest);
        slot.WaitMs += (long)queueMs;
        slot.State = BenchModuleState.Running;
        slot.ServingInstrument = string.Join("+", acquired.Select(InstShortName));

        double startMs = NowMs;
        var recs = new List<OpticalRouteRecord>();
        try
        {
            // 逐台建光路：模块输入端口 → 仪表输出端口
            foreach (var inst in acquired)
            {
                int inPort = InputPortFor(m, inst);
                int outPort = _devices.InstrumentPorts[inst];
                await _devices.Switch.ConnectAsync(inPort, outPort, ct);
                int key = (inPort - 1) * _devices.MatrixOutputs + outPort;
                ActiveLinks[key] = new BenchMatrixCell { Input = inPort, Output = outPort, ModuleLabel = $"M{m:D2}" };

                var insSlot = Instruments.First(s => s.Instrument == inst);
                insSlot.ServingModule = m;
                insSlot.CurrentItem = id;

                var rec = new OpticalRouteRecord
                {
                    Module = m, InputPort = inPort, OutputPort = outPort, Instrument = inst,
                    ItemId = id, ItemName = name, StartMs = startMs, QueueMs = queueMs,
                    IsPrimary = inst == needed[0]
                };
                recs.Add(rec);
                row.Segments.Add(rec);
                RouteAdded?.Invoke(rec);
                Emit(LogLevel.Info, $"  光路 M{m:D2} IN{inPort:D2} → {InstShortName(inst)}(OUT{outPort:D2}) [{id}] · 排队 {queueMs:F0} ms");
            }

            // 时钟已由本模块的 CDR 会话锁定并保持，测试项无需再申请/重锁 CDR
            var (value, lower, upper) = await measure();
            bool pass = (lower is null || value >= lower) && (upper is null || value <= upper);
            if (pass) slot.PassCount++; else slot.FailCount++;
            foreach (var rec in recs) rec.Status = pass ? TestStatus.Pass : TestStatus.Fail;
            Emit(pass ? LogLevel.Pass : LogLevel.Fail,
                $"  M{m:D2} {id} {name}: {value:F2} [{(pass ? "Pass" : "Fail")}]");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            slot.FailCount++;
            foreach (var rec in recs) rec.Status = TestStatus.Error;
            Emit(LogLevel.Fail, $"  M{m:D2} {id} 异常：{ex.Message}");
        }
        finally
        {
            double dur = Math.Max(0, NowMs - startMs);
            foreach (var rec in recs)
            {
                rec.DurationMs = dur;
                var insSlot = Instruments.First(s => s.Instrument == rec.Instrument);
                insSlot.BusyMs += (long)dur;
                insSlot.JobCount++;
                insSlot.ServingModule = null;
                insSlot.CurrentItem = "";
                int key = (rec.InputPort - 1) * _devices.MatrixOutputs + rec.OutputPort;
                ActiveLinks.TryRemove(key, out _);
                RouteFinished?.Invoke(rec);
            }
            // 逆序断开光路 + 逆序归还仪表
            foreach (var inst in acquired.AsEnumerable().Reverse())
            {
                int inPort = InputPortFor(m, inst);
                int outPort = _devices.InstrumentPorts[inst];
                await _devices.Switch.DisconnectAsync(outPort, CancellationToken.None);
                _gates[inst].Writer.TryWrite(true);
            }
            slot.ServingInstrument = "";
        }
    }

    /// <summary>模块独立资源项：直接判定并记录时间轴（不占光路、不排队）</summary>
    private void LocalCheck(BenchGanttRow row, BenchModuleSlot slot, int m,
        string id, string name, double? value, double? lower, double? upper)
    {
        slot.CurrentItem = id;
        var rec = new OpticalRouteRecord
        {
            Module = m, InputPort = 0, OutputPort = -1, Instrument = (BenchInstrument)(-1),
            ItemId = id, ItemName = name, StartMs = NowMs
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

    private static string InstShortName(BenchInstrument inst) => inst switch
    {
        BenchInstrument.Scope => "示波器",
        BenchInstrument.Osa => "光谱仪",
        BenchInstrument.Cdr => "CDR",
        BenchInstrument.Voa => "衰减器",
        BenchInstrument.Bert => "BERT",
        _ => inst.ToString()
    };

    private void Reset(IReadOnlyList<int> selected)
    {
        var set = selected.ToHashSet();
        foreach (var s in Modules)
        {
            if (!set.Contains(s.Index)) continue;
            s.State = BenchModuleState.Selected;
            s.PassCount = 0; s.FailCount = 0; s.ElapsedMs = 0; s.WaitMs = 0;
            s.ServingInstrument = ""; s.CurrentItem = "";
        }
        foreach (var i in Instruments) { i.BusyMs = 0; i.JobCount = 0; i.ServingModule = null; }
        Rows = new ConcurrentBag<BenchGanttRow>();
        ActiveLinks.Clear();
    }
}
