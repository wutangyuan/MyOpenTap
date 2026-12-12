using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using OpticalTestWpf.Devices;
using OpticalTestWpf.Models;
using OpticalTestWpf.Services;

namespace OpticalTestWpf.ViewModels;

/// <summary>矩阵开关的一个连接点视图（行=工位，列=DCA端口）</summary>
public sealed class MatrixCell : INotifyPropertyChanged
{
    public int Station { get; init; }
    public int Dca { get; init; }
    private bool _linked;
    public bool Linked
    {
        get => _linked;
        set { if (_linked != value) { _linked = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Linked))); } }
    }
    public string ToolTip => Linked ? $"S{Station:D2} → DCA-{Dca:D2} 已连接" : $"S{Station:D2} × DCA-{Dca:D2} 空闲";
    public event PropertyChangedEventHandler? PropertyChanged;
}

/// <summary>
/// 产线级排程页 ViewModel：32 工位勾选 + 32×8 矩阵可视化 + 8 DCA 状态
/// + 动态路由日志 + 可回放时间轴。
/// </summary>
public sealed class ProductionViewModel : INotifyPropertyChanged
{
    private readonly ProductionScheduler _scheduler;
    private CancellationTokenSource? _cts;
    private readonly DispatcherTimer _clock;

    private bool _isRunning;
    private bool _replayReady;
    private bool _isPlaying;
    private double _playheadMs;
    private double _speed = 1;
    private string _statusText = "就绪 · 勾选工位后启动软件排程";
    private string _verdictText = "—";
    private string _totalTimeText = "总耗时 —";
    private string _speedupText = "加速比 —";
    private string _summaryText = "—";

    private const double GanttWidthPx = 1000;
    private double _timelineSpanMs = 15000;
    private long _runStartTicks;

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    public ObservableCollection<StationSlot> Stations { get; }
    public ObservableCollection<DcaSlot> Dcas { get; }
    public ObservableCollection<StationGanttRow> Rows { get; } = new();
    public ObservableCollection<RouteRecord> Routes { get; } = new();
    public ObservableCollection<RunLog> Logs { get; } = new();

    /// <summary>矩阵 32×8 的格子（按行优先：station 外层，dca 内层）</summary>
    public ObservableCollection<MatrixCell> Matrix { get; } = new();

    public ICommand StartCommand { get; }
    public ICommand StopCommand { get; }
    public ICommand SelectAllCommand { get; }
    public ICommand DeselectAllCommand { get; }
    public ICommand PlayCommand { get; }
    public ICommand PauseCommand { get; }
    public ICommand RestartReplayCommand { get; }
    public ICommand SetSpeedCommand { get; }

