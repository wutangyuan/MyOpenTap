using System.IO;
using System.Windows;
using OpticalTestWpf.ViewModels;

namespace OpticalTestWpf.Views;

public partial class MainWindow : Window
{
    private readonly MainViewModel _vm;

    public MainWindow()
    {
        InitializeComponent();
        _vm = new MainViewModel();
        DataContext = _vm;

        // 自测模式：dotnet run -- --selftest
        // 依次跑串行 → 并行，验证结果一致、并行更快、甘特时间轴完整、回放播放头可推进。
        // 结果写入临时文件，便于无人工干预时校验。正常双击启动不受影响。
        if (Environment.GetCommandLineArgs().Contains("--selftest"))
            StartSelfTest(_vm);
    }

    private void StartSelfTest(MainViewModel vm)
    {
        Loaded += async (_, _) =>
        {
            await Task.Delay(250);
            var lines = new System.Collections.Generic.List<string>();

            // ---------- 串行基线：选前 2 个模块 ----------
            int initial = vm.SelectedModuleCount;
            vm.DeselectAllCommand.Execute(null);
            int afterDeselect = vm.SelectedModuleCount;
            vm.SelectAllCommand.Execute(null);
            int afterSelect = vm.SelectedModuleCount;
            for (int i = 0; i < vm.Modules.Count; i++)
                vm.Modules[i].IsSelected = i < 2;

            long serialStart = System.Environment.TickCount64;
            vm.StartCommand.Execute(null);
            int guard = 0;
            while (vm.IsRunning && guard++ < 1200) await Task.Delay(100); // 最长 120s
            long serialMs = System.Environment.TickCount64 - serialStart;

            lines.Add($"SERIAL_VERDICT={vm.VerdictText}");
            lines.Add($"SERIAL_TOTAL={vm.TotalTimeText}");
            lines.Add($"SERIAL_WALL_MS={serialMs}");
            lines.Add($"SELECTALL_TEST=initial({initial})-deselect({afterDeselect})-select({afterSelect})");

            // ---------- 并行：同样选前 2 个模块 ----------
            // 关键：必须切到并行 Tab 并强制渲染可视树，让甘特图 ItemsControl
            // 建立 CollectionView。否则后台线程改绑定集合的跨线程异常不会被触发，
            // 自测会漏掉真实操作时才崩溃的 bug。
            ModeTabs.SelectedIndex = 1;
            ModeTabs.UpdateLayout();
            await Task.Delay(120);

            var p = vm.Parallel;
            p.DeselectAllCommand.Execute(null);
            for (int i = 0; i < p.Modules.Count; i++)
                p.Modules[i].IsSelected = i < 2;

            long parStart = System.Environment.TickCount64;
            p.StartCommand.Execute(null);
            guard = 0;
            while (p.IsRunning && guard++ < 1200) await Task.Delay(100);
            long parWall = System.Environment.TickCount64 - parStart;
            ModeTabs.UpdateLayout(); // 强制提交最终几何绑定

            lines.Add($"PARALLEL_VERDICT={p.VerdictText}");
            lines.Add($"PARALLEL_TOTAL={p.TotalTimeText}");
            lines.Add($"PARALLEL_SPEEDUP={p.SpeedupText}");
            lines.Add($"PARALLEL_WALL_MS={parWall}");
            lines.Add($"PARALLEL_ROWS={p.Rows.Count}");
            lines.Add($"PARALLEL_SEGMENTS={p.Rows.Sum(r => r.Segments.Count)}");
            lines.Add($"PARALLEL_UTIL={p.UtilSummary}");
            lines.Add($"PARALLEL_DEVICES={p.Devices.Count}");
            // 校验甘特几何：应存在非零宽度的执行段，否则"显示不全"
            var segs = p.Rows.SelectMany(r => r.Segments).ToList();
            lines.Add($"GANTT_EXEC_SEGS={segs.Count(s => s.Kind == OpticalTestWpf.Models.SegmentKind.Execute)}");
            lines.Add($"GANTT_NONZERO_WIDTH={segs.Count(s => s.VisibleWidthPx > 0)}");
            lines.Add($"GANTT_MAX_LEFT_PX={segs.Count(s => s.LeftPx > 0)}");
            // 跨线程异常哨兵：一旦出现即判定失败
            bool hasThreadBug = p.Logs.Any(l => l.Text.Contains("CollectionView") || l.Text.Contains("并行测试异常"));
            lines.Add($"THREAD_EXCEPTION={(hasThreadBug ? "YES" : "NO")}");
            lines.Add($"REPLAY_READY={p.ReplayReady}");
            lines.Add($"PASS={p.PassCount}");
            lines.Add($"FAIL={p.FailCount}");

            // ---------- 回放验证：重置播放头 → 推进 → 观察裁剪 ----------
            double headBefore = p.PlayheadMs;
            p.RestartReplayCommand.Execute(null);
            await Task.Delay(240); // 让时钟推进若干跳
            double headAfter = p.PlayheadMs;
            p.PauseCommand.Execute(null);
            lines.Add($"REPLAY_HEAD_BEFORE={headBefore:F0}");
            lines.Add($"REPLAY_HEAD_AFTER={headAfter:F0}");
            lines.Add($"REPLAY_ADVANCED={(headAfter > 0 ? "YES" : "NO")}");

            // ---------- 单机台光路切换：切到第 3 个 Tab，选 4 模块验证分时共享 ----------
            ModeTabs.SelectedIndex = 2;
            ModeTabs.UpdateLayout();
            await Task.Delay(120);

            var bench = vm.Bench;
            bench.DeselectAllCommand.Execute(null);
            bench.SelectAllCommand.Execute(null);   // 4 模块全选

            long benchStart = System.Environment.TickCount64;
            bench.StartCommand.Execute(null);
            guard = 0;
            while (bench.IsRunning && guard++ < 1200) await Task.Delay(100);
            long benchWall = System.Environment.TickCount64 - benchStart;
            ModeTabs.UpdateLayout();

            lines.Add($"BENCH_VERDICT={bench.VerdictText}");
            lines.Add($"BENCH_TOTAL={bench.TotalTimeText}");
            lines.Add($"BENCH_SPEEDUP={bench.SpeedupText}");
            lines.Add($"BENCH_WALL_MS={benchWall}");
            lines.Add($"BENCH_SUMMARY={bench.SummaryText}");
            lines.Add($"BENCH_MODULES_SELECTED={bench.SelectedModuleCount}");
            lines.Add($"BENCH_INSTRUMENTS={bench.Instruments.Count}");
            lines.Add($"BENCH_MATRIX_CELLS={bench.Matrix.Count}");
            lines.Add($"BENCH_ROUTES={bench.Routes.Count}");
            lines.Add($"BENCH_ROWS={bench.Rows.Count}");

            // 分时共享验证：每台仪表只服务一个模块，同一仪表路由时间轴不重叠
            var sharedRoutes = bench.Routes.Where(r => r.OutputPort >= 0).ToList();
            int distinctInst = sharedRoutes.Select(r => r.Instrument).Distinct().Count();
            lines.Add($"BENCH_SHARED_ROUTES={sharedRoutes.Count}");
            lines.Add($"BENCH_DISTINCT_INSTRUMENTS={distinctInst}");

            bool overlap = false;
            foreach (var g in sharedRoutes.GroupBy(r => r.Instrument))
            {
                var sorted = g.OrderBy(r => r.StartMs).ToList();
                for (int i = 1; i < sorted.Count; i++)
                    if (sorted[i].StartMs < sorted[i - 1].EndMs - 0.5) { overlap = true; break; }
                if (overlap) break;
            }
            lines.Add($"BENCH_INSTRUMENT_OVERLAP={(overlap ? "YES" : "NO")}");

            // CDR 确实被用到（会话化后为每模块一条「锁一次」的会话段）
            int cdrRoutes = sharedRoutes.Count(r => r.Instrument == OpticalTestWpf.Devices.BenchInstrument.Cdr);
            lines.Add($"BENCH_CDR_ROUTES={cdrRoutes}");
            int cdrSessions = sharedRoutes.Count(r => r.ItemId == "CDR-LOCK");
            lines.Add($"BENCH_CDR_SESSIONS={cdrSessions}");
            int scopeRoutes = sharedRoutes.Count(r => r.Instrument == OpticalTestWpf.Devices.BenchInstrument.Scope);
            lines.Add($"BENCH_SCOPE_ROUTES={scopeRoutes}");

            // 端口合法性：矩阵端口在范围内
            bool badPort = sharedRoutes.Any(r => r.InputPort < 1 || r.InputPort > 32 || r.OutputPort < 0 || r.OutputPort >= 16);
            lines.Add($"BENCH_BAD_PORT={(badPort ? "YES" : "NO")}");

            // 模块独立项（OutputPort=-1）确实存在
            int localSegs = bench.Routes.Count(r => r.OutputPort < 0);
            lines.Add($"BENCH_LOCAL_SEGMENTS={localSegs}");

            // 甘特几何非零宽度校验
            var benchSegs = bench.Rows.SelectMany(r => r.Segments).ToList();
            lines.Add($"BENCH_NONZERO_WIDTH={benchSegs.Count(s => s.VisibleWidthPx > 0)}");

            // 跨线程异常哨兵
            bool benchThreadBug = bench.Logs.Any(l => l.Text.Contains("CollectionView") || l.Text.Contains("排程异常"));
            lines.Add($"BENCH_THREAD_EXCEPTION={(benchThreadBug ? "YES" : "NO")}");

            foreach (var item in vm.AllItems.Where(i => i.ModuleIndex <= 2))
                lines.Add($"ITEM|M{item.ModuleIndex:D2}|{item.Id}|{item.Status}|{item.DisplayValue}");
            foreach (var log in p.Logs.TakeLast(10))
                lines.Add($"LOG|{log.Time:HH:mm:ss.fff}|{log.Level}|{log.Text}");

            var outPath = Path.Combine(Path.GetTempPath(), "optical_selftest_result.txt");
            await using var w = new StreamWriter(outPath, false);
            foreach (var line in lines) await w.WriteLineAsync(line);
        };
    }
}
