using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;
using ProvodkaNG.Desktop.Services;

namespace ProvodkaNG.Desktop.Controls;

/// <summary>
/// Real-time dual-trace oscilloscope rendering raw ADC samples vs FIR-filtered output.
/// Supports human-readable AC/DC voltage readouts (В / мВ / мкВ / нВ), cyclic overwrite sweep
/// (non-scrolling) or classic scrolling ribbon, AC/DC coupling, RAW/КИХ trace toggles, and manual/auto scale.
/// </summary>
public sealed class OscilloscopeControl : Control
{
    public static readonly StyledProperty<double[]?> RawSamplesProperty =
        AvaloniaProperty.Register<OscilloscopeControl, double[]?>(nameof(RawSamples));

    public static readonly StyledProperty<double[]?> FilteredSamplesProperty =
        AvaloniaProperty.Register<OscilloscopeControl, double[]?>(nameof(FilteredSamples));

    public static readonly StyledProperty<bool> OverflowFlagProperty =
        AvaloniaProperty.Register<OscilloscopeControl, bool>(nameof(OverflowFlag));

    public static readonly StyledProperty<long> TotalSamplesReceivedProperty =
        AvaloniaProperty.Register<OscilloscopeControl, long>(nameof(TotalSamplesReceived));

    public static readonly StyledProperty<bool> IsDarkThemeProperty =
        AvaloniaProperty.Register<OscilloscopeControl, bool>(nameof(IsDarkTheme), true);

    public static readonly StyledProperty<int> GainIndexProperty =
        AvaloniaProperty.Register<OscilloscopeControl, int>(nameof(GainIndex), 0);

    public static readonly StyledProperty<double> SampleRateHzProperty =
        AvaloniaProperty.Register<OscilloscopeControl, double>(nameof(SampleRateHz), 250.0);

    public static readonly StyledProperty<OscilloscopeSweepMode> SweepModeProperty =
        AvaloniaProperty.Register<OscilloscopeControl, OscilloscopeSweepMode>(
            nameof(SweepMode), OscilloscopeSweepMode.Cyclic);

    public static readonly StyledProperty<int> SweepWriteIndexProperty =
        AvaloniaProperty.Register<OscilloscopeControl, int>(nameof(SweepWriteIndex), 0);

    public static readonly StyledProperty<int> SweepFilledCountProperty =
        AvaloniaProperty.Register<OscilloscopeControl, int>(nameof(SweepFilledCount), 0);

    public static readonly StyledProperty<OscilloscopeDisplayUnit> DisplayUnitProperty =
        AvaloniaProperty.Register<OscilloscopeControl, OscilloscopeDisplayUnit>(
            nameof(DisplayUnit), OscilloscopeDisplayUnit.Volts);

    public static readonly StyledProperty<OscilloscopeCoupling> CouplingProperty =
        AvaloniaProperty.Register<OscilloscopeControl, OscilloscopeCoupling>(
            nameof(Coupling), OscilloscopeCoupling.Ac);

    public static readonly StyledProperty<bool> ShowRawTraceProperty =
        AvaloniaProperty.Register<OscilloscopeControl, bool>(nameof(ShowRawTrace), true);

    public static readonly StyledProperty<bool> ShowFilteredTraceProperty =
        AvaloniaProperty.Register<OscilloscopeControl, bool>(nameof(ShowFilteredTrace), true);

    public static readonly StyledProperty<bool> ShowGridProperty =
        AvaloniaProperty.Register<OscilloscopeControl, bool>(nameof(ShowGrid), true);

    public static readonly StyledProperty<bool> DivideByPgaProperty =
        AvaloniaProperty.Register<OscilloscopeControl, bool>(nameof(DivideByPga), true);

    public static readonly StyledProperty<double> ManualRangeVoltsProperty =
        AvaloniaProperty.Register<OscilloscopeControl, double>(nameof(ManualRangeVolts), 0.0);

    public static readonly StyledProperty<double> FullScaleVoltsProperty =
        AvaloniaProperty.Register<OscilloscopeControl, double>(
            nameof(FullScaleVolts), OscilloscopeVoltageFormatter.AdcReferenceVolts);

