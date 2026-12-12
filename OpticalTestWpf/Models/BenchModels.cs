using System.Collections.ObjectModel;
using OpticalTestWpf.Devices;

namespace OpticalTestWpf.Models;

/// <summary>单机台模块运行状态</summary>
public enum BenchModuleState
{
    Idle,       // 未勾选
    Selected,   // 已勾选待测试
    Queued,     // 已入队等待光路
    Running,    // 测试中
    Pass,
    Fail
}

/// <summary>单机台的一个待测模块槽位（共 4 个）</summary>
public sealed class BenchModuleSlot : ObservableObject
{
    public int Index { get; init; }
    public string Name => $"模块 {Index:D2}";
    public string Serial => $"SIM-{Index:D2}-ER4";
    /// <summary>该模块占用的矩阵输入端口范围（如 1..8）</summary>
    public string InputPorts { get; init; } = "";

    private bool _isSelected = true;
    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (SetField(ref _isSelected, value) &&
                State is not (BenchModuleState.Running or BenchModuleState.Queued or BenchModuleState.Pass or BenchModuleState.Fail))
                State = value ? BenchModuleState.Selected : BenchModuleState.Idle;
        }
    }

    private BenchModuleState _state = BenchModuleState.Selected;
    public BenchModuleState State { get => _state; set => SetField(ref _state, value); }

    private string _currentItem = "";
    public string CurrentItem { get => _currentItem; set => SetField(ref _currentItem, value); }

    private string _servingInstrument = "";
    /// <summary>当前正在为它服务的共享仪表名称</summary>
    public string ServingInstrument { get => _servingInstrument; set => SetField(ref _servingInstrument, value); }

    private int _passCount;
    public int PassCount { get => _passCount; set => SetField(ref _passCount, value); }

    private int _failCount;
    public int FailCount { get => _failCount; set => SetField(ref _failCount, value); }

    private long _waitMs;
    /// <summary>累计排队等待光路的时长</summary>
    public long WaitMs { get => _waitMs; set => SetField(ref _waitMs, value); }

    private long _elapsedMs;
    public long ElapsedMs { get => _elapsedMs; set => SetField(ref _elapsedMs, value); }

    public string Summary => State switch
    {
        BenchModuleState.Idle => "未选",
        BenchModuleState.Selected => "待测试",
        BenchModuleState.Queued => "排队中…",
        BenchModuleState.Running => string.IsNullOrEmpty(ServingInstrument) ? "测试中…" : ServingInstrument,
        BenchModuleState.Pass => $"PASS {PassCount}",
        BenchModuleState.Fail => $"FAIL {FailCount}",
        _ => ""
    };
}

/// <summary>一台共享光路仪表的状态（示波器/光谱仪/CDR/衰减器/BERT）</summary>
public sealed class SharedInstrumentSlot : ObservableObject
{
    public BenchInstrument Instrument { get; init; }
    public string Name { get; init; } = "";
    public int OutputPort { get; init; }

    private int? _servingModule;
    public int? ServingModule { get => _servingModule; set => SetField(ref _servingModule, value); }

    private string _currentItem = "";
    public string CurrentItem { get => _currentItem; set => SetField(ref _currentItem, value); }

    private long _busyMs;
    public long BusyMs { get => _busyMs; set { if (SetField(ref _busyMs, value)) OnPropertyChanged(nameof(UtilizationPct)); } }

    private double _spanMs = 1;
    public double SpanMs { get => _spanMs; set { if (SetField(ref _spanMs, value)) OnPropertyChanged(nameof(UtilizationPct)); } }

    private int _jobCount;
    public int JobCount { get => _jobCount; set => SetField(ref _jobCount, value); }

    public double UtilizationPct => SpanMs <= 0 ? 0 : Math.Min(100, BusyMs * 100.0 / SpanMs);
    public bool IsBusy => ServingModule is not null;
    public string ServingLabel => ServingModule is int m ? $"M{m:D2}" : "空闲";
}

/// <summary>一次光路占用记录（模块输入端口 → 仪表输出端口），供甘特与回放使用</summary>
public sealed class OpticalRouteRecord : ObservableObject
{
    public int Module { get; init; }
    public int InputPort { get; init; }
    public int OutputPort { get; init; }
    public BenchInstrument Instrument { get; init; }
    public string ItemId { get; init; } = "";
    public string ItemName { get; init; } = "";
    /// <summary>同一测试项需要多台仪表时，标记为主仪表段（其余为伴随段）</summary>
    public bool IsPrimary { get; init; } = true;

    private double _startMs;
    public double StartMs { get => _startMs; set => SetField(ref _startMs, value); }
    private double _durationMs;
    public double DurationMs { get => _durationMs; set => SetField(ref _durationMs, value); }
    public double EndMs => StartMs + DurationMs;

    private double _queueMs;
    /// <summary>排队等待光路的时长</summary>
    public double QueueMs { get => _queueMs; set => SetField(ref _queueMs, value); }

    private TestStatus _status = TestStatus.Pending;
    public TestStatus Status { get => _status; set => SetField(ref _status, value); }

    // 甘特显示几何
    private double _leftPx;
    public double LeftPx { get => _leftPx; set => SetField(ref _leftPx, value); }
    private double _fullWidthPx;
    public double FullWidthPx { get => _fullWidthPx; set => SetField(ref _fullWidthPx, value); }
    private double _visibleWidthPx;
    public double VisibleWidthPx { get => _visibleWidthPx; set => SetField(ref _visibleWidthPx, value); }

    public string InstrumentName => Instrument switch
    {
        BenchInstrument.Scope => "示波器",
        BenchInstrument.Osa => "光谱仪",
        BenchInstrument.Cdr => "CDR",
        BenchInstrument.Voa => "衰减器",
        BenchInstrument.Bert => "BERT",
        _ => Instrument.ToString()
    };

    public string ToolTip => $"M{Module:D2} IN{InputPort:D2} → OUT{OutputPort:D2} [{InstrumentName}] · {ItemId} {ItemName}\n" +
                             $"排队 {QueueMs:F0} ms · 占用 {DurationMs:F0} ms · {Status}";
}

/// <summary>模块甘特行</summary>
public sealed class BenchGanttRow : ObservableObject
{
    public int Module { get; init; }
    public string Name => $"M{Module:D2}";
    public ObservableCollection<OpticalRouteRecord> Segments { get; } = new();
    private BenchModuleState _state = BenchModuleState.Idle;
    public BenchModuleState State { get => _state; set => SetField(ref _state, value); }
    private long _elapsedMs;
    public long ElapsedMs { get => _elapsedMs; set => SetField(ref _elapsedMs, value); }
}

/// <summary>单机台排程运行汇总</summary>
public sealed record BenchRunSummary(
    bool AllPass,
    long TotalMs,
    long SerialBaselineMs,
    double Speedup,
    int ModuleCount,
    int PassCount,
    int FailCount,
    int RouteCount,
    int SwitchCount,
    double AvgInstrumentUtilization,
    double AvgWaitMs);

/// <summary>矩阵开关的一个连接点（行=输入端口 1..32，列=输出端口 0..15）</summary>
public sealed class BenchMatrixCell : ObservableObject
{
    public int Input { get; init; }
    public int Output { get; init; }
    private bool _linked;
    public bool Linked { get => _linked; set => SetField(ref _linked, value); }
    private string _moduleLabel = "";
    /// <summary>当前连接到此格子的模块标签（如 M03）</summary>
    public string ModuleLabel { get => _moduleLabel; set => SetField(ref _moduleLabel, value); }
}
