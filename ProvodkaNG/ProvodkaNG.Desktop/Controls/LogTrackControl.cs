using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using ProvodkaNG.Core.Witsml;

namespace ProvodkaNG.Desktop.Controls;

/// <summary>
/// Multi-track well logging canvas supporting both Depth-indexed (log_summary_depth / log_depth_runXX)
/// and Time-indexed (log_time_runXX) WITSML curves:
///   Track 1: Gamma Ray (GK_ZTS + GK_UP_NDM / GK_DN_NDM)
///   Track 2: Directional (ZU_ZTS 0..100°, Azimuth 0..360°, ZU_NDM)
///   Track 3: Drilling / Telemetry (Temp °C, RPM / Vibr)
/// </summary>
public sealed class LogTrackControl : Control
{
    public static readonly StyledProperty<IReadOnlyList<DepthLogRecord>?> DepthLogsProperty =
        AvaloniaProperty.Register<LogTrackControl, IReadOnlyList<DepthLogRecord>?>(nameof(DepthLogs));

    public static readonly StyledProperty<IReadOnlyList<TimeLogRecord>?> TimeLogsProperty =
        AvaloniaProperty.Register<LogTrackControl, IReadOnlyList<TimeLogRecord>?>(nameof(TimeLogs));

    public static readonly StyledProperty<bool> IsDepthModeProperty =
        AvaloniaProperty.Register<LogTrackControl, bool>(nameof(IsDepthMode), true);

    public static readonly StyledProperty<bool> IsDarkThemeProperty =
        AvaloniaProperty.Register<LogTrackControl, bool>(nameof(IsDarkTheme), true);

    public static readonly StyledProperty<int> RenderRevisionProperty =
        AvaloniaProperty.Register<LogTrackControl, int>(nameof(RenderRevision), 0);

    public static readonly StyledProperty<bool> IsGeomashProperty =
        AvaloniaProperty.Register<LogTrackControl, bool>(nameof(IsGeomash));
    public bool IsGeomash
    {
        get => GetValue(IsGeomashProperty);
        set => SetValue(IsGeomashProperty, value);
    }

    static LogTrackControl()
    {
        AffectsRender<LogTrackControl>(
            IsGeomashProperty,
            DepthLogsProperty,
            TimeLogsProperty,
            IsDepthModeProperty,
            IsDarkThemeProperty,
            RenderRevisionProperty);
    }

    public LogTrackControl()
    {
        MinHeight = 220;
        ClipToBounds = true;
        ActualThemeVariantChanged += (_, _) => InvalidateVisual();
    }

    public IReadOnlyList<DepthLogRecord>? DepthLogs
    {
        get => GetValue(DepthLogsProperty);
        set => SetValue(DepthLogsProperty, value);
    }

    public IReadOnlyList<TimeLogRecord>? TimeLogs
    {
        get => GetValue(TimeLogsProperty);
        set => SetValue(TimeLogsProperty, value);
    }

    public bool IsDepthMode
    {
        get => GetValue(IsDepthModeProperty);
        set => SetValue(IsDepthModeProperty, value);
    }

    public bool IsDarkTheme
    {
        get => GetValue(IsDarkThemeProperty);
        set => SetValue(IsDarkThemeProperty, value);
    }

