namespace OpticalTestWpf.Devices;

/// <summary>
/// 所有仪器的公共接口。方法签名刻意对齐真实 SCPI/VISA 仪器的调用方式，
/// 模拟实现与真实实现遵循同一契约，流程引擎无需关心底层是模拟还是硬件。
/// </summary>
public interface IInstrument : IAsyncDisposable
{
    string Id { get; }
    string Name { get; }
    bool IsOpen { get; }
    Task OpenAsync(CancellationToken ct = default);
    Task CloseAsync(CancellationToken ct = default);
}

/// <summary>直流电源 / 测试板供电</summary>
public interface IPowerSupply : IInstrument
{
    Task SetVoltageAsync(double volts, CancellationToken ct = default);
    Task<double> ReadCurrentAsync(CancellationToken ct = default);
}

/// <summary>光功率计</summary>
public interface IPowerMeter : IInstrument
{
    /// <summary>测量指定通道的平均光功率，返回 dBm</summary>
    Task<double> MeasurePowerDbmAsync(int channel, CancellationToken ct = default);
}

/// <summary>采样示波器（眼图 / ER / OMA）</summary>
public interface IOscilloscope : IInstrument
{
    /// <summary>采集眼图并返回结果：消光比(dB)、OMA(dBm)、眼高(mV)、模板裕量(%)</summary>
    Task<EyeResult> MeasureEyeAsync(int lane, CancellationToken ct = default);
}

public sealed record EyeResult(double ExtinctionRatioDb, double OmaDbm, double EyeHeightMv, double MaskMarginPct);

/// <summary>光谱分析仪（波长 / SMSR）</summary>
public interface IOsa : IInstrument
{
    Task<SpectrumResult> MeasureSpectrumAsync(int lane, CancellationToken ct = default);
}

public sealed record SpectrumResult(double WavelengthNm, double SmsrDb);

/// <summary>误码仪（BERT）</summary>
public interface IBert : IInstrument
{
    /// <summary>启动 BER 测试，持续 durationMs 后返回误码率</summary>
    Task<double> MeasureBerAsync(TimeSpan duration, CancellationToken ct = default);
    /// <summary>配置码型与速率</summary>
    Task ConfigureAsync(string pattern, double rateGbps, CancellationToken ct = default);
}

/// <summary>
/// CDR（时钟数据恢复）。眼图与 BER 测试前需先恢复时钟并锁定。
/// 签名对齐真实 CDR 仪器（如 Keysight N1076 / Anritsu MP1900A 内置 CDR）。
/// </summary>
public interface ICdr : IInstrument
{
    /// <summary>按速率恢复时钟并锁定，返回锁定状态</summary>
    Task<bool> LockAsync(double rateGbps, CancellationToken ct = default);
    /// <summary>查询是否已锁定</summary>
    bool IsLocked { get; }
}

/// <summary>可调光衰减器</summary>
public interface IVoa : IInstrument
{
    Task SetAttenuationAsync(double db, CancellationToken ct = default);
    Task<double> GetAttenuationAsync(CancellationToken ct = default);
}

/// <summary>模块 I2C / EEPROM 管理接口（SFF-8636 DDM）</summary>
public interface II2cBus : IInstrument
{
    Task<byte[]> ReadEepromAsync(int offset, int length, CancellationToken ct = default);
    Task<DdmSnapshot> ReadDdmAsync(CancellationToken ct = default);
}

public sealed record DdmSnapshot(double TemperatureC, double VoltageV, double TxPowerDbm, double RxPowerDbm, string Vendor);

/// <summary>设备集合 —— 由外部注入，模拟版与真实版实现同一接口</summary>
public interface IDeviceSet
{
    IPowerSupply Power { get; }
    IPowerMeter PowerMeter { get; }
    IOscilloscope Scope { get; }
    IOsa Osa { get; }
    IBert Bert { get; }
    IVoa Voa { get; }
    II2cBus I2c { get; }

    Task OpenAllAsync(CancellationToken ct = default);
    Task CloseAllAsync(CancellationToken ct = default);
}

// ==================== 产线级：矩阵光开关 + 工位独立资源 + 仪表池 ====================

