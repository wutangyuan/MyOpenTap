namespace OpticalTestWpf.Devices;

/// <summary>
/// 模拟仪器基类：用 Task.Delay 模拟真实仪器的 IO 延迟。
/// 所有方法与真实驱动同签名，替换实现即可接真机。
/// </summary>
public abstract class SimulatedInstrumentBase : IInstrument
{
    private static readonly Random Rng = new(20261212);

    protected SimulatedInstrumentBase(string id, string name, int openCloseDelayMs)
    {
        Id = id;
        Name = name;
        OpenCloseDelayMs = openCloseDelayMs;
    }

    protected int OpenCloseDelayMs { get; }
    public string Id { get; }
    public string Name { get; }
    public bool IsOpen { get; private set; }

    protected static double Noise(double sigma)
    {
        lock (Rng) return Rng.NextDouble() * 2 * sigma - sigma;
    }

    protected static int RandInt(int min, int max)
    {
        lock (Rng) return Rng.Next(min, max);
    }

    public virtual async Task OpenAsync(CancellationToken ct = default)
    {
        if (IsOpen) return;
        await Task.Delay(OpenCloseDelayMs, ct);
        IsOpen = true;
    }

    public virtual async Task CloseAsync(CancellationToken ct = default)
    {
        if (!IsOpen) return;
        await Task.Delay(OpenCloseDelayMs, ct);
        IsOpen = false;
    }

    public virtual ValueTask DisposeAsync()
    {
        IsOpen = false;
        return ValueTask.CompletedTask;
    }
}

public sealed class SimPowerSupply : SimulatedInstrumentBase, IPowerSupply
{
    public SimPowerSupply() : base("PS-001", "DC 电源 (模拟)", 150) { }
    public async Task SetVoltageAsync(double volts, CancellationToken ct = default)
        => await Task.Delay(80, ct);
    public async Task<double> ReadCurrentAsync(CancellationToken ct = default)
    {
        await Task.Delay(60, ct);
        return 0.28 + Noise(0.02);
    }
}

public sealed class SimPowerMeter : SimulatedInstrumentBase, IPowerMeter
{
    public SimPowerMeter() : base("PM-001", "光功率计 (模拟)", 120) { }
    public async Task<double> MeasurePowerDbmAsync(int channel, CancellationToken ct = default)
    {
        await Task.Delay(220, ct);
        // ER4 典型平均功率约 +1 ~ +3 dBm/lane
        return 2.0 + Noise(0.35);
    }
}

public sealed class SimOscilloscope : SimulatedInstrumentBase, IOscilloscope
{
    public SimOscilloscope() : base("SCOPE-001", "采样示波器 (模拟)", 400) { }
    public async Task<EyeResult> MeasureEyeAsync(int lane, CancellationToken ct = default)
    {
        await Task.Delay(900, ct);
        return new EyeResult(
            ExtinctionRatioDb: 9.2 + Noise(0.9),
            OmaDbm: 2.3 + Noise(0.4),
            EyeHeightMv: 320 + Noise(30),
            MaskMarginPct: 14 + Noise(3));
    }
}

public sealed class SimOsa : SimulatedInstrumentBase, IOsa
{
    private static readonly double[] LanWdm = { 1295.56, 1300.05, 1304.58, 1309.14 };
    public SimOsa() : base("OSA-001", "光谱分析仪 (模拟)", 200) { }
    public async Task<SpectrumResult> MeasureSpectrumAsync(int lane, CancellationToken ct = default)
    {
        await Task.Delay(700, ct);
        int idx = Math.Clamp(lane, 0, 3);
        return new SpectrumResult(LanWdm[idx] + Noise(0.08), 34 + Noise(2));
    }
}