    public int RenderRevision
    {
        get => GetValue(RenderRevisionProperty);
        set => SetValue(RenderRevisionProperty, value);
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        double w = Bounds.Width;
        double h = Bounds.Height;
        if (w < 40 || h < 40) return;

        if (IsGeomash)
        {
            RenderGeomash(context, w, h);
            return;
        }
        bool dark = IsDarkTheme;
        var bgBrush = new SolidColorBrush(dark ? Color.Parse("#0B111C") : Color.Parse("#F8FAFC"));
        var headerBrush = new SolidColorBrush(dark ? Color.Parse("#111A2B") : Color.Parse("#E2E8F0"));
        var borderBrush = new SolidColorBrush(dark ? Color.Parse("#243247") : Color.Parse("#CBD5E1"));
        var gridBrush = new SolidColorBrush(dark ? Color.Parse("#1B283C") : Color.Parse("#E2E8F0"));
        var textPrimary = new SolidColorBrush(dark ? Color.Parse("#E2E8F0") : Color.Parse("#0F172A"));
        var textMuted = new SolidColorBrush(dark ? Color.Parse("#94A3B8") : Color.Parse("#475569"));

        var gkBrush = new SolidColorBrush(dark ? Color.Parse("#10B981") : Color.Parse("#059669"));
        var gkNdmBrush = new SolidColorBrush(dark ? Color.Parse("#34D399") : Color.Parse("#10B981"));
        var zuBrush = new SolidColorBrush(dark ? Color.Parse("#F59E0B") : Color.Parse("#D97706"));
        var azBrush = new SolidColorBrush(dark ? Color.Parse("#38BDF8") : Color.Parse("#0284C7"));
        var tempBrush = new SolidColorBrush(dark ? Color.Parse("#F87171") : Color.Parse("#DC2626"));
        var rpmBrush = new SolidColorBrush(dark ? Color.Parse("#A78BFA") : Color.Parse("#7C3AED"));

        context.FillRectangle(bgBrush, new Rect(0, 0, w, h));

        const double headerH = 38.0;
        const double gutterW = 74.0;
        double trackAreaW = Math.Max(60.0, w - gutterW);
        double trackW = trackAreaW / 3.0;
        double plotH = Math.Max(20.0, h - headerH);

        // Header strip
        context.FillRectangle(headerBrush, new Rect(0, 0, w, headerH));
        var borderPen = new Pen(borderBrush, 1.0);
        var gridPen = new Pen(gridBrush, 1.0);
        context.DrawLine(borderPen, new Point(0, headerH), new Point(w, headerH));

        var tfMono = new Typeface("Consolas, monospace");
        DrawText(context, IsDepthMode ? "ГЛУБ., м" : "ВРЕМЯ", 8, 12, 11, textPrimary, tfMono);

        DrawTrackHeader(context, gutterW, trackW, "ТРЕК 1: ГАММА-КАРОТАЖ", "ГК ЗТС (0..150)", gkBrush, textPrimary, tfMono);
        DrawTrackHeader(context, gutterW + trackW, trackW, "ТРЕК 2: ИНКЛИНОМЕТРИЯ", "ЗУ (0..100°) | АЗ (0..360°)", zuBrush, textPrimary, tfMono);
        DrawTrackHeader(context, gutterW + trackW * 2, trackW, "ТРЕК 3: РЕЖИМ / ТЕМП.", "Т (°C 0..150) | RPM (0..300)", tempBrush, textPrimary, tfMono);

        // Vertical track dividers & sub-grid
        for (int t = 0; t < 3; t++)
        {
            double tx = gutterW + t * trackW;
            context.DrawLine(borderPen, new Point(tx, 0), new Point(tx, h));
            for (int sub = 1; sub < 4; sub++)
            {
                double sx = tx + trackW * sub / 4.0;
                context.DrawLine(gridPen, new Point(sx, headerH), new Point(sx, h));
            }
        }

        // Horizontal grid
        const int hLines = 8;
        for (int i = 1; i < hLines; i++)
        {
            double y = headerH + plotH * i / hLines;
            context.DrawLine(gridPen, new Point(0, y), new Point(w, y));
        }

        if (IsDepthMode)
            RenderDepthLogs(context, DepthLogs, gutterW, headerH, trackW, plotH, textMuted, tfMono, gkBrush, gkNdmBrush, zuBrush, azBrush, tempBrush, rpmBrush);
        else
            RenderTimeLogs(context, TimeLogs, gutterW, headerH, trackW, plotH, textMuted, tfMono, gkBrush, zuBrush, azBrush, tempBrush, rpmBrush);
    }