    public static readonly StyledProperty<bool> IsFrozenProperty =
        AvaloniaProperty.Register<OscilloscopeControl, bool>(nameof(IsFrozen), false);

    static OscilloscopeControl()
    {
        AffectsRender<OscilloscopeControl>(
            RawSamplesProperty,
            FilteredSamplesProperty,
            OverflowFlagProperty,
            TotalSamplesReceivedProperty,
            IsDarkThemeProperty,
            GainIndexProperty,
            SampleRateHzProperty,
            SweepModeProperty,
            SweepWriteIndexProperty,
            SweepFilledCountProperty,
            DisplayUnitProperty,
            CouplingProperty,
            ShowRawTraceProperty,
            ShowFilteredTraceProperty,
            ShowGridProperty,
            DivideByPgaProperty,
            ManualRangeVoltsProperty,
            FullScaleVoltsProperty,
            IsFrozenProperty);
    }

    public OscilloscopeControl()
    {
        MinHeight = 140;
        ClipToBounds = true;
        ActualThemeVariantChanged += (_, _) => InvalidateVisual();
    }

    public double[]? RawSamples
    {
        get => GetValue(RawSamplesProperty);
        set => SetValue(RawSamplesProperty, value);
    }

    public double[]? FilteredSamples
    {
        get => GetValue(FilteredSamplesProperty);
        set => SetValue(FilteredSamplesProperty, value);
    }

    public bool OverflowFlag
    {
        get => GetValue(OverflowFlagProperty);
        set => SetValue(OverflowFlagProperty, value);
    }

    public long TotalSamplesReceived
    {
        get => GetValue(TotalSamplesReceivedProperty);
        set => SetValue(TotalSamplesReceivedProperty, value);
    }

    public bool IsDarkTheme
    {
        get => GetValue(IsDarkThemeProperty);
        set => SetValue(IsDarkThemeProperty, value);
    }

    public int GainIndex
    {
        get => GetValue(GainIndexProperty);
        set => SetValue(GainIndexProperty, value);
    }

    public double SampleRateHz
    {
        get => GetValue(SampleRateHzProperty);
        set => SetValue(SampleRateHzProperty, value);
    }

    public OscilloscopeSweepMode SweepMode
    {
        get => GetValue(SweepModeProperty);
        set => SetValue(SweepModeProperty, value);
    }

    public int SweepWriteIndex
    {
        get => GetValue(SweepWriteIndexProperty);
        set => SetValue(SweepWriteIndexProperty, value);
    }

    public int SweepFilledCount
    {
        get => GetValue(SweepFilledCountProperty);
        set => SetValue(SweepFilledCountProperty, value);
    }

    public OscilloscopeDisplayUnit DisplayUnit
    {
        get => GetValue(DisplayUnitProperty);
        set => SetValue(DisplayUnitProperty, value);
    }

    public OscilloscopeCoupling Coupling
    {
        get => GetValue(CouplingProperty);
        set => SetValue(CouplingProperty, value);
    }

    public bool ShowRawTrace
    {
        get => GetValue(ShowRawTraceProperty);
        set => SetValue(ShowRawTraceProperty, value);
    }

    public bool ShowFilteredTrace
    {
        get => GetValue(ShowFilteredTraceProperty);
        set => SetValue(ShowFilteredTraceProperty, value);
    }

    public bool ShowGrid
    {
        get => GetValue(ShowGridProperty);
        set => SetValue(ShowGridProperty, value);
    }

    public bool DivideByPga
    {
        get => GetValue(DivideByPgaProperty);
        set => SetValue(DivideByPgaProperty, value);
    }

    public double ManualRangeVolts
    {
        get => GetValue(ManualRangeVoltsProperty);
        set => SetValue(ManualRangeVoltsProperty, value);
    }

    public double FullScaleVolts
    {
        get => GetValue(FullScaleVoltsProperty);
        set => SetValue(FullScaleVoltsProperty, value);
    }

    public bool IsFrozen
    {
        get => GetValue(IsFrozenProperty);
        set => SetValue(IsFrozenProperty, value);
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);

        double w = Bounds.Width;
        double h = Bounds.Height;
        if (w < 40 || h < 40)
            return;