    public ProductionViewModel()
    {
        IProductionDeviceSet devices = new SimProductionDeviceSet(32, 8);
        _scheduler = new ProductionScheduler(devices);

        Stations = new ObservableCollection<StationSlot>(_scheduler.Stations);
        Dcas = new ObservableCollection<DcaSlot>(_scheduler.Dcas);

        // 构建矩阵格子
        foreach (var st in Stations)
            foreach (var dca in Dcas)
                Matrix.Add(new MatrixCell { Station = st.Index, Dca = dca.Index });

        foreach (var s in Stations)
            s.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(StationSlot.IsSelected))
                {
                    OnPropertyChanged(nameof(SelectedStationCount));
                    OnPropertyChanged(nameof(CanStart));
                    OnPropertyChanged(nameof(QueueText));
                    CommandManager.InvalidateRequerySuggested();
                }
            };

        _scheduler.Log += log => OnUi(() =>
        {
            Logs.Add(log);
            while (Logs.Count > 600) Logs.RemoveAt(0);
        });
        _scheduler.RowAdded += row => OnUi(() => Rows.Add(row));
        _scheduler.RouteAdded += rec => OnUi(() =>
        {
            Routes.Add(rec);
            var cell = Matrix.FirstOrDefault(c => c.Station == rec.Station && c.Dca == rec.Dca);
            if (cell is not null) cell.Linked = true;
        });
        _scheduler.RouteFinished += rec => OnUi(() =>
        {
            if (rec.Dca >= 0)
            {
                var cell = Matrix.FirstOrDefault(c => c.Station == rec.Station && c.Dca == rec.Dca);
                if (cell is not null) cell.Linked = false;
                RecomputeGeometry();
            }
        });
        _scheduler.StationChanged += _ => OnUi(() => { /* 属性本身已通知 */ });
        _scheduler.Completed += sum => OnUi(() => OnCompleted(sum));

        StartCommand = new RelayCommand(_ => Start(), _ => CanStart);
        StopCommand = new RelayCommand(_ => Stop(), _ => IsRunning);
        SelectAllCommand = new RelayCommand(_ => SetAll(true), _ => !IsRunning);
        DeselectAllCommand = new RelayCommand(_ => SetAll(false), _ => !IsRunning);
        PlayCommand = new RelayCommand(_ => Play(), _ => ReplayReady && !IsPlaying);
        PauseCommand = new RelayCommand(_ => Pause(), _ => IsPlaying);
        RestartReplayCommand = new RelayCommand(_ => RestartReplay(), _ => ReplayReady);
        SetSpeedCommand = new RelayCommand(p => SetSpeed(p), _ => ReplayReady);

        _clock = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(40) };
        _clock.Tick += ClockTick;
    }

    private void SetAll(bool selected)
    {
        if (IsRunning) return;
        foreach (var s in Stations) s.IsSelected = selected;
        CommandManager.InvalidateRequerySuggested();
    }

    private void OnUi(Action action)
    {
        var app = Application.Current;
        if (app is null) { action(); return; }
        if (app.Dispatcher.CheckAccess()) action();
        else app.Dispatcher.Invoke(action);
    }

    private bool CanStart => !IsRunning && SelectedStationCount > 0;
    public int SelectedStationCount => Stations.Count(s => s.IsSelected);
    public string QueueText => $"待排程 {SelectedStationCount} 工位 · {SelectedStationCount * 8} 次 DCA 路由";

    public bool IsRunning
    {
        get => _isRunning;
        private set
        {
            if (SetField(ref _isRunning, value))
            {
                OnPropertyChanged(nameof(CanStart));
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    public string StatusText { get => _statusText; private set => SetField(ref _statusText, value); }
    public string VerdictText { get => _verdictText; private set => SetField(ref _verdictText, value); }
    public string TotalTimeText { get => _totalTimeText; private set => SetField(ref _totalTimeText, value); }
    public string SpeedupText { get => _speedupText; private set => SetField(ref _speedupText, value); }
    public string SummaryText { get => _summaryText; private set => SetField(ref _summaryText, value); }

    // ==== 甘特时钟 ====
    public bool ReplayReady { get => _replayReady; private set => SetField(ref _replayReady, value); }
    public bool IsPlaying { get => _isPlaying; private set => SetField(ref _isPlaying, value); }

    public double PlayheadMs
    {
        get => _playheadMs;
        set
        {
            if (SetField(ref _playheadMs, value))
            {
                OnPropertyChanged(nameof(PlayheadSec));
                OnPropertyChanged(nameof(PlayheadPx));
                RecomputeGeometry();
            }
        }
    }
    public double PlayheadSec => _playheadMs / 1000.0;
    /// <summary>播放头在甘特图上的像素位置（供竖线定位）</summary>
    public double PlayheadPx => _playheadMs * PxPerMs;

    public double TimelineSpanMs
    {
        get => _timelineSpanMs;
        private set
        {
            if (SetField(ref _timelineSpanMs, value))
            {
                OnPropertyChanged(nameof(PxPerMs));
                OnPropertyChanged(nameof(PlayheadPx));
                OnPropertyChanged(nameof(Tick0));
                OnPropertyChanged(nameof(Tick1));
                OnPropertyChanged(nameof(Tick2));
                OnPropertyChanged(nameof(Tick3));
                OnPropertyChanged(nameof(Tick4));
                RecomputeGeometry();
            }
        }
    }
    public double PxPerMs => GanttWidthPx / Math.Max(1, TimelineSpanMs);
    public string Tick0 => "0s";
    public string Tick1 => $"{TimelineSpanMs * 0.25 / 1000:F1}s";
    public string Tick2 => $"{TimelineSpanMs * 0.50 / 1000:F1}s";
    public string Tick3 => $"{TimelineSpanMs * 0.75 / 1000:F1}s";
    public string Tick4 => $"{TimelineSpanMs / 1000:F1}s";

    private void ClockTick(object? sender, EventArgs e)
    {
        if (IsRunning)
        {
            // 实时模式：播放头跟随真实墙钟
            PlayheadMs = Math.Min(TimelineSpanMs, Environment.TickCount64 - _runStartTicks);
        }
        else if (IsPlaying)
        {
            PlayheadMs += 40 * _speed;
            if (PlayheadMs >= TimelineSpanMs)
            {
                PlayheadMs = TimelineSpanMs;
                IsPlaying = false;
            }
        }
    }

    private void Play() { if (ReplayReady) IsPlaying = true; }
    private void Pause() => IsPlaying = false;
    private void RestartReplay() { PlayheadMs = 0; IsPlaying = true; }
    private void SetSpeed(object? p) { if (double.TryParse(p?.ToString(), out var v)) _speed = v; }

    private void RecomputeGeometry()
    {
        double px = PxPerMs;
        foreach (var row in Rows)
        {
            foreach (var rec in row.Segments)
            {
                double left = rec.StartMs * px;
                double full = Math.Max(1.5, rec.DurationMs * px);
                double visible = Math.Clamp(PlayheadMs - rec.StartMs, 0, rec.DurationMs) * px;
                rec.LeftPx = left;
                rec.FullWidthPx = full;
                rec.VisibleWidthPx = visible;
            }
        }
    }

    private async void Start()
    {
        if (!CanStart) return;
        var selected = Stations.Where(s => s.IsSelected).Select(s => s.Index).ToArray();

        Rows.Clear(); Routes.Clear(); Logs.Clear();
        foreach (var c in Matrix) c.Linked = false;
        VerdictText = "—"; TotalTimeText = "总耗时 —"; SpeedupText = "加速比 —"; SummaryText = "—";
        IsPlaying = false; ReplayReady = false; PlayheadMs = 0;
        TimelineSpanMs = 15000;
        IsRunning = true;
        _runStartTicks = Environment.TickCount64;
        StatusText = $"正在排程 {selected.Length} 个工位…";
        _clock.Start();

        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        long serialBaseline = (long)(Benchmark.SerialMsPerModule * selected.Length);

        try
        {
            await _scheduler.RunAsync(selected, serialBaseline, _cts.Token);
        }
        catch (Exception ex)
        {
            Logs.Add(new RunLog(DateTime.Now, LogLevel.Fail, $"排程未处理异常：{ex.Message}"));
            VerdictText = "ERROR";
        }
        finally
        {
            _clock.Stop();
            IsRunning = false;
            _cts?.Dispose();
            _cts = null;
        }
    }

    private void Stop()
    {
        _cts?.Cancel();
        StatusText = "正在中止…";
    }

    private void OnCompleted(ProductionRunSummary sum)
    {
        _clock.Stop();
        IsPlaying = false;
        ReplayReady = true;
        PlayheadMs = sum.TotalMs;
        TimelineSpanMs = Math.Max(1000, sum.TotalMs * 1.02);

        VerdictText = sum.AllPass ? "PASS" : "FAIL";
        TotalTimeText = $"总耗时 {sum.TotalMs / 1000.0:F1} s（{sum.TotalMs} ms）";
        SpeedupText = $"加速比 {sum.Speedup:F2}×";
        SummaryText = $"路由 {sum.RouteCount} 次 · 开关切换 {sum.SwitchCount} 次 · DCA 均利用率 {sum.AvgDcaUtilization:F0}% · 平均排队 {sum.AvgWaitMs:F0} ms";
        StatusText = sum.AllPass
            ? $"排程完成 · {sum.PassCount} 项通过 · {sum.StationCount} 工位全部就绪"
            : $"排程完成 · {sum.FailCount} 项失败";
        RecomputeGeometry();
    }

    private bool SetField<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        OnPropertyChanged(name);
        return true;
    }
}
