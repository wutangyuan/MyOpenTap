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

/// <summary>
/// 单机台光路切换排程页 ViewModel：4 模块勾选 + 32×16 矩阵可视化 +
/// 5 台仪表状态 + 动态光路路由日志 + 4 行可回放甘特时间轴。
/// </summary>
public sealed class BenchViewModel : INotifyPropertyChanged
{
    private readonly BenchScheduler _scheduler;
    private CancellationTokenSource? _cts;
    private readonly DispatcherTimer _clock;

    private bool _isRunning;
    private bool _replayReady;
    private bool _isPlaying;
    private double _playheadMs;
    private double _speed = 1;
    private string _statusText = "就绪 · 勾选模块后启动光路排程";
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

    public ObservableCollection<BenchModuleSlot> Modules { get; }
    public ObservableCollection<SharedInstrumentSlot> Instruments { get; }
    public ObservableCollection<BenchGanttRow> Rows { get; } = new();
    public ObservableCollection<OpticalRouteRecord> Routes { get; } = new();
    public ObservableCollection<RunLog> Logs { get; } = new();
    /// <summary>矩阵 32×16 格子（输入端口外层，输出端口内层）</summary>
    public ObservableCollection<BenchMatrixCell> Matrix { get; } = new();

    public ICommand StartCommand { get; }
    public ICommand StopCommand { get; }
    public ICommand SelectAllCommand { get; }
    public ICommand DeselectAllCommand { get; }
    public ICommand PlayCommand { get; }
    public ICommand PauseCommand { get; }
    public ICommand RestartReplayCommand { get; }
    public ICommand SetSpeedCommand { get; }

    public BenchViewModel()
    {
        IBenchDeviceSet devices = new SimBenchDeviceSet(4, 32, 16);
        _scheduler = new BenchScheduler(devices);

        Modules = new ObservableCollection<BenchModuleSlot>(_scheduler.Modules);
        Instruments = new ObservableCollection<SharedInstrumentSlot>(_scheduler.Instruments);

        // 构建 32×16 矩阵格子
        for (int input = 1; input <= devices.MatrixInputs; input++)
            for (int output = 0; output < devices.MatrixOutputs; output++)
                Matrix.Add(new BenchMatrixCell { Input = input, Output = output });

        foreach (var s in Modules)
            s.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(BenchModuleSlot.IsSelected))
                {
                    OnPropertyChanged(nameof(SelectedModuleCount));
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
            SetCell(rec, true);
        });
        _scheduler.RouteFinished += rec => OnUi(() =>
        {
            if (rec.OutputPort >= 0)
            {
                SetCell(rec, false);
                RecomputeGeometry();
            }
        });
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

    private void SetCell(OpticalRouteRecord rec, bool linked)
    {
        var cell = Matrix.FirstOrDefault(c => c.Input == rec.InputPort && c.Output == rec.OutputPort);
        if (cell is null) return;
        cell.Linked = linked;
        cell.ModuleLabel = linked ? $"M{rec.Module:D2}" : "";
    }

    private void SetAll(bool selected)
    {
        if (IsRunning) return;
        foreach (var s in Modules) s.IsSelected = selected;
        CommandManager.InvalidateRequerySuggested();
    }

    private void OnUi(Action action)
    {
        var app = Application.Current;
        if (app is null) { action(); return; }
        if (app.Dispatcher.CheckAccess()) action();
        else app.Dispatcher.Invoke(action);
    }

    private bool CanStart => !IsRunning && SelectedModuleCount > 0;
    public int SelectedModuleCount => Modules.Count(s => s.IsSelected);
    public string QueueText => $"待排程 {SelectedModuleCount} 模块 · 共享 5 台光路仪表";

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
            PlayheadMs = Math.Min(TimelineSpanMs, Environment.TickCount64 - _runStartTicks);
        else if (IsPlaying)
        {
            PlayheadMs += 40 * _speed;
            if (PlayheadMs >= TimelineSpanMs) { PlayheadMs = TimelineSpanMs; IsPlaying = false; }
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
            foreach (var rec in row.Segments)
            {
                rec.LeftPx = rec.StartMs * px;
                rec.FullWidthPx = Math.Max(1.5, rec.DurationMs * px);
                rec.VisibleWidthPx = Math.Clamp(PlayheadMs - rec.StartMs, 0, rec.DurationMs) * px;
            }
    }

    private async void Start()
    {
        if (!CanStart) return;
        var selected = Modules.Where(s => s.IsSelected).Select(s => s.Index).ToArray();

        Rows.Clear(); Routes.Clear(); Logs.Clear();
        foreach (var c in Matrix) { c.Linked = false; c.ModuleLabel = ""; }
        VerdictText = "—"; TotalTimeText = "总耗时 —"; SpeedupText = "加速比 —"; SummaryText = "—";
        IsPlaying = false; ReplayReady = false; PlayheadMs = 0;
        TimelineSpanMs = 15000;
        IsRunning = true;
        _runStartTicks = Environment.TickCount64;
        StatusText = $"正在排程 {selected.Length} 个模块…";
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

    private void OnCompleted(BenchRunSummary sum)
    {
        _clock.Stop();
        IsPlaying = false;
        ReplayReady = true;
        PlayheadMs = sum.TotalMs;
        TimelineSpanMs = Math.Max(1000, sum.TotalMs * 1.02);

        VerdictText = sum.AllPass ? "PASS" : "FAIL";
        TotalTimeText = $"总耗时 {sum.TotalMs / 1000.0:F1} s（{sum.TotalMs} ms）";
        SpeedupText = $"加速比 {sum.Speedup:F2}×";
        SummaryText = $"光路路由 {sum.RouteCount} 次 · 开关切换 {sum.SwitchCount} 次 · 仪表均利用率 {sum.AvgInstrumentUtilization:F0}% · 平均排队 {sum.AvgWaitMs:F0} ms";
        StatusText = sum.AllPass
            ? $"排程完成 · {sum.PassCount} 项通过 · {sum.ModuleCount} 模块全部就绪"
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
