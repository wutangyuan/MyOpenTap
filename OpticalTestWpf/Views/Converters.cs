using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using OpticalTestWpf.Devices;
using OpticalTestWpf.Models;

namespace OpticalTestWpf.Views;

internal static class Brushes
{
    public static readonly SolidColorBrush PassBg = Make("#E8F7EE");
    public static readonly SolidColorBrush PassFg = Make("#16A34A");
    public static readonly SolidColorBrush FailBg = Make("#FDECEC");
    public static readonly SolidColorBrush FailFg = Make("#DC2626");
    public static readonly SolidColorBrush RunBg = Make("#FEF3E2");
    public static readonly SolidColorBrush RunFg = Make("#D97706");
    public static readonly SolidColorBrush IdleBg = Make("#F0F2F5");
    public static readonly SolidColorBrush IdleFg = Make("#6B7280");
    public static readonly SolidColorBrush InfoFg = Make("#374151");
    public static readonly SolidColorBrush WarnFg = Make("#D97706");

    private static SolidColorBrush Make(string hex)
    {
        var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex)!);
        b.Freeze();
        return b;
    }
}

public sealed class StatusToBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        return value switch
        {
            TestStatus.Pass => Brushes.PassBg,
            TestStatus.Fail or TestStatus.Error => Brushes.FailBg,
            TestStatus.Running => Brushes.RunBg,
            _ => Brushes.IdleBg
        };
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

public sealed class StatusToTextBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        return value switch
        {
            TestStatus.Pass => Brushes.PassFg,
            TestStatus.Fail or TestStatus.Error => Brushes.FailFg,
            TestStatus.Running => Brushes.RunFg,
            _ => Brushes.IdleFg
        };
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

public sealed class PhaseToBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        return value switch
        {
            PhaseState.Running => Brushes.RunBg,
            PhaseState.Done => Brushes.PassBg,
            _ => Brushes.IdleBg
        };
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

public sealed class LogLevelToBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        return value switch
        {
            LogLevel.Pass => Brushes.PassFg,
            LogLevel.Fail => Brushes.FailFg,
            LogLevel.Warn => Brushes.WarnFg,
            _ => Brushes.InfoFg
        };
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

public sealed class InverseBoolConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is bool b ? !b : true;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => value is bool b ? !b : false;
}

public sealed class BoolToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is bool b && b ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

public sealed class ModuleStateToBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        // parameter = "fg" 取前景色，否则取背景色
        bool fg = parameter as string == "fg";
        return value switch
        {
            ModuleState.Pass => fg ? Brushes.PassFg : Brushes.PassBg,
            ModuleState.Fail => fg ? Brushes.FailFg : Brushes.FailBg,
            ModuleState.Running => fg ? Brushes.RunFg : Brushes.RunBg,
            ModuleState.Selected => fg ? Brushes.InfoFg : Brushes.IdleBg,
            _ => fg ? Brushes.IdleFg : Brushes.IdleBg
        };
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>模块未选中时降低勾选卡片透明度</summary>
public sealed class ModuleStateToOpacityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is ModuleState state && state == ModuleState.Idle ? 0.55 : 1.0;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>bool → 强调色/普通色（瓶颈标红）</summary>
public sealed class BoolToAccentBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is bool b && b ? Brushes.FailFg : Brushes.InfoFg;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>毫秒数值 → "X.Xs" 时间轴标签</summary>
public sealed class MsLabelConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is double d ? $"{d / 1000.0:F1}s" : value is int i ? $"{i / 1000.0:F1}s" : "0s";

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>播放头像素位置 → 左外边距（Thickness），用于甘特图竖线定位</summary>
public sealed class LeftMarginConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        double px = value is double d ? d : 0;
        return new Thickness(px, 0, 0, 0);
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>
/// 甘特色块背景：按"段种类 + 是否独占资源 + 类别"着色。
/// 排队=浅灰斜纹色；执行=按类别区分，独占设备更深。
/// </summary>
public sealed class GanttSegmentToBrushConverter : IValueConverter
{
    private static readonly SolidColorBrush WaitBrush = Make("#D7DBE2");
    private static readonly SolidColorBrush InitBrush = Make("#94A3B8");
    private static readonly SolidColorBrush TxSharedBrush = Make("#2563EB");   // 示波器/OSA：深蓝
    private static readonly SolidColorBrush TxLocalBrush = Make("#60A5FA");    // 功率计：浅蓝
    private static readonly SolidColorBrush RxBrush = Make("#0D9488");         // BERT：青
    private static readonly SolidColorBrush DdmBrush = Make("#16A34A");        // DDM：绿
    private static readonly SolidColorBrush FailBrush = Make("#DC2626");

