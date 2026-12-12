using System.Collections.ObjectModel;
using OpticalTestWpf.Devices;

namespace OpticalTestWpf.Models;

/// <summary>产线工位运行状态</summary>
public enum StationState
{
    Idle,       // 未勾选
    Selected,   // 已勾选待测试
    Queued,     // 测试任务已入中心队列
    Running,    // 测试中
    Pass,
    Fail
}

/// <summary>产线工位槽位（默认 32 个），供勾选框与状态显示绑定</summary>
public sealed class StationSlot : ObservableObject
{
    public int Index { get; init; }
    public string Name => $"S{Index:D2}";
    public string Serial => $"SIM-{Index:D2}-ER4";

    private bool _isSelected = true;
    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (SetField(ref _isSelected, value) &&
                State is not (StationState.Running or StationState.Queued or StationState.Pass or StationState.Fail))
                State = value ? StationState.Selected : StationState.Idle;
        }
    }

    private StationState _state = StationState.Selected;
    public StationState State
    {
        get => _state;
        set => SetField(ref _state, value);
    }

    /// <summary>当前正在为它服务的 DCA 端口；null=未在占用共享仪表</summary>
    private int? _servingDca;
    public int? ServingDca
    {
        get => _servingDca;
        set => SetField(ref _servingDca, value);
    }

    private string _currentItem = "";
    public string CurrentItem
    {
        get => _currentItem;
        set => SetField(ref _currentItem, value);
    }

    private int _passCount;
    public int PassCount { get => _passCount; set => SetField(ref _passCount, value); }

    private int _failCount;
    public int FailCount { get => _failCount; set => SetField(ref _failCount, value); }

    private long _waitMs;
    /// <summary>累计排队等待共享仪表的时长</summary>
    public long WaitMs { get => _waitMs; set => SetField(ref _waitMs, value); }

    private long _elapsedMs;
    public long ElapsedMs { get => _elapsedMs; set => SetField(ref _elapsedMs, value); }

    public string Summary => State switch
    {
        StationState.Idle => "未选",
        StationState.Selected => "待测试",
        StationState.Queued => "排队中…",
        StationState.Running => ServingDca is int d ? $"DCA-{d:D2}" : "测试中…",
        StationState.Pass => $"PASS {PassCount}",
        StationState.Fail => $"FAIL {FailCount}",
        _ => ""
    };
}

/// <summary>共享仪表（DCA）状态</summary>
public sealed class DcaSlot : ObservableObject
{
    public int Index { get; init; }
    public string Name => $"DCA-{Index:D2}";
    public string DeviceId { get; init; } = "";

    private int? _servingStation;
    public int? ServingStation
    {
        get => _servingStation;
        set => SetField(ref _servingStation, value);
    }

    private string _currentItem = "";
    public string CurrentItem { get => _currentItem; set => SetField(ref _currentItem, value); }

    private long _busyMs;
    public long BusyMs { get => _busyMs; set { if (SetField(ref _busyMs, value)) OnPropertyChanged(nameof(UtilizationPct)); } }

    private double _spanMs = 1;
    public double SpanMs { get => _spanMs; set { if (SetField(ref _spanMs, value)) OnPropertyChanged(nameof(UtilizationPct)); } }

    private int _jobCount;
    public int JobCount { get => _jobCount; set => SetField(ref _jobCount, value); }

    public double UtilizationPct => SpanMs <= 0 ? 0 : Math.Min(100, BusyMs * 100.0 / SpanMs);
    public bool IsBusy => ServingStation is not null;
}

/// <summary>一次光路路由记录（工位 → 仪表），供甘特时间轴与回放使用</summary>
public sealed class RouteRecord : ObservableObject
{
    public int Station { get; init; }
    public int Dca { get; init; }
    public string ItemId { get; init; } = "";
    public string ItemName { get; init; } = "";
    public InstrumentKind Instrument { get; init; }

    private double _startMs;
    public double StartMs { get => _startMs; set => SetField(ref _startMs, value); }
    private double _durationMs;
    public double DurationMs { get => _durationMs; set => SetField(ref _durationMs, value); }
    public double EndMs => StartMs + DurationMs;

    private double _queueMs;
    /// <summary>排队等待时长</summary>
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

    public string ToolTip => $"S{Station:D2} → DCA-{Dca:D2} · {ItemId} {ItemName}\n" +
                             $"排队 {QueueMs:F0} ms · 占用 {DurationMs:F0} ms · {Status}";
}

/// <summary>工位甘特行</summary>
public sealed class StationGanttRow : ObservableObject
{
    public int Station { get; init; }
    public string Name => $"S{Station:D2}";
    public ObservableCollection<RouteRecord> Segments { get; } = new();
    private StationState _state = StationState.Idle;
    public StationState State { get => _state; set => SetField(ref _state, value); }
    private long _elapsedMs;
    public long ElapsedMs { get => _elapsedMs; set => SetField(ref _elapsedMs, value); }
}

/// <summary>产线排程运行汇总</summary>
public sealed record ProductionRunSummary(
    bool AllPass,
    long TotalMs,
    long SerialBaselineMs,
    double Speedup,
    int StationCount,
    int PassCount,
    int FailCount,
    int RouteCount,
    int SwitchCount,
    double AvgDcaUtilization,
    double AvgWaitMs);

/// <summary>矩阵连接快照（供界面矩阵视图绑定）</summary>
public sealed record MatrixLink(int Station, int Dca, string ItemId)
{
    public string Label => $"S{Station:D2}→{Dca:D2}";
}
