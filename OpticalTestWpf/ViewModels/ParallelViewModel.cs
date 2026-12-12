using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;
using OpticalTestWpf.Devices;
using OpticalTestWpf.Models;
using OpticalTestWpf.Services;

namespace OpticalTestWpf.ViewModels;

/// <summary>
/// 并行测试页 ViewModel。
/// 时钟分两种模式：
///  1) 运行模式：DispatcherTimer 跟随引擎真实墙钟 → 甘特色块实时推进；
///  2) 回放模式：测试结束后，播放头可在 [0, TotalMs] 内播放/暂停/拖动/变速，
///     色块按播放头裁剪重演。
/// </summary>
public sealed class ParallelViewModel : INotifyPropertyChanged
{
    private readonly ParallelTestEngine _engine;
    private CancellationTokenSource? _cts;
    private readonly DispatcherTimer _clock;

    private bool _isRunning;
    private bool _replayReady;   // 测试结束、可回放
    private bool _isPlaying;     // 回放进行中
    private double _playheadMs;
    private double _totalMs = 1;
    private double _speed = 1;
    private string _statusText = "就绪 · 勾选模块后开始并行测试";
    private string _verdictText = "—";
    private string _totalTimeText = "总耗时 —";
    private string _speedupText = "加速比 —";
    private string _utilSummary = "—";

    // 甘特图横轴显示宽度（像素）与时间轴上限（ms）
    private const double GanttWidthPx = 1000;
    private double _timelineSpanMs = 15000;

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    public ObservableCollection<ModuleSlot> Modules { get; }
    public ObservableCollection<TestPhase> Phases { get; }
    public ObservableCollection<TestItem> AllItems { get; }
    public ICollectionView ItemsView { get; }
    public ObservableCollection<GanttRow> Rows { get; } = new();
    public ObservableCollection<DeviceUsage> Devices { get; } = new();
    public ObservableCollection<RunLog> Logs { get; } = new();

    public ICommand StartCommand { get; }
    public ICommand StopCommand { get; }
    public ICommand SelectAllCommand { get; }
    public ICommand DeselectAllCommand { get; }
    public ICommand PlayCommand { get; }
    public ICommand PauseCommand { get; }
    public ICommand RestartReplayCommand { get; }
    public ICommand SetSpeedCommand { get; }