    private static SolidColorBrush Make(string hex)
    {
        var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex)!);
        b.Freeze();
        return b;
    }

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is not GanttSegment seg) return WaitBrush;
        if (seg.Kind == SegmentKind.Wait) return WaitBrush;
        if (seg.Status == TestStatus.Fail || seg.Status == TestStatus.Error) return FailBrush;
        return seg.Category switch
        {
            "初始化" => InitBrush,
            "TX" => seg.Resource == ResourceClass.Shared ? TxSharedBrush : TxLocalBrush,
            "RX" => RxBrush,
            "DDM" => DdmBrush,
            _ => InitBrush
        };
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>甘特段前景（文字）色：排队段用深色，其余白色</summary>
public sealed class GanttSegmentToForegroundConverter : IValueConverter
{
    private static readonly SolidColorBrush Dark = Make("#475569");
    private static readonly SolidColorBrush White = Make("#FFFFFF");
    private static SolidColorBrush Make(string hex)
    {
        var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex)!);
        b.Freeze();
        return b;
    }
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is GanttSegment seg && seg.Kind == SegmentKind.Wait ? Dark : White;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>产线工位状态颜色（parameter="fg" 取前景色）</summary>
public sealed class StationStateToBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        bool fg = parameter as string == "fg";
        return value switch
        {
            StationState.Pass => fg ? Brushes.PassFg : Brushes.PassBg,
            StationState.Fail => fg ? Brushes.FailFg : Brushes.FailBg,
            StationState.Running or StationState.Queued => fg ? Brushes.RunFg : Brushes.RunBg,
            StationState.Selected => fg ? Brushes.InfoFg : Brushes.IdleBg,
            _ => fg ? Brushes.IdleFg : Brushes.IdleBg
        };
    }
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>工位未选中时降低透明度</summary>
public sealed class StationStateToOpacityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is StationState state && state == StationState.Idle ? 0.5 : 1.0;
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>路由段背景：排队=灰，DCA 执行=深蓝，工位独立=浅蓝，失败=红</summary>
public sealed class RouteRecordToBrushConverter : IValueConverter
{
    private static readonly SolidColorBrush QueueBrush = Make("#C9CFD8");
    private static readonly SolidColorBrush DcaBrush = Make("#2563EB");
    private static readonly SolidColorBrush LocalBrush = Make("#93C5FD");
    private static readonly SolidColorBrush FailBrush = Make("#DC2626");
    private static SolidColorBrush Make(string hex)
    {
        var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex)!);
        b.Freeze();
        return b;
    }
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is not RouteRecord r) return QueueBrush;
        if (r.Status is TestStatus.Fail or TestStatus.Error) return FailBrush;
        return r.Dca >= 0 ? DcaBrush : LocalBrush;
    }
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>矩阵格子：已连接=绿，空闲=浅灰</summary>
public sealed class LinkToBrushConverter : IValueConverter
{
    private static readonly SolidColorBrush LinkedBrush = Make("#16A34A");
    private static readonly SolidColorBrush FreeBrush = Make("#E8ECF1");
    private static SolidColorBrush Make(string hex)
    {
        var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex)!);
        b.Freeze();
        return b;
    }
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is true ? LinkedBrush : FreeBrush;
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>int? DCA 端口 → 显示文本（null 显示占位符）</summary>
public sealed class NullableDcaToTextConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is int d ? $"DCA-{d:D2}" : "—";
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

