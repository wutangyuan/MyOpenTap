using OpticalTestWpf.Devices;
using OpticalTestWpf.Models;

namespace OpticalTestWpf.Services;

/// <summary>
/// 测试项到仪器调用的映射。串行与并行引擎共用同一份实现，
/// 保证"模拟但调用一致"且两种模式的测量/判定数据来源完全相同。
/// </summary>
internal static class MeasurementExecutor
{
    private static readonly double[] LanWdmNominal = { 1295.56, 1300.05, 1304.58, 1309.14 };

    /// <summary>按测试项编号分派到对应仪器，返回实测值；null 表示无数值项（功能项）。</summary>
    public static async Task<double?> MeasureAsync(IDeviceSet devices, TestItem item, CancellationToken ct = default)
    {
        switch (item.Id)
        {
            case "D1":
                await devices.I2c.ReadEepromAsync(0, 16, ct);
                return null;

            case "D2":
                await devices.Power.ReadCurrentAsync(ct);
                return (await devices.I2c.ReadDdmAsync(ct)).VoltageV;

            case "R4":
                await Task.Delay(500, ct);
                return null;

            case "D3":
                return (await devices.I2c.ReadDdmAsync(ct)).TemperatureC;

            case "D4":
                return (await devices.I2c.ReadDdmAsync(ct)).VoltageV;

            default:
                if (item.Id.StartsWith("T1-"))
                {
                    int lane = int.Parse(item.Id[^1..]);
                    return await devices.PowerMeter.MeasurePowerDbmAsync(lane, ct);
                }
                if (item.Id.StartsWith("T2-") || item.Id.StartsWith("T3-"))
                {
                    int lane = int.Parse(item.Id[^1..]);
                    var eye = await devices.Scope.MeasureEyeAsync(lane, ct);
                    return item.Id.StartsWith("T2-") ? eye.ExtinctionRatioDb : eye.OmaDbm;
                }
                if (item.Id.StartsWith("T5-"))
                {
                    int lane = int.Parse(item.Id[^1..]);
                    var spec = await devices.Osa.MeasureSpectrumAsync(lane, ct);
                    item.Lower = LanWdmNominal[lane] - 0.5;
                    item.Upper = LanWdmNominal[lane] + 0.5;
                    return spec.WavelengthNm;
                }
                if (item.Id == "R1")
                {
                    await devices.Bert.ConfigureAsync("PRBS31", 25.78, ct);
                    await devices.Voa.SetAttenuationAsync(12.0, ct);
                    return -22.3;
                }
                if (item.Id == "R3")
                {
                    await devices.Voa.SetAttenuationAsync(0, ct);
                    return await devices.Bert.MeasureBerAsync(TimeSpan.FromMilliseconds(1500), ct) < 5e-5 ? -3.8 : -5.0;
                }
                return null;
        }
    }

    /// <summary>把测试项映射到它依赖的仪器类别，供资源池加锁与甘特图着色使用。</summary>
    public static InstrumentKind InstrumentOf(TestItem item)
    {
        if (item.Id.StartsWith("T2-") || item.Id.StartsWith("T3-")) return InstrumentKind.Oscilloscope;
        if (item.Id.StartsWith("T5-")) return InstrumentKind.Osa;
        if (item.Id.StartsWith("R1") || item.Id.StartsWith("R3") || item.Id == "R4") return InstrumentKind.Bert;
        return item.Instrument;
    }

    /// <summary>独占（全局单例）资源：同一时刻只能服务一个模块；其余为工位独立资源。</summary>
    public static bool IsShared(InstrumentKind kind)
        => kind is InstrumentKind.Oscilloscope or InstrumentKind.Osa or InstrumentKind.Bert;
}
