using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace OpticalTestWpf.Models;

/// <summary>测试项执行状态</summary>
public enum TestStatus
{
    Pending,
    Running,
    Pass,
    Fail,
    Skipped,
    Error
}

/// <summary>设备类型标识</summary>
public enum InstrumentKind
{
    None,
    PowerSupply,
    PowerMeter,
    Oscilloscope,
    Osa,
    Bert,
    Voa,
    Cdr,
    I2c
}

/// <summary>可观察对象基类</summary>
public abstract class ObservableObject : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    protected bool SetField<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        OnPropertyChanged(name);
        return true;
    }
}

/// <summary>
/// 测试项 —— 列表显示与流程执行共用的数据模型。
/// 一条记录对应配方里的一个测试项（如 T1 平均光功率）。
/// </summary>
public sealed class TestItem : ObservableObject
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string Category { get; init; } = "";
    public InstrumentKind Instrument { get; init; }
    public string Unit { get; init; } = "";
    public double? Lower { get; set; }

    public double? Upper { get; set; }
    public string Criterion { get; init; } = "";
    public int NominalMs { get; init; } = 1000;
    /// <summary>所属模块序号（1..8）；0 表示模板项</summary>
    public int ModuleIndex { get; init; }

    private TestStatus _status = TestStatus.Pending;
    public TestStatus Status
    {
        get => _status;
        set => SetField(ref _status, value);
    }

    private double? _measured;
    public double? Measured
    {
        get => _measured;
        set => SetField(ref _measured, value);
    }

    private string _displayValue = "—";
    public string DisplayValue
    {
        get => _displayValue;
        set => SetField(ref _displayValue, value);
    }

    private string _message = "";
    public string Message
    {
        get => _message;
        set => SetField(ref _message, value);
    }

    private long _elapsedMs;
    public long ElapsedMs
    {
        get => _elapsedMs;
        set => SetField(ref _elapsedMs, value);
    }
}

/// <summary>流程执行阶段</summary>
public enum PhaseState
{
    Pending,
    Running,
    Done
}

/// <summary>流程阶段（配方里的一个大步骤）</summary>
public sealed class TestPhase : ObservableObject
{
    public int Index { get; init; }
    public string Name { get; init; } = "";
    public string Detail { get; init; } = "";

    private PhaseState _state = PhaseState.Pending;
    public PhaseState State
    {
        get => _state;
        set => SetField(ref _state, value);
    }

    private long _elapsedMs;
    public long ElapsedMs
    {
        get => _elapsedMs;
        set => SetField(ref _elapsedMs, value);
    }
}

/// <summary>日志级别</summary>
public enum LogLevel { Info, Pass, Fail, Warn }

/// <summary>运行日志条目</summary>
public sealed record RunLog(DateTime Time, LogLevel Level, string Text);

/// <summary>模块运行状态</summary>
public enum ModuleState
{
    Idle,       // 未选中
    Selected,   // 已勾选待测试
    Running,    // 测试中
    Pass,       // 通过
    Fail        // 失败
}

/// <summary>
/// 一个可勾选的测试模块槽位（默认 8 个）。
/// IsSelected 由界面勾选框双向绑定；其余字段由引擎在测试过程中更新。
/// </summary>
public sealed class ModuleSlot : ObservableObject
{
    public int Index { get; init; }
    public string Name => $"模块 {Index:D2}";
    public string Serial => $"SIM-{Index:D2}-ER4";

    private bool _isSelected = true;
    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (SetField(ref _isSelected, value))
            {
                // 勾选变化即反映为待测试 / 未选中状态
                if (State is not (ModuleState.Running or ModuleState.Pass or ModuleState.Fail))
                    State = value ? ModuleState.Selected : ModuleState.Idle;
            }
        }
    }

    private ModuleState _state = ModuleState.Selected;
    public ModuleState State
    {
        get => _state;
        set => SetField(ref _state, value);
    }

    private int _passCount;
    public int PassCount
    {
        get => _passCount;
        set => SetField(ref _passCount, value);
    }

    private int _failCount;
    public int FailCount
    {
        get => _failCount;
        set => SetField(ref _failCount, value);
    }

    private long _elapsedMs;
    public long ElapsedMs
    {
        get => _elapsedMs;
        set => SetField(ref _elapsedMs, value);
    }

    public string Summary => State switch
    {
        ModuleState.Idle => "未选",
        ModuleState.Selected => "待测试",
        ModuleState.Running => "测试中…",
        ModuleState.Pass => $"PASS · {PassCount}/{PassCount + FailCount}",
        ModuleState.Fail => $"FAIL · {FailCount} 项失败",
        _ => ""
    };
}

// ==================== 并行测试 / 甘特图时间轴 ====================