    public ParallelViewModel()
    {
        IDeviceSet devices = new SimDeviceSet();
        _engine = new ParallelTestEngine(devices);

        Modules = new ObservableCollection<ModuleSlot>(_engine.Modules);
        Phases = new ObservableCollection<TestPhase>(_engine.Phases);
        AllItems = new ObservableCollection<TestItem>(_engine.Items);

        ItemsView = CollectionViewSource.GetDefaultView(AllItems);
        ItemsView.Filter = obj => obj is TestItem item &&
            Modules.Any(m => m.Index == item.ModuleIndex && m.IsSelected);

        foreach (var m in Modules)
            m.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(ModuleSlot.IsSelected))
                {
                    ItemsView.Refresh();
                    OnPropertyChanged(nameof(VisibleItemCount));
                    OnPropertyChanged(nameof(SelectedModuleCount));
                    OnPropertyChanged(nameof(TotalText));
                    CommandManager.InvalidateRequerySuggested();
                }
            };

        _engine.Log += log => OnUi(() =>
        {
            Logs.Add(log);
            while (Logs.Count > 600) Logs.RemoveAt(0);
        });
        _engine.RowAdded += row => OnUi(() =>
        {
            Rows.Add(row);
            ApplyGeometryToRow(row);
        });
        _engine.SegmentAdded += seg => OnUi(() => ApplyGeometryToSegment(seg));
        _engine.SegmentFinished += seg => OnUi(() => ApplyGeometryToSegment(seg));
        _engine.ModuleStarted += m => OnUi(() => StatusText = $"并行测试中：{m.Name}");
        _engine.ItemFinished += _ => OnUi(() =>
        {
            OnPropertyChanged(nameof(PassCount));
            OnPropertyChanged(nameof(FailCount));
        });
        _engine.Completed += summary => OnUi(() => OnCompleted(summary));

        StartCommand = new RelayCommand(_ => Start(), _ => CanStart);
        StopCommand = new RelayCommand(_ => Stop(), _ => IsRunning);
        SelectAllCommand = new RelayCommand(_ => SetAllModulesSelected(true), _ => !IsRunning);
        DeselectAllCommand = new RelayCommand(_ => SetAllModulesSelected(false), _ => !IsRunning);
        PlayCommand = new RelayCommand(_ => Play(), _ => ReplayReady && !IsPlaying && PlayheadMs < TotalMs - 1);
        PauseCommand = new RelayCommand(_ => Pause(), _ => IsPlaying);
        RestartReplayCommand = new RelayCommand(_ => RestartReplay(), _ => ReplayReady);
        SetSpeedCommand = new RelayCommand(p => SetSpeed(p), _ => true);

        // 40ms 一跳：运行跟随真实时钟，回放按倍速推进
        _clock = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(40) };
        _clock.Tick += ClockTick;
    }

    private void SetAllModulesSelected(bool selected)
    {
        if (IsRunning) return;
        foreach (var module in Modules) module.IsSelected = selected;
        CommandManager.InvalidateRequerySuggested();
    }

    private static void OnUi(Action action)
    {
        var app = Application.Current;
        if (app is null) { action(); return; }
        if (app.Dispatcher.CheckAccess()) action();
        else app.Dispatcher.Invoke(action);
    }

    // ==================== 属性 ====================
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

    public bool CanStart => !IsRunning && SelectedModuleCount > 0;
    public bool ReplayReady
    {
        get => _replayReady;
        private set
        {
            if (SetField(ref _replayReady, value)) CommandManager.InvalidateRequerySuggested();
        }
    }

    public bool IsPlaying
    {
        get => _isPlaying;
        private set
        {
            if (SetField(ref _isPlaying, value)) CommandManager.InvalidateRequerySuggested();
        }
    }

    public int SelectedModuleCount => Modules.Count(m => m.IsSelected);
    public int VisibleItemCount => AllItems.Count(i =>
        Modules.Any(m => m.Index == i.ModuleIndex && m.IsSelected));
    public string TotalText => $"{VisibleItemCount} 项 / {SelectedModuleCount} 模块";

    public string StatusText
    {
        get => _statusText;
        private set => SetField(ref _statusText, value);
    }
    public string VerdictText
    {
        get => _verdictText;
        private set => SetField(ref _verdictText, value);
    }
    public string TotalTimeText
    {
        get => _totalTimeText;
        private set => SetField(ref _totalTimeText, value);
    }
    public string SpeedupText
    {
        get => _speedupText;
        private set => SetField(ref _speedupText, value);
    }
    public string UtilSummary
    {
        get => _utilSummary;
        private set => SetField(ref _utilSummary, value);
    }

    /// <summary>播放头（ms），0..TotalMs。运行时跟随真实时钟，回放时手动/播放推进。</summary>
    public double PlayheadMs
    {
        get => _playheadMs;
        set
        {
            if (SetField(ref _playheadMs, value))
            {
                RefreshAllGeometry();
                OnPropertyChanged(nameof(PlayheadPx));
                OnPropertyChanged(nameof(PlayheadSec));
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    public double TotalMs
    {
        get => _totalMs;
        private set => SetField(ref _totalMs, value);
    }

    public double Speed
    {
        get => _speed;
        private set
        {
            if (SetField(ref _speed, value))
                OnPropertyChanged(nameof(SpeedLabel));
        }
    }
    public string SpeedLabel => $"{Speed:F0}×";

    /// <summary>时间轴上限（ms），决定像素/时间换算比例</summary>
    public double TimelineSpanMs
    {
        get => _timelineSpanMs;
        private set
        {
            if (SetField(ref _timelineSpanMs, value))
            {
                OnPropertyChanged(nameof(PxPerMs));
                OnPropertyChanged(nameof(Tick0));
                OnPropertyChanged(nameof(Tick1));
                OnPropertyChanged(nameof(Tick2));
                OnPropertyChanged(nameof(Tick3));
                OnPropertyChanged(nameof(Tick4));
                // 时间轴缩放变化后必须按新比例重算所有色块几何，
                // 否则色块仍停在旧比例下的位置（挤在左侧、显示不全）。
                RefreshAllGeometry();
            }
        }
    }

    // 时间轴刻度文本（0 / ¼ / ½ / ¾ / 满）
    public string Tick0 => "0s";
    public string Tick1 => $"{TimelineSpanMs * 0.25 / 1000:F1}s";
    public string Tick2 => $"{TimelineSpanMs * 0.50 / 1000:F1}s";
    public string Tick3 => $"{TimelineSpanMs * 0.75 / 1000:F1}s";
    public string Tick4 => $"{TimelineSpanMs / 1000:F1}s";

    public double PxPerMs => GanttWidthPx / Math.Max(1, TimelineSpanMs);
    public double PlayheadPx => PlayheadMs * PxPerMs;
    public double PlayheadSec => PlayheadMs / 1000.0;

    public int PassCount => AllItems.Count(i => i.Status == TestStatus.Pass &&
        Modules.Any(m => m.Index == i.ModuleIndex && m.IsSelected));
    public int FailCount => AllItems.Count(i => i.Status is TestStatus.Fail or TestStatus.Error &&
        Modules.Any(m => m.Index == i.ModuleIndex && m.IsSelected));

    // ==================== 启动 / 中止 ====================
    private void Start()
    {
        if (!CanStart) return;

        var selected = Modules.Where(m => m.IsSelected).Select(m => m.Index).ToArray();
        long baseline = (long)Math.Max(1000, Benchmark.SerialMsPerModule * selected.Length);

        Logs.Clear();
        Rows.Clear();
        Devices.Clear();
        foreach (var row in _engine.Rows) { /* no-op: engine rebuilds bag in Run */ }
        VerdictText = "—";
        TotalTimeText = "总耗时 —";
        SpeedupText = "加速比 —";
        UtilSummary = "—";
        StatusText = $"准备并行测试 {selected.Length} 个模块…";
        ReplayReady = false;
        IsPlaying = false;

        // 时间轴按串行基线定标（并行必然更短，色块都落在窗口内）
        TimelineSpanMs = baseline * 1.02;
        TotalMs = TimelineSpanMs;
        PlayheadMs = 0;
        OnPropertyChanged(nameof(PxPerMs));

        _cts?.Dispose();
        _cts = new CancellationTokenSource();

        IsRunning = true;
        _engineStartTime = Environment.TickCount64;
        _clock.Start();
        _ = RunEngineAsync(selected, baseline, _cts.Token);
    }

    private long _engineStartTime;

    private async Task RunEngineAsync(int[] selected, long baseline, CancellationToken token)
    {
        try
        {
            await _engine.RunAsync(selected, baseline, token);
        }
        catch (Exception ex)
        {
            Logs.Add(new RunLog(DateTime.Now, LogLevel.Fail, $"并行流程未处理异常：{ex.Message}"));
            VerdictText = "ERROR";
        }
        finally
        {
            // 由 Completed 事件负责收尾状态
        }
    }

    private void Stop()
    {
        _cts?.Cancel();
        StatusText = "正在中止…";
    }

    // ==================== 时钟 ====================
    private void ClockTick(object? sender, EventArgs e)
    {
        if (IsRunning)
        {
            // 运行模式：播放头跟随真实墙钟
            var elapsed = Environment.TickCount64 - _engineStartTime;
            PlayheadMs = Math.Min(elapsed, TimelineSpanMs);
        }
        else if (IsPlaying)
        {
            // 回放模式：按倍速推进（40ms × speed）
            PlayheadMs = Math.Min(TotalMs, PlayheadMs + 40 * Speed);
            if (PlayheadMs >= TotalMs - 0.5)
            {
                IsPlaying = false;
                StatusText = "回放结束 · 可拖动时间轴重新观看";
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    private void OnCompleted(ParallelRunSummary summary)
    {
        IsRunning = false;
        IsPlaying = false;
        _clock.Stop();

        VerdictText = summary.AllPass ? "PASS" : "FAIL";
        StatusText = summary.AllPass
            ? $"并行测试完成 · {summary.ModuleCount} 模块全部通过"
            : $"并行测试完成 · {summary.FailCount} 项失败";
        TotalTimeText = $"总耗时 {summary.TotalMs / 1000.0:F1} s";
        SpeedupText = $"加速比 {summary.Speedup:F2}×";

        // 收尾：播放头落在真实总时长，并把时间轴收紧到实际时长便于回放观察
        TotalMs = Math.Max(1, summary.TotalMs);
        TimelineSpanMs = Math.Max(TotalMs, 1000);
        PlayheadMs = TotalMs;
        // 显式按最终时间轴重算一次：不依赖 PlayheadMs setter 的副作用
        // （若播放头已等于终值，setter 不会触发，几何将停留在旧比例）。
        RefreshAllGeometry();
        OnPropertyChanged(nameof(PxPerMs));

        foreach (var usage in _engine.BuildDeviceUsages(TotalMs)) Devices.Add(usage);
        var scope = Devices.FirstOrDefault(d => d.Instrument == InstrumentKind.Oscilloscope);
        UtilSummary = scope is null ? "—" : $"示波器利用率 {scope.UtilizationPct:F0}%";

        ReplayReady = true;
        OnPropertyChanged(nameof(PassCount));
        OnPropertyChanged(nameof(FailCount));
        CommandManager.InvalidateRequerySuggested();
    }

    // ==================== 回放控制 ====================
    private void Play()
    {
        if (!ReplayReady) return;
        if (PlayheadMs >= TotalMs - 1) PlayheadMs = 0; // 播完后再点从头开始
        IsPlaying = true;
        StatusText = $"回放中 · {Speed:F0}×";
        _clock.Start();
    }

    private void Pause()
    {
        IsPlaying = false;
        StatusText = "回放已暂停 · 可拖动时间轴";
    }

    private void RestartReplay()
    {
        if (!ReplayReady) return;
        PlayheadMs = 0;
        IsPlaying = true;
        StatusText = $"回放中 · {Speed:F0}×";
        _clock.Start();
    }

    private void SetSpeed(object? p)
    {
        if (p is null) return;
        if (double.TryParse(p.ToString(), out var v) && v is >= 0.5 and <= 8)
            Speed = v;
        if (IsPlaying) StatusText = $"回放中 · {Speed:F0}×";
    }

    // ==================== 甘特几何 ====================
    private void ApplyGeometryToRow(GanttRow row)
    {
        foreach (var seg in row.Segments) ApplyGeometryToSegment(seg);
    }

    private void ApplyGeometryToSegment(GanttSegment seg)
    {
        double px = PxPerMs;
        seg.LeftPx = seg.StartMs * px;
        seg.FullWidthPx = Math.Max(2, seg.DurationMs * px);
        double elapsed = PlayheadMs - seg.StartMs;
        seg.VisibleWidthPx = elapsed <= 0 ? 0 : Math.Min(seg.DurationMs, elapsed) * px;
    }

    private void RefreshAllGeometry()
    {
        foreach (var row in Rows)
            foreach (var seg in row.Segments)
                ApplyGeometryToSegment(seg);
    }

    private bool SetField<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        OnPropertyChanged(name);
        return true;
    }
}