    // Telesystem curves. Nested packets have their own FID tabs.
    private void RenderGeomash(DrawingContext ctx, double width, double height)
    {
        var foreground = new SolidColorBrush(Color.Parse(IsDarkTheme ? "#E2E8F0" : "#0F172A"));
        var background = new SolidColorBrush(Color.Parse(IsDarkTheme ? "#0B111C" : "#F8FAFC"));
        var accent = new SolidColorBrush(Color.Parse(IsDarkTheme ? "#38BDF8" : "#0284C7"));
        var tf = new Typeface("Consolas, monospace");
        ctx.FillRectangle(background, new Rect(0, 0, width, height));
        if (width < 110) return;
        var grid = new Pen(new SolidColorBrush(Color.Parse(IsDarkTheme ? "#233448" : "#DCE4EF")), 1);
        void DrawGrid(double x, double w)
        {
            for (int i = 1; i < 4; i++)
                ctx.DrawLine(grid, new Point(x + i * w / 4, 38), new Point(x + i * w / 4, height));
            for (int i = 0; i <= 8; i++)
            {
                double y = 38 + (height - 44) * i / 8;
                ctx.DrawLine(grid, new Point(x, y), new Point(x + w, y));
            }
        }
        DrawText(ctx, IsDepthMode ? "MD, м" : "ВРЕМЯ", 5, 12, 11, foreground, tf);
        if (IsDepthMode)
        {
            var rows = DepthLogs?.TakeLast(300).ToArray() ?? [];
            if (!rows.Any(r => double.IsFinite(r.VibrZts)))
            {
                DrawEmptyMessage(ctx, width / 2, height / 2, "Нет измерений BAT по глубине", foreground, tf);
                return;
            }
            DrawGrid(74, width - 74);
            DrawTrackHeader(ctx, 74, width - 74, "ВИБРАЦИЯ BAT", "0..61", accent, foreground, tf);
            double first = rows[0].MdM;
            double span = Math.Max(0.5, rows[^1].MdM - first);
            DrawCurve(ctx, rows, 0, rows.Length, r => 38 + (r.MdM - first) / span * (height - 44),
                r => r.VibrZts, 0, 61, 74, width - 74, new Pen(accent, 1.5));
            for (int i = 0; i <= 8; i++)
                DrawText(ctx, (first + span * i / 8).ToString("F1"), 4, 38 + (height - 52) * i / 8, 10, foreground, tf);
            return;
        }
        var times = TimeLogs?.TakeLast(240).ToArray() ?? [];
        var curves = new (string Label, double Max, Func<TimeLogRecord, double> Value)[]
        {
            ("ПИТАНИЕ, В", 40, r => r.VoltZts),
            ("БАТАРЕЯ, %", 100, r => r.BatteryPct),
            ("ВИБРАЦИЯ BAT", 61, r => r.VibrZts)
        }.Where(c => times.Any(r => double.IsFinite(c.Value(r)) && c.Value(r) > -9000)).ToArray();
        if (curves.Length == 0)
        {
            DrawEmptyMessage(ctx, width / 2, height / 2, "Нет измерений телесистемы", foreground, tf);
            return;
        }
        double trackWidth = (width - 74) / curves.Length;
        for (int j = 0; j < curves.Length; j++)
        {
            var curve = curves[j];
            double x = 74 + j * trackWidth;
            var color = curve.Label switch
            {
                "БАТАРЕЯ, %" => new SolidColorBrush(Color.Parse(IsDarkTheme ? "#34D399" : "#047857")),
                "ВИБРАЦИЯ BAT" => new SolidColorBrush(Color.Parse(IsDarkTheme ? "#FBBF24" : "#A16207")),
                _ => accent
            };
            DrawGrid(x, trackWidth);
            double latest = curve.Value(times[^1]);
            string value = double.IsFinite(latest) && latest > -9000 ? latest.ToString("0.#") : "—";
            DrawTrackHeader(ctx, x, trackWidth, curve.Label, $"0…{curve.Max}   {value}", color, foreground, tf);
            ctx.DrawLine(new Pen(foreground, 0.5), new Point(x, 0), new Point(x, height));
            DrawCurveIdx(ctx, times, 0, times.Length, i => 38 + i * (height - 44) / Math.Max(1, times.Length - 1),
                curve.Value, 0, curve.Max, x, trackWidth, new Pen(color, 1.8));
        }
        int ticks = Math.Min(8, times.Length - 1);
        for (int i = 0; i <= ticks; i++)
        {
            int index = (int)Math.Round((times.Length - 1d) * i / Math.Max(1, ticks));
            DrawText(ctx, times[index].TimestampUtc.ToLocalTime().ToString("HH:mm:ss"),
                4, 38 + (height - 52) * index / Math.Max(1, times.Length - 1), 10, foreground, tf);
        }
    }