        bool dark = IsSet(IsDarkThemeProperty) ? IsDarkTheme : ActualThemeVariant != ThemeVariant.Light;
        var bg = new SolidColorBrush(dark ? Color.Parse("#090D12") : Color.Parse("#FFFFFF"));
        var gridPen = new Pen(new SolidColorBrush(dark ? Color.Parse("#1E293B") : Color.Parse("#E2E8F0")), 1.0);
        var zeroPen = new Pen(new SolidColorBrush(dark ? Color.Parse("#334155") : Color.Parse("#94A3B8")), 1.2);
        var rawColor = dark ? Color.Parse("#38BDF8") : Color.Parse("#0284C7");
        var firColor = dark ? Color.Parse("#F59E0B") : Color.Parse("#D97706");
        var rawPen = new Pen(new SolidColorBrush(rawColor), 1.35);
        var rawOldPen = new Pen(new SolidColorBrush(Color.FromArgb(135, rawColor.R, rawColor.G, rawColor.B)), 1.15);
        var firPen = new Pen(new SolidColorBrush(firColor), 1.85);
        var firOldPen = new Pen(new SolidColorBrush(Color.FromArgb(145, firColor.R, firColor.G, firColor.B)), 1.5);
        var cursorPen = new Pen(new SolidColorBrush(dark ? Color.Parse("#22D3EE") : Color.Parse("#0EA5E9")), 1.4);
        var mutedBrush = new SolidColorBrush(dark ? Color.Parse("#94A3B8") : Color.Parse("#475569"));
        var axisBrush = new SolidColorBrush(dark ? Color.Parse("#64748B") : Color.Parse("#64748B"));

        context.FillRectangle(bg, new Rect(0, 0, w, h));

        const double topMargin = 22.0;
        const double bottomMargin = 6.0;
        double plotHeight = Math.Max(20.0, h - topMargin - bottomMargin);
        double midY = topMargin + plotHeight * 0.5;

        if (ShowGrid)
        {
            for (int i = 1; i < 8; i++)
            {
                double x = w * i / 8.0;
                context.DrawLine(gridPen, new Point(x, topMargin), new Point(x, h - bottomMargin));
            }
            for (int j = 1; j < 4; j++)
            {
                double y = topMargin + plotHeight * j / 4.0;
                context.DrawLine(j == 2 ? zeroPen : gridPen, new Point(0, y), new Point(w, y));
            }
        }
        else
        {
            context.DrawLine(zeroPen, new Point(0, midY), new Point(w, midY));
        }

        double[]? raw = RawSamples;
        double[]? fir = FilteredSamples;
        int len = Math.Max(raw?.Length ?? 0, fir?.Length ?? 0);
        int validCount = IsSet(SweepFilledCountProperty)
            ? Math.Clamp(SweepFilledCount, 0, len)
            : len;
        bool isCyclic = SweepMode == OscilloscopeSweepMode.Cyclic;
        int validStart = (!isCyclic && validCount < len) ? (len - validCount) : 0;

        bool tracesIdentical = AreTracesIdentical(raw, fir, validStart, validCount);
        bool drawRaw = ShowRawTrace && raw is { Length: >= 2 };
        bool drawFir = ShowFilteredTrace && fir is { Length: >= 2 };

        (double rawMean, double rawAcPeak, double rawDcPeak) = ComputeStats(raw, validStart, validCount);
        (double firMean, double firAcPeak, double firDcPeak) = ComputeStats(fir, validStart, validCount);

        double autoSpan = Coupling == OscilloscopeCoupling.Ac
            ? Math.Max(1.0, Math.Max(drawRaw ? rawAcPeak : 0.0, drawFir ? firAcPeak : 0.0))
            : Math.Max(1.0, Math.Max(drawRaw ? rawDcPeak : 0.0, drawFir ? firDcPeak : 0.0));

        if (!drawRaw && !drawFir)
        {
            autoSpan = Math.Max(1.0, Coupling == OscilloscopeCoupling.Ac ? rawAcPeak : rawDcPeak);
        }

