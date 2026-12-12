using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Data;
using System.Windows.Input;
using OpticalTestWpf.Devices;
using OpticalTestWpf.Models;
using OpticalTestWpf.Services;

namespace OpticalTestWpf.ViewModels;

public sealed class MainViewModel : INotifyPropertyChanged
{
    private readonly TestEngine _engine;
    private CancellationTokenSource? _cts;
    private bool _isRunning;
    private string _statusText = "就绪";
    private string _verdictText = "—";
    private string _totalTimeText = "总耗时 —";
    private int _progress;
    private long _startTicks;

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    public ObservableCollection<ModuleSlot> Modules { get; }
    public ObservableCollection<TestPhase> Phases { get; }
    /// <summary>全部模块的全部测试项（引擎侧数据源）</summary>
    public ObservableCollection<TestItem> AllItems { get; }
    /// <summary>列表视图：仅显示勾选模块且尚未全部重置前的项</summary>
    public ICollectionView ItemsView { get; }
    public ObservableCollection<RunLog> Logs { get; } = new();

    public ICommand StartCommand { get; }
    public ICommand StopCommand { get; }
    public ICommand SelectAllCommand { get; }
    public ICommand DeselectAllCommand { get; }

    /// <summary>并行测试页（独立的设备集与引擎，互不干扰）</summary>
    public ParallelViewModel Parallel { get; }
    /// <summary>单机台光路切换页（4 模块 × 32×16 矩阵 × 5 台共享仪表分时）</summary>
    public BenchViewModel Bench { get; }