public sealed class SimBert : SimulatedInstrumentBase, IBert
{
    private string _pattern = "PRBS31";
    private double _rate = 25.78125;
    public SimBert() : base("BERT-001", "误码仪 (模拟)", 180) { }
    public async Task ConfigureAsync(string pattern, double rateGbps, CancellationToken ct = default)
    {
        await Task.Delay(100, ct);
        _pattern = pattern;
        _rate = rateGbps;
    }
    public async Task<double> MeasureBerAsync(TimeSpan duration, CancellationToken ct = default)
    {
        // 模拟 BER 测试耗时；时长按配方压缩，演示用
        int ms = (int)Math.Min(duration.TotalMilliseconds, 3000);
        await Task.Delay(ms, ct);
        // 返回 1e-12 ~ 1e-15 量级的优秀 BER
        return Math.Pow(10, -RandInt(12, 16));
    }
}

/// <summary>CDR 时钟数据恢复模拟：锁定耗时与真实 CDR 相近（几十 ms）</summary>
public sealed class SimCdr : SimulatedInstrumentBase, ICdr
{
    public SimCdr() : base("CDR-001", "时钟数据恢复 CDR (模拟)", 120) { }
    public bool IsLocked { get; private set; }
    public async Task<bool> LockAsync(double rateGbps, CancellationToken ct = default)
    {
        await Task.Delay(150, ct);
        // 仅支持常见速率段，模拟真实 CDR 的锁定范围限制
        IsLocked = rateGbps is >= 9 and <= 32;
        return IsLocked;
    }
}

public sealed class SimVoa : SimulatedInstrumentBase, IVoa
{
    private double _attenuation;
    public SimVoa() : base("VOA-001", "可调衰减器 (模拟)", 100) { }
    public async Task SetAttenuationAsync(double db, CancellationToken ct = default)
    {
        await Task.Delay(60, ct);
        _attenuation = db;
    }
    public async Task<double> GetAttenuationAsync(CancellationToken ct = default)
    {
        await Task.Delay(40, ct);
        return _attenuation;
    }
}

public sealed class SimI2c : SimulatedInstrumentBase, II2cBus
{
    public SimI2c() : base("I2C-001", "模块 I2C/EEPROM (模拟)", 80) { }
    public async Task<byte[]> ReadEepromAsync(int offset, int length, CancellationToken ct = default)
    {
        await Task.Delay(70, ct);
        return Enumerable.Range(0, length).Select(i => (byte)(i * 7 + offset)).ToArray();
    }
    public async Task<DdmSnapshot> ReadDdmAsync(CancellationToken ct = default)
    {
        await Task.Delay(90, ct);
        return new DdmSnapshot(
            TemperatureC: 38 + Noise(2),
            VoltageV: 3.31 + Noise(0.03),
            TxPowerDbm: 2.1 + Noise(0.3),
            RxPowerDbm: -8.5 + Noise(0.6),
            Vendor: "SIM-OPTICS");
    }
}

/// <summary>模拟设备集合 —— 流程引擎只依赖 IDeviceSet</summary>
public sealed class SimDeviceSet : IDeviceSet
{
    public IPowerSupply Power { get; } = new SimPowerSupply();
    public IPowerMeter PowerMeter { get; } = new SimPowerMeter();
    public IOscilloscope Scope { get; } = new SimOscilloscope();
    public IOsa Osa { get; } = new SimOsa();
    public IBert Bert { get; } = new SimBert();
    public IVoa Voa { get; } = new SimVoa();
    public II2cBus I2c { get; } = new SimI2c();

    public async Task OpenAllAsync(CancellationToken ct = default)
    {
        await Power.OpenAsync(ct);
        await PowerMeter.OpenAsync(ct);
        await Scope.OpenAsync(ct);
        await Osa.OpenAsync(ct);
        await Bert.OpenAsync(ct);
        await Voa.OpenAsync(ct);
        await I2c.OpenAsync(ct);
    }

    public async Task CloseAllAsync(CancellationToken ct = default)
    {
        await I2c.CloseAsync(ct);
        await Voa.CloseAsync(ct);
        await Bert.CloseAsync(ct);
        await Osa.CloseAsync(ct);
        await Scope.CloseAsync(ct);
        await PowerMeter.CloseAsync(ct);
        await Power.CloseAsync(ct);
    }
}

// ==================== 产线级模拟设备 ====================