        double fsVolts = FullScaleVolts;
        double manualCounts = ManualRangeVolts > 0.0
            ? OscilloscopeVoltageFormatter.VoltsToCounts(ManualRangeVolts, GainIndex, DivideByPga, fsVolts)
            : 0.0;
        double span = manualCounts > 0.0 ? manualCounts : autoSpan;

        double rawOffset = Coupling == OscilloscopeCoupling.Ac ? rawMean : 0.0;
        double firOffset = Coupling == OscilloscopeCoupling.Ac ? firMean : 0.0;

        if (validCount >= 2 && len >= 2)
        {
            if (isCyclic)
            {
                int writeIdx = Math.Clamp(SweepWriteIndex, 0, len - 1);
                int eraseGap = Math.Clamp(len / 48, 6, 32);

                if (drawRaw && !(drawFir && tracesIdentical))
                {
                    DrawCyclicTrace(context, raw!, rawOffset, len, validCount, writeIdx, eraseGap, w, topMargin, plotHeight, span, rawPen, rawOldPen);
                }

                if (drawFir)
                {
                    DrawCyclicTrace(context, fir!, firOffset, len, validCount, writeIdx, eraseGap, w, topMargin, plotHeight, span, firPen, firOldPen);
                }

                double cursorX = (double)writeIdx / (len - 1) * w;
                context.DrawLine(cursorPen, new Point(cursorX, topMargin), new Point(cursorX, h - bottomMargin));
            }
            else
            {
                int scrollEnd = len - 1;
                if (drawRaw && !(drawFir && tracesIdentical))
                {
                    DrawScrollTrace(context, raw!, rawOffset, validStart, scrollEnd, w, topMargin, plotHeight, span, rawPen);
                }

                if (drawFir)
                {
                    DrawScrollTrace(context, fir!, firOffset, validStart, scrollEnd, w, topMargin, plotHeight, span, firPen);
                }
            }
        }

        // Left Y-axis scale ticks in human-readable Volts or ADC counts
        var axisTypeface = new Typeface("Consolas", FontStyle.Normal, FontWeight.Normal);
        if (TotalSamplesReceived > 0 && validCount > 0)
        {
            string topTick = OscilloscopeVoltageFormatter.FormatSignedValue(span, DisplayUnit, GainIndex, DivideByPga, fsVolts);
            string midTick = Coupling == OscilloscopeCoupling.Ac
                ? "0"
                : OscilloscopeVoltageFormatter.FormatSignedValue(0.0, DisplayUnit, GainIndex, DivideByPga, fsVolts);
            string botTick = OscilloscopeVoltageFormatter.FormatSignedValue(-span, DisplayUnit, GainIndex, DivideByPga, fsVolts);

            DrawAxisLabel(context, topTick, new Point(6, topMargin + 2), axisTypeface, axisBrush);
            DrawAxisLabel(context, midTick, new Point(6, midY - 12), axisTypeface, axisBrush);
            DrawAxisLabel(context, botTick, new Point(6, h - bottomMargin - 13), axisTypeface, axisBrush);
        }