// ==================== 单机台光路切换页转换器 ====================

/// <summary>单机台模块状态 → 徽章背景/前景色</summary>
public sealed class BenchModuleStateToBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        bool fg = parameter as string == "fg";
        return value switch
        {
            BenchModuleState.Pass => fg ? Brushes.PassFg : Brushes.PassBg,
            BenchModuleState.Fail => fg ? Brushes.FailFg : Brushes.FailBg,
            BenchModuleState.Running or BenchModuleState.Queued => fg ? Brushes.RunFg : Brushes.RunBg,
            BenchModuleState.Selected => fg ? Brushes.InfoFg : Brushes.IdleBg,
            _ => fg ? Brushes.IdleFg : Brushes.IdleBg
        };
    }
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>单机台模块未选中时降低透明度</summary>
public sealed class BenchModuleStateToOpacityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is BenchModuleState state && state == BenchModuleState.Idle ? 0.5 : 1.0;
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>共享仪表种类 → 状态色（各仪表不同色便于区分光路）</summary>
public sealed class BenchInstrumentToBrushConverter : IValueConverter
{
    private static readonly SolidColorBrush Scope = Make("#2563EB");
    private static readonly SolidColorBrush Osa = Make("#0891B2");
    private static readonly SolidColorBrush Cdr = Make("#7C3AED");
    private static readonly SolidColorBrush Voa = Make("#D97706");
    private static readonly SolidColorBrush Bert = Make("#DB2777");
    private static readonly SolidColorBrush Idle = Make("#E8ECF1");
    private static SolidColorBrush Make(string hex)
    {
        var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex)!);
        b.Freeze();
        return b;
    }
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is not BenchInstrument inst) return Idle;
        return inst switch
        {
            BenchInstrument.Scope => Scope,
            BenchInstrument.Osa => Osa,
            BenchInstrument.Cdr => Cdr,
            BenchInstrument.Voa => Voa,
            BenchInstrument.Bert => Bert,
            _ => Idle
        };
    }
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>光路段背景：排队=灰，本地独立项=浅蓝，各共享仪表按种类着色，失败=红</summary>
public sealed class OpticalRouteToBrushConverter : IValueConverter
{
    private static readonly SolidColorBrush Queue = Make("#C9CFD8");
    private static readonly SolidColorBrush Local = Make("#BFDBFE");
    private static readonly SolidColorBrush Scope = Make("#2563EB");
    private static readonly SolidColorBrush Osa = Make("#0891B2");
    private static readonly SolidColorBrush Cdr = Make("#7C3AED");
    private static readonly SolidColorBrush Voa = Make("#EA580C");
    private static readonly SolidColorBrush Bert = Make("#DB2777");
    private static readonly SolidColorBrush Fail = Make("#DC2626");
    private static SolidColorBrush Make(string hex)
    {
        var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex)!);
        b.Freeze();
        return b;
    }
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is not OpticalRouteRecord r) return Queue;
        if (r.Status is TestStatus.Fail or TestStatus.Error) return Fail;
        if (r.OutputPort < 0) return Local;
        return r.Instrument switch
        {
            BenchInstrument.Scope => Scope,
            BenchInstrument.Osa => Osa,
            BenchInstrument.Cdr => Cdr,
            BenchInstrument.Voa => Voa,
            BenchInstrument.Bert => Bert,
            _ => Queue
        };
    }
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>光路段前景文字：深色背景用白字，浅色（本地项）用深字</summary>
public sealed class OpticalRouteToForegroundConverter : IValueConverter
{
    private static readonly SolidColorBrush White = Make("#FFFFFF");
    private static readonly SolidColorBrush Dark = Make("#1E293B");
    private static SolidColorBrush Make(string hex)
    {
        var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex)!);
        b.Freeze();
        return b;
    }
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is OpticalRouteRecord r && r.OutputPort < 0 ? Dark : White;
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>int? 服务模块 → 显示文本</summary>
public sealed class NullableModuleToTextConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is int m ? $"M{m:D2}" : "空闲";
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