    public MainViewModel()
    {
        IDeviceSet devices = new SimDeviceSet();
        _engine = new TestEngine(devices);
        Parallel = new ParallelViewModel();
        Bench = new BenchViewModel();

        Modules = new ObservableCollection<ModuleSlot>(_engine.Modules);
        Phases = new ObservableCollection<TestPhase>(_engine.Phases);
        AllItems = new ObservableCollection<TestItem>(_engine.Items);

        // 列表视图按"已勾选模块"过滤
        ItemsView = CollectionViewSource.GetDefaultView(AllItems);
        ItemsView.Filter = obj => obj is TestItem item &&
            Modules.Any(m => m.Index == item.ModuleIndex && m.IsSelected);

        // 勾选变化 → 刷新列表、统计、命令可用状态
        foreach (var m in Modules)
            m.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(ModuleSlot.IsSelected))
                {
                    ItemsView.Refresh();
                    OnPropertyChanged(nameof(VisibleItemCount));
                    OnPropertyChanged(nameof(SelectedModuleCount));
                    OnPropertyChanged(nameof(TotalText));
                    OnPropertyChanged(nameof(PassCount));
                    OnPropertyChanged(nameof(FailCount));
                    OnPropertyChanged(nameof(CanStart));
                    CommandManager.InvalidateRequerySuggested();
                }
            };

        // 引擎事件可能来自任意线程，统一封送回 UI 线程再更新可观察集合/属性。
        _engine.ModuleStarted += module => OnUi(() =>
        {
            StatusText = $"正在测试：{module.Name}（{module.Serial}）";
        });
        _engine.ModuleFinished += module => OnUi(() =>
        {
            // 当前模块统计即时反映到顶部
            OnPropertyChanged(nameof(PassCount));
            OnPropertyChanged(nameof(FailCount));
            UpdateProgress();
        });
        _engine.ItemStarted += item => OnUi(() =>
        {
            StatusText = $"正在执行：M{item.ModuleIndex:D2} {item.Id} {item.Name}";
        });
        _engine.ItemFinished += _ => OnUi(UpdateProgress);
        _engine.Log += log => OnUi(() =>
        {
            Logs.Add(log);
            while (Logs.Count > 500) Logs.RemoveAt(0);
        });
        _engine.Completed += pass => OnUi(() =>
        {
            long totalMs = Environment.TickCount64 - _startTicks;
            TotalTimeText = $"总耗时 {totalMs / 1000.0:F1} s（{totalMs} ms）";
            // 写入串行基准，供并行页计算加速比
            int n = SelectedModuleCount;
            if (n > 0 && pass)
                Benchmark.SerialMsPerModule = totalMs * 1.0 / n;

            VerdictText = pass ? "PASS" : "FAIL";
            StatusText = pass ? $"测试完成 · 全部通过 · {TotalTimeText}" : $"测试完成 · 存在失败项 · {TotalTimeText}";
            IsRunning = false;
        });

        StartCommand = new RelayCommand(_ => Start(), _ => CanStart);
        StopCommand = new RelayCommand(_ => Stop(), _ => IsRunning);
        SelectAllCommand = new RelayCommand(_ => SetAllModulesSelected(true), _ => !IsRunning);
        DeselectAllCommand = new RelayCommand(_ => SetAllModulesSelected(false), _ => !IsRunning);
    }

    /// <summary>全选 / 取消全选；测试中锁定避免中途改状态</summary>
    private void SetAllModulesSelected(bool selected)
    {
        if (IsRunning) return;
        foreach (var module in Modules)
            module.IsSelected = selected;
        CommandManager.InvalidateRequerySuggested();
    }

    /// <summary>把动作封送回 UI 线程执行；已在 UI 线程则直接执行。</summary>
    private static void OnUi(Action action)
    {
        var app = Application.Current;
        if (app is null) { action(); return; }
        if (app.Dispatcher.CheckAccess()) action();
        else app.Dispatcher.Invoke(action);
    }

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

    /// <summary>至少勾选一个模块且当前未在运行时允许启动</summary>
    public bool CanStart => !IsRunning && SelectedModuleCount > 0;

    public int SelectedModuleCount => Modules.Count(m => m.IsSelected);
    public int VisibleItemCount => AllItems.Count(i =>
        Modules.Any(m => m.Index == i.ModuleIndex && m.IsSelected));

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

    public int Progress
    {
        get => _progress;
        private set => SetField(ref _progress, value);
    }

    public string TotalText => $"{VisibleItemCount} 项 / {SelectedModuleCount} 模块";
    public int PassCount => AllItems.Count(i => i.Status == TestStatus.Pass &&
        Modules.Any(m => m.Index == i.ModuleIndex && m.IsSelected));
    public int FailCount => AllItems.Count(i => i.Status is TestStatus.Fail or TestStatus.Error &&
        Modules.Any(m => m.Index == i.ModuleIndex && m.IsSelected));

    /// <summary>
    /// 启动测试。直接在 UI 线程 await 引擎（引擎 IO 全为 Task.Delay，不阻塞界面），
    /// 保证事件回调回到 UI 线程，避免跨线程修改 ObservableCollection。
    /// </summary>
    private async void Start()
    {
        if (!CanStart) return;

        var selected = Modules.Where(m => m.IsSelected).Select(m => m.Index).ToArray();

        Logs.Clear();
        VerdictText = "—";
        TotalTimeText = "总耗时 —";
        Progress = 0;
        UpdateProgress();
        IsRunning = true;
        _startTicks = Environment.TickCount64;
        StatusText = $"准备测试 {selected.Length} 个模块…";

        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        var token = _cts.Token;

        try
        {
            await _engine.RunAsync(selected, token);
        }
        catch (Exception ex)
        {
            Logs.Add(new RunLog(DateTime.Now, LogLevel.Fail, $"流程未处理异常：{ex.Message}"));
            VerdictText = "ERROR";
            StatusText = "测试异常终止";
        }
        finally
        {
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

    private void UpdateProgress()
    {
        if (AllItems.Count == 0) return;
        var visible = AllItems.Where(i => Modules.Any(m => m.Index == i.ModuleIndex && m.IsSelected)).ToList();
        if (visible.Count == 0) { Progress = 0; return; }
        int done = visible.Count(i => i.Status is TestStatus.Pass or TestStatus.Fail or TestStatus.Error);
        Progress = (int)(done * 100.0 / visible.Count);
        OnPropertyChanged(nameof(PassCount));
        OnPropertyChanged(nameof(FailCount));
    }

    private bool SetField<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        OnPropertyChanged(name);
        return true;
    }
}

/// <summary>轻量 ICommand 实现</summary>
public sealed class RelayCommand : ICommand
{
    private readonly Action<object?> _execute;
    private readonly Func<object?, bool> _canExecute;

    public RelayCommand(Action<object?> execute, Func<object?, bool>? canExecute = null)
    {
        _execute = execute;
        _canExecute = canExecute ?? (_ => true);
    }

    public event EventHandler? CanExecuteChanged
    {
        add => CommandManager.RequerySuggested += value;
        remove => CommandManager.RequerySuggested -= value;
    }

    public bool CanExecute(object? parameter) => _canExecute(parameter);
    public void Execute(object? parameter) => _execute(parameter);
}
