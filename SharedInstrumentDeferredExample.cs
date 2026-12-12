// =============================================================================
// N 工位共用一台仪表 + 延迟处理 (Results.Defer) 示例
// -----------------------------------------------------------------------------
// 场景：N 个工位共享 1 台万用表。测量阶段必须独占仪表；数据处理不占仪表，
//       放到后台线程并行执行，压缩仪表的空档时间。
//
// 默认参数（可改）：N=4, 切换=0.5s, 测量=2.0s, 处理=1.5s
//   - 纯串行                 : 16.0s
//   - 并行 + 粗粒度锁(错误)   : 16.0s  (完全退化，无收益)
//   - 并行 + 细粒度锁 + 延迟  : 11.5s  (加速 1.39x)
//
// 编译：新建 OpenTAP 插件类库项目，引用 OpenTap.dll，把本文件加入即可。
// 运行：测试计划里放一个 Parallel 步骤，下面挂 N 个 StationTestStep，
//       每个步骤设置各自的 StationId；Bench 上配置一个 SharedMultimeter。
// 不接硬件也能验证时序：直接调用 UtilizationSimulator.Simulate()。
// =============================================================================

using System;
using System.Threading;
using OpenTap;

namespace SharedInstrumentDeferredExample
{
    /// <summary>
    /// 共享资源：一台万用表。真实项目里继承 ScpiInstrument 并用 VISA 地址连接；
    /// 这里用 Thread.Sleep 模拟测量耗时，便于脱离硬件验证时序。
    /// </summary>
    public class SharedMultimeter : Instrument
    {
        [Display("VISA 地址", Order: 1)]
        public string VisaAddress { get; set; } = "TCPIP::192.168.1.100::INSTR";

        [Display("测量耗时(秒)", Order: 2)]
        public double MeasureTimeSec { get; set; } = 2.0;

        public SharedMultimeter()
        {
            Name = "SharedDMM";
        }

        public override void Open()
        {
            // 真实实现：打开 VISA 会话、*RST、自检
            Log.Debug("打开共享万用表会话");
        }

        public override void Close()
        {
            // 真实实现：关闭 VISA 会话
            Log.Debug("关闭共享万用表会话");
        }

        /// <summary>测量：调用期间仪表被独占，必须在锁内执行。</summary>
        public double[] Measure(int stationId)
        {
            Log.Debug($"工位 {stationId} 开始测量（占用仪表 {MeasureTimeSec}s）");
            Thread.Sleep((int)(MeasureTimeSec * 1000));
            // 真实实现：ScpiQuery("MEAS:VOLT?") 等
            return new double[] { 3.3 + stationId * 0.01, 1.65 - stationId * 0.005 };
        }
    }

    /// <summary>
    /// 每个工位的测试步骤。核心：锁只包住"占用仪表"的部分，
    /// 数据处理用 Results.Defer 丢到后台，与后续工位的测量重叠。
    /// </summary>
    [Display("工位测试", Group: "SharedInstrument")]
    public class StationTestStep : TestStep
    {
        [Display("工位号", Order: 1)]
        public int StationId { get; set; }

        [Display("共享万用表", Order: 2)]
        // Ignore：Open/Close 由我们自己在锁内控制，避免引擎反复开关
        [ResourceOpen(ResourceOpenBehavior.Ignore)]
        public SharedMultimeter Dmm { get; set; }

        [Display("处理耗时(秒)", Order: 3)]
        public double ProcessTimeSec { get; set; } = 1.5;

        // 命名 Mutex，"Global\" 前缀可跨进程（多 station 各自进程时也能互斥）
        private static readonly Mutex InstrumentMutex =
            new Mutex(false, @"Global\SharedDMM_Mutex");

        public override void Run()
        {
            double[] raw;

            // ---------- 关键 1：细粒度锁，只锁"切换 + 测量" ----------
            InstrumentMutex.WaitOne();
            try
            {
                // 切换仪表连接到本工位（继电器/矩阵开关），模拟 0.5s
                Thread.Sleep(500);
                raw = Dmm.Measure(StationId);
            }
            finally
            {
                // 测量完立即释放，仪表马上给下一个工位
                InstrumentMutex.ReleaseMutex();
            }
            // ---------------------------------------------------------------

            // ---------- 关键 2：延迟处理，后台线程，不占仪表 ----------
            Results.Defer(() =>
            {
                Thread.Sleep((int)(ProcessTimeSec * 1000)); // 模拟数据处理/判限
                double v = raw[0];

                var rp = new ResultParameters();
                rp.Add("Station", StationId);
                rp.Add("Voltage", v);
                Results.Publish(rp);

                UpgradeVerdict(v > 3.0 ? Verdict.Pass : Verdict.Fail);
            });
            // ---------------------------------------------------------------
        }
    }

    /// <summary>
    /// 纯 .NET 时序模拟器：不依赖 OpenTAP 运行，验证三种策略的时间对比。
    /// 直接调用 Simulate() 即可在控制台看到结果。
    /// </summary>
    public static class UtilizationSimulator
    {
        public static void Simulate(int n = 4, double switchSec = 0.5,
                                    double measureSec = 2.0, double processSec = 1.5)
        {
            double busy = switchSec + measureSec;          // 每工位独占仪表的时间
            double serial = n * (busy + processSec);       // 纯串行
            double coarseParallel = serial;                // 粗粒度锁：处理也被锁住，退化成串行
            double deferred = n * busy + processSec;       // 细粒度锁 + 延迟处理

            Console.WriteLine($"N={n}, 切换={switchSec}s, 测量={measureSec}s, 处理={processSec}s");
            Console.WriteLine($"  纯串行               : {serial:F1}s");
            Console.WriteLine($"  并行+粗粒度锁(错误)   : {coarseParallel:F1}s  (无收益)");
            Console.WriteLine($"  并行+细粒度锁+延迟    : {deferred:F1}s  (加速 {serial / deferred:F2}x)");
        }
    }
}