/// <summary>
/// 矩阵光开关（32 输入 × 8 输出）：把任一工位（输入）的光路动态接到任一共享仪表（输出）。
/// 签名对齐真实开关（如 Keysight N773x / DiCon）的 Connect/Disconnect 语义。
/// </summary>
public interface IMatrixSwitch : IInstrument
{
    int InputCount { get; }   // 工位数（32）
    int OutputCount { get; }  // 仪表端口数（8）
    /// <summary>把输入端口（工位 1..32）接到输出端口（仪表 0..7）。同一输出同时只能接一个输入。</summary>
    Task ConnectAsync(int input, int output, CancellationToken ct = default);
    /// <summary>断开某个输出端口的当前连接</summary>
    Task DisconnectAsync(int output, CancellationToken ct = default);
    /// <summary>查询某输出端口当前连接的输入；null=空闲</summary>
    int? ConnectedInputOf(int output);
    /// <summary>查询某输入端口当前连接的输出；null=空闲</summary>
    int? ConnectedOutputOf(int input);
}

/// <summary>单个工位的独立夹具（夹紧/松开 DUT），工位专属，不共享</summary>
public interface IFixture : IInstrument
{
    Task ClampAsync(CancellationToken ct = default);
    Task UnclampAsync(CancellationToken ct = default);
    bool IsClamped { get; }
}

/// <summary>单个工位的独立资源组：供电 / 夹具 / 功率计 / I2C 均为该工位专属</summary>
public interface IStationRig : IAsyncDisposable
{
    int StationIndex { get; }
    IPowerSupply Power { get; }
    IFixture Fixture { get; }
    IPowerMeter PowerMeter { get; }
    II2cBus I2c { get; }
}

/// <summary>
/// 产线设备集合：8 台共享仪表（经矩阵开关路由）+ 32 套工位独立资源。
/// 与 IDeviceSet 平行，供产线级排程引擎使用；真实实现替换此类即可接硬件。
/// </summary>
public interface IProductionDeviceSet
{
    IMatrixSwitch Switch { get; }
    IReadOnlyList<IOscilloscope> Dcas { get; }       // 8 台采样示波器
    IReadOnlyList<IStationRig> Rigs { get; }         // 32 套工位独立资源
    int StationCount { get; }
    int DcaCount { get; }

    Task OpenAllAsync(CancellationToken ct = default);
    Task CloseAllAsync(CancellationToken ct = default);
}

// ==================== 单机台：4 模块 + 32×16 矩阵光开关 + 5 台共享仪表 ====================

/// <summary>
/// 单机台设备集合：一台机柜内 4 个待测模块，经 32 入 × 16 出矩阵光开关
/// 共享 5 台光路仪表（示波器 / 光谱仪 / CDR / 衰减器 / BERT）。
/// 每台共享仪表占用矩阵的一个输出端口；每个模块占用若干输入端口（对应多光路/lane）。
/// 每个模块另有独立资源（供电 / 夹具 / 功率计 / I2C），不进光路、不排队。
/// 替换此实现即可接真实硬件，排程引擎与界面无需改动。
/// </summary>
public interface IBenchDeviceSet
{
    IMatrixSwitch Switch { get; }                       // 32 入 × 16 出矩阵光开关
    IOscilloscope Scope { get; }                        // 采样示波器（眼图/ER/OMA）
    IOsa Osa { get; }                                   // 光谱仪（波长/SMSR）
    ICdr Cdr { get; }                                   // 时钟数据恢复
    IVoa Voa { get; }                                   // 可调衰减器（RX 灵敏度扫描）
    IBert Bert { get; }                                 // 误码仪
    IReadOnlyList<IStationRig> ModuleRigs { get; }      // 4 套模块独立资源

    /// <summary>共享仪表 → 矩阵输出端口映射（仪表种类 → 输出端口号 0..15）</summary>
    IReadOnlyDictionary<BenchInstrument, int> InstrumentPorts { get; }

    int ModuleCount { get; }        // 4
    int MatrixInputs { get; }       // 32
    int MatrixOutputs { get; }      // 16

    Task OpenAllAsync(CancellationToken ct = default);
    Task CloseAllAsync(CancellationToken ct = default);
}

/// <summary>单机台共享光路仪表种类（对应矩阵输出端口）</summary>
public enum BenchInstrument
{
    Scope,   // 示波器
    Osa,     // 光谱仪
    Cdr,     // 时钟数据恢复
    Voa,     // 衰减器
    Bert     // 误码仪
}