/// <summary>
/// 矩阵光开关模拟：默认 32 输入 × 16 输出。用两组映射严格维护一一对应关系，
/// 防止把两个模块同时接到同一输出（真实硬件会串光、损坏数据）。
/// </summary>
public sealed class SimMatrixSwitch : SimulatedInstrumentBase, IMatrixSwitch
{
    private readonly int?[] _inputToOutput;   // index=输入端口-1
    private readonly int?[] _outputToInput;   // index=仪表输出端口
    private int _switchCount;

    public SimMatrixSwitch(int inputs = 32, int outputs = 16)
        : base($"SW-001", $"矩阵光开关 {inputs}×{outputs} (模拟)", 250)
    {
        InputCount = inputs;
        OutputCount = outputs;
        _inputToOutput = new int?[inputs];
        _outputToInput = new int?[outputs];
    }

    public int InputCount { get; }
    public int OutputCount { get; }
    /// <summary>累计切换次数（评估排程质量用）</summary>
    public int SwitchCount => Volatile.Read(ref _switchCount);

    public async Task ConnectAsync(int input, int output, CancellationToken ct = default)
    {
        if (input < 1 || input > InputCount) throw new ArgumentOutOfRangeException(nameof(input));
        if (output < 0 || output >= OutputCount) throw new ArgumentOutOfRangeException(nameof(output));
        // 真实开关切换耗时（机械式 20ms 级），演示用 12ms
        await Task.Delay(12, ct);
        lock (_inputToOutput)
        {
            if (_inputToOutput[input - 1] is not null)
                throw new InvalidOperationException($"工位 {input} 已连接到仪表 {_inputToOutput[input - 1]}");
            if (_outputToInput[output] is not null)
                throw new InvalidOperationException($"仪表 {output} 正被工位 {_outputToInput[output]} 占用");
            _inputToOutput[input - 1] = output;
            _outputToInput[output] = input;
            Interlocked.Increment(ref _switchCount);
        }
    }

    public async Task DisconnectAsync(int output, CancellationToken ct = default)
    {
        if (output < 0 || output >= OutputCount) throw new ArgumentOutOfRangeException(nameof(output));
        await Task.Delay(6, ct);
        lock (_inputToOutput)
        {
            int? input = _outputToInput[output];
            if (input is not null) _inputToOutput[input.Value - 1] = null;
            _outputToInput[output] = null;
        }
    }

    public int? ConnectedInputOf(int output)
    {
        lock (_inputToOutput)
            return output >= 0 && output < OutputCount ? _outputToInput[output] : null;
    }

    public int? ConnectedOutputOf(int input)
    {
        lock (_inputToOutput)
            return input >= 1 && input <= InputCount ? _inputToOutput[input - 1] : null;
    }

    public void ResetConnections()
    {
        lock (_inputToOutput)
        {
            Array.Clear(_inputToOutput);
            Array.Clear(_outputToInput);
        }
    }
}

/// <summary>工位独立夹具模拟</summary>
public sealed class SimFixture : SimulatedInstrumentBase, IFixture
{
    public SimFixture(int station) : base($"FIX-{station:D2}", $"工位 {station:D2} 夹具 (模拟)", 60) { }
    public bool IsClamped { get; private set; }
    public async Task ClampAsync(CancellationToken ct = default)
    {
        await Task.Delay(50, ct);
        IsClamped = true;
    }
    public async Task UnclampAsync(CancellationToken ct = default)
    {
        await Task.Delay(40, ct);
        IsClamped = false;
    }
}

/// <summary>工位独立供电（带独立 ID）</summary>
public sealed class SimStationPower : SimulatedInstrumentBase, IPowerSupply
{
    public SimStationPower(int station) : base($"PS-{station:D2}", $"工位 {station:D2} 供电 (模拟)", 120) { }
    public async Task SetVoltageAsync(double volts, CancellationToken ct = default) => await Task.Delay(70, ct);
    public async Task<double> ReadCurrentAsync(CancellationToken ct = default)
    {
        await Task.Delay(50, ct);
        return 0.28 + Noise(0.02);
    }
}