    private static void RenderDepthLogs(
        DrawingContext ctx,
        IReadOnlyList<DepthLogRecord>? rows,
        double gutterW,
        double headerH,
        double trackW,
        double plotH,
        IBrush textMuted,
        Typeface tf,
        IBrush gkBrush,
        IBrush gkNdmBrush,
        IBrush zuBrush,
        IBrush azBrush,
        IBrush tempBrush,
        IBrush rpmBrush)
    {
        if (rows is null || rows.Count == 0)
        {
            DrawEmptyMessage(ctx, gutterW + trackW * 1.5, headerH + plotH * 0.5,
                "Нет записей каротажа по глубине (log_depth_runXX.xml). Продвигайте долото в режиме бурения.", textMuted, tf);
            return;
        }

        // Display last 300 depth points
        int startIdx = Math.Max(0, rows.Count - 300);
        int count = rows.Count - startIdx;
        double minMd = rows[startIdx].MdM;
        double maxMd = rows[^1].MdM;
        if (maxMd - minMd < 0.5) maxMd = minMd + 10.0;

        // Depth labels along left gutter
        const int ticks = 8;
        for (int i = 0; i <= ticks; i++)
        {
            double frac = i / (double)ticks;
            double md = minMd + (maxMd - minMd) * frac;
            double y = headerH + frac * (plotH - 14) + 2;
            DrawText(ctx, md.ToString("F1", CultureInfo.InvariantCulture), 6, y, 10.5, textMuted, tf);
        }

        double MapY(double md) => headerH + Math.Clamp((md - minMd) / (maxMd - minMd), 0.0, 1.0) * plotH;

        DrawCurve(ctx, rows, startIdx, count, r => MapY(r.MdM), r => r.GkZts, 0, 150, gutterW, trackW, new Pen(gkBrush, 1.8));
        DrawCurve(ctx, rows, startIdx, count, r => MapY(r.MdM), r => r.GkUpNdm, 0, 150, gutterW, trackW, new Pen(gkNdmBrush, 1.2, DashStyle.Dash));
        DrawCurve(ctx, rows, startIdx, count, r => MapY(r.MdM), r => r.ZuZtsDeg, 0, 100, gutterW + trackW, trackW, new Pen(zuBrush, 1.8));
        DrawCurve(ctx, rows, startIdx, count, r => MapY(r.MdM), r => r.AzTrueZtsDeg, 0, 360, gutterW + trackW, trackW, new Pen(azBrush, 1.5));
        DrawCurve(ctx, rows, startIdx, count, r => MapY(r.MdM), r => r.TempZtsC, 0, 150, gutterW + trackW * 2, trackW, new Pen(tempBrush, 1.6));
        DrawCurve(ctx, rows, startIdx, count, r => MapY(r.MdM), r => r.RpmZts, 0, 300, gutterW + trackW * 2, trackW, new Pen(rpmBrush, 1.4));
    }

    private static void RenderTimeLogs(
        DrawingContext ctx,
        IReadOnlyList<TimeLogRecord>? rows,
        double gutterW,
        double headerH,
        double trackW,
        double plotH,
        IBrush textMuted,
        Typeface tf,
        IBrush gkBrush,
        IBrush zuBrush,
        IBrush azBrush,
        IBrush tempBrush,
        IBrush rpmBrush)
    {
        if (rows is null || rows.Count == 0)
        {
            DrawEmptyMessage(ctx, gutterW + trackW * 1.5, headerH + plotH * 0.5,
                "Ожидание кадров телеметрии (log_time_runXX.xml)...", textMuted, tf);
            return;
        }

        int startIdx = Math.Max(0, rows.Count - 240);
        int count = rows.Count - startIdx;
        double denom = Math.Max(1, count - 1);

        const int ticks = 8;
        for (int i = 0; i <= ticks; i++)
        {
            int idx = startIdx + (int)Math.Round((count - 1) * (i / (double)ticks));
            idx = Math.Clamp(idx, startIdx, rows.Count - 1);
            double y = headerH + (i / (double)ticks) * (plotH - 14) + 2;
            string ts = rows[idx].TimestampUtc.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture);
            DrawText(ctx, ts, 6, y, 10, textMuted, tf);
        }