        // Top info bar with human-readable AC/DC voltages, trace state, PGA gain, and sweep mode
        var typeface = new Typeface("Consolas", FontStyle.Normal, FontWeight.SemiBold);
        string info;
        if (TotalSamplesReceived > 0 && validCount > 0)
        {
            string traceTag = (drawRaw, drawFir, tracesIdentical) switch
            {
                (true, true, true) => "Вход = Фильтр",
                (true, true, false) => "Вход (голуб.) + Фильтр (янт.)",
                (true, false, _) => "Вход (голуб.)",
                (false, true, _) => "Фильтр (янт.)",
                _ => "Каналы скрыты"
            };

            double reportedAc = drawRaw ? rawAcPeak : firAcPeak;
            double reportedDc = drawRaw ? rawMean : firMean;
            string acText = OscilloscopeVoltageFormatter.PadFixedReadout(
                OscilloscopeVoltageFormatter.FormatAmplitude(reportedAc, DisplayUnit, GainIndex, DivideByPga, fsVolts));
            string dcText = OscilloscopeVoltageFormatter.PadFixedReadout(
                OscilloscopeVoltageFormatter.FormatSignedValue(reportedDc, DisplayUnit, GainIndex, DivideByPga, fsVolts));
            string modeTag = isCyclic ? "Цикл" : "Лента";
            string coupTag = Coupling == OscilloscopeCoupling.Ac ? "AC" : "DC";
            string pgaTag = DisplayUnit == OscilloscopeDisplayUnit.Volts
                ? (DivideByPga ? $"×{OscilloscopeVoltageFormatter.GetPgaGainFactor(GainIndex)}" : "АЦП")
                : "АЦП";
            string scaleTag = ManualRangeVolts > 0.0
                ? $"±{OscilloscopeVoltageFormatter.FormatVolts(ManualRangeVolts)}"
                : "Авто";
            double fs = SampleRateHz > 1.0 ? SampleRateHz : 250.0;
            double winSec = len > 0 ? len / fs : 0.0;

            info = $"{traceTag} | AC {acText}  DC {dcText} | {coupTag} • {modeTag} • {pgaTag} • {scaleTag} • {winSec:0.0}с (ПКМ — настройки)";
        }
        else
        {
            info = "Ожидание сигнала с УСО32 / .smp...  (ПКМ по заголовку или графику — настройки)";
        }

        var legendText = new FormattedText(
            info,
            CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            typeface,
            11.0,
            mutedBrush);
        context.DrawText(legendText, new Point(8, 4));

        double rightBadgeX = w - 8;
        if (OverflowFlag)
        {
            rightBadgeX = DrawRightBadge(context, "ПЕРЕПОЛНЕНИЕ АЦП", Color.Parse("#DC2626"), rightBadgeX);
        }