/// <summary>工位独立功率计（带独立 ID）</summary>
public sealed class SimStationPowerMeter : SimulatedInstrumentBase, IPowerMeter
{
    public SimStationPowerMeter(int station) : base($"PM-{station:D2}", $"工位 {station:D2} 功率计 (模拟)", 100) { }
    public async Task<double> MeasurePowerDbmAsync(int channel, CancellationToken ct = default)
    {
        await Task.Delay(180, ct);
        return 2.0 + Noise(0.35);
    }
}

/// <summary>工位独立 I2C（带独立 ID）</summary>
public sealed class SimStationI2c : SimulatedInstrumentBase, II2cBus
{
    public SimStationI2c(int station) : base($"I2C-{station:D2}", $"工位 {station:D2} I2C (模拟)", 70) { }
    public async Task<byte[]> ReadEepromAsync(int offset, int length, CancellationToken ct = default)
    {
        await Task.Delay(55, ct);
        return Enumerable.Range(0, length).Select(i => (byte)(i * 7 + offset)).ToArray();
    }
    public async Task<DdmSnapshot> ReadDdmAsync(CancellationToken ct = default)
    {
        await Task.Delay(65, ct);
        return new DdmSnapshot(38 + Noise(2), 3.31 + Noise(0.03), 2.1 + Noise(0.3), -8.5 + Noise(0.6), "SIM-OPTICS");
    }
}

/// <summary>单工位的独立资源组</summary>
public sealed class SimStationRig : IStationRig
{
    public SimStationRig(int station)
    {
        StationIndex = station;
        Power = new SimStationPower(station);
        Fixture = new SimFixture(station);
        PowerMeter = new SimStationPowerMeter(station);
        I2c = new SimStationI2c(station);
    }
    public int StationIndex { get; }
    public IPowerSupply Power { get; }
    public IFixture Fixture { get; }
    public IPowerMeter PowerMeter { get; }
    public II2cBus I2c { get; }
    public async ValueTask DisposeAsync()
    {
        await ((IInstrument)Power).DisposeAsync();
        await ((IInstrument)Fixture).DisposeAsync();
        await ((IInstrument)PowerMeter).DisposeAsync();
        await ((IInstrument)I2c).DisposeAsync();
    }
}

/// <summary>带独立编号的 DCA 采样示波器（8 台）</summary>
public sealed class SimDca : SimulatedInstrumentBase, IOscilloscope
{
    public SimDca(int index) : base($"DCA-{index:D2}", $"DCA-{index:D2} (模拟)", 350) { }
    public async Task<EyeResult> MeasureEyeAsync(int lane, CancellationToken ct = default)
    {
        await Task.Delay(900, ct);
        return new EyeResult(
            ExtinctionRatioDb: 9.2 + Noise(0.9),
            OmaDbm: 2.3 + Noise(0.4),
            EyeHeightMv: 320 + Noise(30),
            MaskMarginPct: 14 + Noise(3));
    }
}

/// <summary>产线模拟设备集合：1 个 32×8 矩阵开关 + 8 台 DCA + 32 套独立资源</summary>
public sealed class SimProductionDeviceSet : IProductionDeviceSet
{
    public SimProductionDeviceSet(int stationCount = 32, int dcaCount = 8)
    {
        StationCount = stationCount;
        DcaCount = dcaCount;
        Switch = new SimMatrixSwitch(stationCount, dcaCount);
        Dcas = Enumerable.Range(1, dcaCount).Select(i => (IOscilloscope)new SimDca(i)).ToList();
        Rigs = Enumerable.Range(1, stationCount).Select(i => (IStationRig)new SimStationRig(i)).ToList();
    }

    public IMatrixSwitch Switch { get; }
    public IReadOnlyList<IOscilloscope> Dcas { get; }
    public IReadOnlyList<IStationRig> Rigs { get; }
    public int StationCount { get; }
    public int DcaCount { get; }