/// <summary>独占资源类型：用于甘特图着色与资源池分类</summary>
public enum ResourceClass
{
    Shared,     // 全局独占（示波器 / OSA / BERT），需加锁
    Local       // 工位独立（电源 / 功率计 / I2C），无需锁
}

/// <summary>
/// 甘特图上的一个时间片段。记录真实的墙钟起止（相对测试开始的毫秒），
/// 既用于实时推进，也用于结束后回放。一段可以是"排队等待"或"实际执行"。
/// </summary>
public sealed class GanttSegment : ObservableObject
{
    public int ModuleIndex { get; init; }
    public string ItemId { get; init; } = "";
    public string Name { get; init; } = "";
    public string Category { get; init; } = "";
    public InstrumentKind Instrument { get; init; }
    public ResourceClass Resource { get; init; }

    /// <summary>此段的性质</summary>
    public SegmentKind Kind { get; init; }

    private double _startMs;
    /// <summary>相对测试开始的起点（ms）</summary>
    public double StartMs
    {
        get => _startMs;
        set => SetField(ref _startMs, value);
    }

    private double _durationMs;
    /// <summary>时长（ms）。执行中会动态增长。</summary>
    public double DurationMs
    {
        get => _durationMs;
        set => SetField(ref _durationMs, value);
    }

    /// <summary>终点（ms），供时间轴与转换器使用</summary>
    public double EndMs => StartMs + DurationMs;

    private TestStatus _status = TestStatus.Pending;
    public TestStatus Status
    {
        get => _status;
        set => SetField(ref _status, value);
    }

    private string _detail = "";
    public string Detail
    {
        get => _detail;
        set => SetField(ref _detail, value);
    }

    /// <summary>段颜色（按资源/类别），由转换器根据 Instrument+Kind 决定，此处仅存键</summary>
    public string ColorKey => $"{Kind}_{(Resource == ResourceClass.Shared ? "S" : "L")}_{Category}";

    // ==== 甘特图显示几何（由 ViewModel 的时钟按播放头刷新）====
    private double _leftPx;
    public double LeftPx
    {
        get => _leftPx;
        set => SetField(ref _leftPx, value);
    }

    private double _fullWidthPx;
    public double FullWidthPx
    {
        get => _fullWidthPx;
        set => SetField(ref _fullWidthPx, value);
    }

    private double _visibleWidthPx;
    /// <summary>被播放头裁剪后的可见宽度：0=尚未到达，FullWidth=已完全走过</summary>
    public double VisibleWidthPx
    {
        get => _visibleWidthPx;
        set => SetField(ref _visibleWidthPx, value);
    }

    public string ToolTip => Kind == SegmentKind.Wait
        ? $"M{ModuleIndex:D2} {ItemId} {Name}\n排队等待共享设备 · {DurationMs:F0} ms"
        : $"M{ModuleIndex:D2} {ItemId} {Name}\n{Instrument} · {Status} · {DurationMs:F0} ms\n{Detail}";
}

public enum SegmentKind { Wait, Execute }

/// <summary>甘特图一行 = 一个模块，含其所有时间片段</summary>
public sealed class GanttRow : ObservableObject
{
    public int ModuleIndex { get; init; }
    public string Name => $"M{ModuleIndex:D2}";
    public System.Collections.ObjectModel.ObservableCollection<GanttSegment> Segments { get; } = new();

    private ModuleState _state = ModuleState.Idle;
    public ModuleState State
    {
        get => _state;
        set => SetField(ref _state, value);
    }

    private long _elapsedMs;
    public long ElapsedMs
    {
        get => _elapsedMs;
        set => SetField(ref _elapsedMs, value);
    }

    private int _passCount;
    public int PassCount
    {
        get => _passCount;
        set => SetField(ref _passCount, value);
    }

    private int _failCount;
    public int FailCount
    {
        get => _failCount;
        set => SetField(ref _failCount, value);
    }
}

/// <summary>设备利用率统计条目</summary>
public sealed class DeviceUsage : ObservableObject
{
    public string Name { get; init; } = "";
    public InstrumentKind Instrument { get; init; }
    public bool IsBottleneck { get; init; }

    private long _busyMs;
    public long BusyMs
    {
        get => _busyMs;
        set
        {
            if (SetField(ref _busyMs, value))
                OnPropertyChanged(nameof(UtilizationPct));
        }
    }

    private double _spanMs = 1;
    public double SpanMs
    {
        get => _spanMs;
        set
        {
            if (SetField(ref _spanMs, value))
                OnPropertyChanged(nameof(UtilizationPct));
        }
    }

    public double UtilizationPct => SpanMs <= 0 ? 0 : Math.Min(100, BusyMs * 100.0 / SpanMs);
}

/// <summary>并行测试结束汇总</summary>
public sealed record ParallelRunSummary(
    bool AllPass,
    long TotalMs,
    long SerialBaselineMs,
    double Speedup,
    int ModuleCount,
    int PassCount,
    int FailCount);