        if (IsFrozen)
        {
            DrawRightBadge(context, "ПАУЗА", Color.Parse("#D97706"), rightBadgeX);
        }
    }

    private static double DrawRightBadge(DrawingContext context, string text, Color bgColor, double rightEdgeX)
    {
        var alarmBg = new SolidColorBrush(bgColor);
        var alarmText = new FormattedText(
            text,
            CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            new Typeface("Consolas", FontStyle.Normal, FontWeight.Bold),
            10.5,
            Brushes.White);

        double badgeW = alarmText.Width + 12;
        double rx = Math.Max(8, rightEdgeX - badgeW);
        context.FillRectangle(alarmBg, new Rect(rx, 2, badgeW, alarmText.Height + 4));
        context.DrawText(alarmText, new Point(rx + 6, 4));
        return rx - 6;
    }

    private static void DrawAxisLabel(DrawingContext context, string text, Point pos, Typeface typeface, IBrush brush)
    {
        var ft = new FormattedText(
            text,
            CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            typeface,
            10.0,
            brush);
        context.DrawText(ft, pos);
    }

    private static bool AreTracesIdentical(double[]? raw, double[]? fir, int startIdx, int validCount)
    {
        if (raw is null || fir is null)
            return false;

        int maxLen = Math.Min(raw.Length, fir.Length);
        int start = Math.Clamp(startIdx, 0, maxLen);
        int end = Math.Clamp(start + validCount, start, maxLen);
        int n = end - start;
        if (n <= 0)
            return true;

        int stride = Math.Max(1, n / 64);
        for (int i = start; i < end; i += stride)
        {
            if (Math.Abs(raw[i] - fir[i]) > 1e-6)
                return false;
        }
        return true;
    }

    private static (double Mean, double MaxAcDev, double MaxDcAbs) ComputeStats(double[]? samples, int startIdx, int validCount)
    {
        if (samples is null || samples.Length == 0)
            return (0.0, 0.0, 0.0);

        int start = Math.Clamp(startIdx, 0, samples.Length);
        int end = Math.Clamp(start + validCount, start, samples.Length);
        if (end <= start)
            return (0.0, 0.0, 0.0);

        double sum = 0.0;
        int valid = 0;
        double maxAbs = 0.0;
        for (int i = start; i < end; i++)
        {
            double v = samples[i];
            if (double.IsFinite(v))
            {
                sum += v;
                valid++;
                double a = Math.Abs(v);
                if (a > maxAbs) maxAbs = a;
            }
        }
        if (valid == 0)
            return (0.0, 0.0, 0.0);

        double mean = sum / valid;
        double maxDev = 0.0;
        for (int i = start; i < end; i++)
        {
            double v = samples[i];
            if (double.IsFinite(v))
            {
                double d = Math.Abs(v - mean);
                if (d > maxDev) maxDev = d;
            }
        }
        return (mean, maxDev, maxAbs);
    }

    private static void DrawScrollTrace(
        DrawingContext context,
        double[] samples,
        double offset,
        int startIdx,
        int endIdx,
        double width,
        double topMargin,
        double plotHeight,
        double maxDev,
        Pen pen)
    {
        int n = samples.Length;
        if (n < 2)
            return;

        int start = Math.Clamp(startIdx, 0, n - 1);
        int end = Math.Clamp(endIdx, start, n - 1);
        if (end <= start)
            return;

        DrawSegment(context, samples, offset, start, end, n, width, topMargin, plotHeight, maxDev, pen);
    }

    private static void DrawCyclicTrace(
        DrawingContext context,
        double[] samples,
        double offset,
        int totalLen,
        int validCount,
        int writeIdx,
        int eraseGap,
        double width,
        double topMargin,
        double plotHeight,
        double maxDev,
        Pen freshPen,
        Pen oldPen)
    {
        if (validCount < 2 || totalLen < 2)
            return;

        // First sweep before wrap-around: draw [0 .. validCount - 1]
        if (validCount < totalLen)
        {
            DrawSegment(context, samples, offset, 0, validCount - 1, totalLen, width, topMargin, plotHeight, maxDev, freshPen);
            return;
        }

        // Wrapped cyclic sweep:
        // Left side [0 .. writeIdx - 1] = fresh samples; right side [writeIdx + eraseGap .. totalLen - 1] = previous pass
        if (writeIdx >= 2)
        {
            DrawSegment(context, samples, offset, 0, writeIdx - 1, totalLen, width, topMargin, plotHeight, maxDev, freshPen);
        }

        int oldStart = writeIdx + eraseGap;
        if (oldStart < totalLen - 1)
        {
            DrawSegment(context, samples, offset, oldStart, totalLen - 1, totalLen, width, topMargin, plotHeight, maxDev, oldPen);
        }
    }

    private static void DrawSegment(
        DrawingContext context,
        double[] samples,
        double offset,
        int startIdx,
        int endIdx,
        int totalLen,
        double width,
        double topMargin,
        double plotHeight,
        double maxDev,
        Pen pen)
    {
        if (endIdx <= startIdx || startIdx < 0 || endIdx >= samples.Length || totalLen < 2)
            return;

        double midY = topMargin + plotHeight * 0.5;
        double scaleY = (plotHeight * 0.44) / Math.Max(1e-9, maxDev);
        double minY = topMargin + 2.0;
        double maxY = topMargin + plotHeight - 2.0;
        int step = Math.Max(1, totalLen / (int)Math.Max(256, width));

        var geometry = new StreamGeometry();
        using (var ctx = geometry.Open())
        {
            double x0 = (double)startIdx / (totalLen - 1) * width;
            double v0 = double.IsFinite(samples[startIdx]) ? samples[startIdx] - offset : 0.0;
            double y0 = Math.Clamp(midY - v0 * scaleY, minY, maxY);
            ctx.BeginFigure(new Point(x0, y0), isFilled: false);

            for (int i = startIdx + step; i <= endIdx; i += step)
            {
                double x = (double)i / (totalLen - 1) * width;
                double v = double.IsFinite(samples[i]) ? samples[i] - offset : 0.0;
                double y = Math.Clamp(midY - v * scaleY, minY, maxY);
                ctx.LineTo(new Point(x, y));
            }

            if ((endIdx - startIdx) % step != 0)
            {
                double xe = (double)endIdx / (totalLen - 1) * width;
                double ve = double.IsFinite(samples[endIdx]) ? samples[endIdx] - offset : 0.0;
                double ye = Math.Clamp(midY - ve * scaleY, minY, maxY);
                ctx.LineTo(new Point(xe, ye));
            }
        }

        context.DrawGeometry(null, pen, geometry);
    }
}