    public async Task OpenAllAsync(CancellationToken ct = default)
    {
        await Switch.OpenAsync(ct);
        await Task.WhenAll(Dcas.Select(d => d.OpenAsync(ct)));
        await Task.WhenAll(Rigs.Select(r => Task.WhenAll(
            r.Power.OpenAsync(ct), r.Fixture.OpenAsync(ct),
            r.PowerMeter.OpenAsync(ct), r.I2c.OpenAsync(ct))));
    }

    public async Task CloseAllAsync(CancellationToken ct = default)
    {
        ((SimMatrixSwitch)Switch).ResetConnections();
        await Task.WhenAll(Rigs.Select(r => Task.WhenAll(
            r.I2c.CloseAsync(ct), r.PowerMeter.CloseAsync(ct),
            r.Fixture.CloseAsync(ct), r.Power.CloseAsync(ct))));
        await Task.WhenAll(Dcas.Select(d => d.CloseAsync(ct)));
        await Switch.CloseAsync(ct);
    }
}

/// <summary>
/// 单机台模拟设备集合：1 个 32×16 矩阵开关 + 5 台共享仪表 + 4 套模块独立资源。
/// 共享仪表占用矩阵输出端口：0=示波器 1=光谱仪 2=CDR 3=衰减器 4=BERT。
/// 每个模块占用 8 个输入端口（对应 4 lane × TX/RX 两条光路），4 模块共 32 输入。
/// </summary>
public sealed class SimBenchDeviceSet : IBenchDeviceSet
{
    public SimBenchDeviceSet(int moduleCount = 4, int matrixInputs = 32, int matrixOutputs = 16)
    {
        ModuleCount = moduleCount;
        MatrixInputs = matrixInputs;
        MatrixOutputs = matrixOutputs;
        Switch = new SimMatrixSwitch(matrixInputs, matrixOutputs);
        Scope = new SimOscilloscope();
        Osa = new SimOsa();
        Cdr = new SimCdr();
        Voa = new SimVoa();
        Bert = new SimBert();
        ModuleRigs = Enumerable.Range(1, moduleCount).Select(i => (IStationRig)new SimStationRig(i)).ToList();
        InstrumentPorts = new Dictionary<BenchInstrument, int>
        {
            [BenchInstrument.Scope] = 0,
            [BenchInstrument.Osa] = 1,
            [BenchInstrument.Cdr] = 2,
            [BenchInstrument.Voa] = 3,
            [BenchInstrument.Bert] = 4
        };
    }

    public IMatrixSwitch Switch { get; }
    public IOscilloscope Scope { get; }
    public IOsa Osa { get; }
    public ICdr Cdr { get; }
    public IVoa Voa { get; }
    public IBert Bert { get; }
    public IReadOnlyList<IStationRig> ModuleRigs { get; }
    public IReadOnlyDictionary<BenchInstrument, int> InstrumentPorts { get; }
    public int ModuleCount { get; }
    public int MatrixInputs { get; }
    public int MatrixOutputs { get; }

    public async Task OpenAllAsync(CancellationToken ct = default)
    {
        await Switch.OpenAsync(ct);
        await Task.WhenAll(
            Scope.OpenAsync(ct), Osa.OpenAsync(ct), Cdr.OpenAsync(ct),
            Voa.OpenAsync(ct), Bert.OpenAsync(ct));
        await Task.WhenAll(ModuleRigs.Select(r => Task.WhenAll(
            r.Power.OpenAsync(ct), r.Fixture.OpenAsync(ct),
            r.PowerMeter.OpenAsync(ct), r.I2c.OpenAsync(ct))));
    }

    public async Task CloseAllAsync(CancellationToken ct = default)
    {
        ((SimMatrixSwitch)Switch).ResetConnections();
        await Task.WhenAll(ModuleRigs.Select(r => Task.WhenAll(
            r.I2c.CloseAsync(ct), r.PowerMeter.CloseAsync(ct),
            r.Fixture.CloseAsync(ct), r.Power.CloseAsync(ct))));
        await Task.WhenAll(
            Scope.CloseAsync(ct), Osa.CloseAsync(ct), Cdr.CloseAsync(ct),
            Voa.CloseAsync(ct), Bert.CloseAsync(ct));
        await Switch.CloseAsync(ct);
    }
}
