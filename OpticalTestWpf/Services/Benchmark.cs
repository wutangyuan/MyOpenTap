namespace OpticalTestWpf.Services;

/// <summary>
/// 串行/并行共用基准：串行页每次跑完写入"单模块平均耗时"，
/// 并行页读取它 × 模块数作为串行基线，用于计算加速比。
/// 初始值来自配方名义耗时与自测经验值。
/// </summary>
public static class Benchmark
{
    public static double SerialMsPerModule { get; set; } = 13700;
}