        double MapY(int localIdx) => headerH + (localIdx / denom) * plotH;

        DrawCurveIdx(ctx, rows, startIdx, count, MapY, r => r.GkZts, 0, 150, gutterW, trackW, new Pen(gkBrush, 1.8));
        DrawCurveIdx(ctx, rows, startIdx, count, MapY, r => r.ZuZtsDeg, 0, 100, gutterW + trackW, trackW, new Pen(zuBrush, 1.8));
        DrawCurveIdx(ctx, rows, startIdx, count, MapY, r => r.AzTrueZtsDeg, 0, 360, gutterW + trackW, trackW, new Pen(azBrush, 1.5));
        DrawCurveIdx(ctx, rows, startIdx, count, MapY, r => r.TempZtsC, 0, 150, gutterW + trackW * 2, trackW, new Pen(tempBrush, 1.6));
        DrawCurveIdx(ctx, rows, startIdx, count, MapY, r => r.RpmZts, 0, 300, gutterW + trackW * 2, trackW, new Pen(rpmBrush, 1.4));
    }

    private static void DrawCurve<T>(
        DrawingContext ctx,
        IReadOnlyList<T> rows,
        int startIdx,
        int count,
        Func<T, double> ySelector,
        Func<T, double> valSelector,
        double minVal,
        double maxVal,
        double trackX,
        double trackW,
        Pen pen)
    {
        Point? prev = null;
        double span = Math.Max(1e-6, maxVal - minVal);
        for (int i = 0; i < count; i++)
        {
            var r = rows[startIdx + i];
            double v = valSelector(r);
            if (!double.IsFinite(v) || v < -9000)
            {
                prev = null;
                continue;
            }
            double x = trackX + 4 + Math.Clamp((v - minVal) / span, 0.0, 1.0) * Math.Max(4, trackW - 8);
            double y = ySelector(r);
            var pt = new Point(x, y);
            if (prev.HasValue)
                ctx.DrawLine(pen, prev.Value, pt);
            else
                ctx.DrawEllipse(pen.Brush, null, pt, 3, 3);
            prev = pt;
        }
    }

    private static void DrawCurveIdx<T>(
        DrawingContext ctx,
        IReadOnlyList<T> rows,
        int startIdx,
        int count,
        Func<int, double> ySelector,
        Func<T, double> valSelector,
        double minVal,
        double maxVal,
        double trackX,
        double trackW,
        Pen pen)
    {
        Point? prev = null;
        double span = Math.Max(1e-6, maxVal - minVal);
        for (int i = 0; i < count; i++)
        {
            var r = rows[startIdx + i];
            double v = valSelector(r);
            if (!double.IsFinite(v) || v < -9000)
            {
                prev = null;
                continue;
            }
            double x = trackX + 4 + Math.Clamp((v - minVal) / span, 0.0, 1.0) * Math.Max(4, trackW - 8);
            double y = ySelector(i);
            var pt = new Point(x, y);
            if (prev.HasValue)
                ctx.DrawLine(pen, prev.Value, pt);
            else
                ctx.DrawEllipse(pen.Brush, null, pt, 3, 3);
            prev = pt;
        }
    }

    private static void DrawTrackHeader(
        DrawingContext ctx,
        double x,
        double width,
        string title,
        string subtitle,
        IBrush accent,
        IBrush textPrimary,
        Typeface tf)
    {
        DrawText(ctx, title, x + 8, 4, 10.5, textPrimary, tf);
        DrawText(ctx, subtitle, x + 8, 19, 10, accent, tf);
    }

    private static void DrawEmptyMessage(DrawingContext ctx, double centerX, double centerY, string message, IBrush brush, Typeface tf)
    {
        var ft = new FormattedText(message, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, tf, 12, brush);
        ctx.DrawText(ft, new Point(Math.Max(80, centerX - ft.Width / 2), centerY - ft.Height / 2));
    }

    private static void DrawText(DrawingContext ctx, string text, double x, double y, double size, IBrush brush, Typeface tf)
    {
        var ft = new FormattedText(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, tf, size, brush);
        ctx.DrawText(ft, new Point(x, y));
    }
}
