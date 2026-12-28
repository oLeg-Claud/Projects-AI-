using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using ProvodkaNG.Core.Witsml;

namespace ProvodkaNG.Desktop.Controls;

public enum TrajectoryPlotMode
{
    VerticalProfile = 0, // Horizontal: VS (m), Vertical downward: TVD (m)
    HorizontalPlan = 1   // Horizontal: East (m), Vertical upward: North (m), equal aspect ratio
}

/// <summary>
/// Fast, dependency-free 2D wellbore trajectory canvas (Vertical Section Profile or Horizontal Plan)
/// displaying confirmed stations (with DLS alarm segment coloring), optional Tie-in,
/// optional planned trajectory polyline, and isolated dashed bit forecast path.
/// </summary>
public sealed class TrajectoryPlotControl : Control
{
    public static readonly StyledProperty<TrajectoryPlotMode> PlotModeProperty =
        AvaloniaProperty.Register<TrajectoryPlotControl, TrajectoryPlotMode>(nameof(PlotMode), TrajectoryPlotMode.VerticalProfile);

    public static readonly StyledProperty<IReadOnlyList<ComputedTrajectoryPoint>?> StationsProperty =
        AvaloniaProperty.Register<TrajectoryPlotControl, IReadOnlyList<ComputedTrajectoryPoint>?>(nameof(Stations));

    public static readonly StyledProperty<IReadOnlyList<PlannedTrajectoryPoint>?> PlannedPointsProperty =
        AvaloniaProperty.Register<TrajectoryPlotControl, IReadOnlyList<PlannedTrajectoryPoint>?>(nameof(PlannedPoints));

    public static readonly StyledProperty<BitForecastResult?> ForecastProperty =
        AvaloniaProperty.Register<TrajectoryPlotControl, BitForecastResult?>(nameof(Forecast));

    public static readonly StyledProperty<TrajectoryTieIn?> TieInProperty =
        AvaloniaProperty.Register<TrajectoryPlotControl, TrajectoryTieIn?>(nameof(TieIn));

    public static readonly StyledProperty<double> VerticalSectionAzimuthDegProperty =
        AvaloniaProperty.Register<TrajectoryPlotControl, double>(nameof(VerticalSectionAzimuthDeg), 0.0);

    public static readonly StyledProperty<double> DlsWarnDegPer30mProperty =
        AvaloniaProperty.Register<TrajectoryPlotControl, double>(nameof(DlsWarnDegPer30m), 2.0);

    public static readonly StyledProperty<double> DlsCriticalDegPer30mProperty =
        AvaloniaProperty.Register<TrajectoryPlotControl, double>(nameof(DlsCriticalDegPer30m), 3.5);

    public static readonly StyledProperty<string?> SelectedStationUidProperty =
        AvaloniaProperty.Register<TrajectoryPlotControl, string?>(nameof(SelectedStationUid), defaultBindingMode: Avalonia.Data.BindingMode.TwoWay);

    public static readonly StyledProperty<bool> IsDarkThemeProperty =
        AvaloniaProperty.Register<TrajectoryPlotControl, bool>(nameof(IsDarkTheme), true);

    private readonly List<(Point ScreenPos, ComputedTrajectoryPoint Point)> _hitTargets = [];
    private static readonly Typeface MonoFont = new("Consolas, Courier New, monospace");
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    static TrajectoryPlotControl()
    {
        AffectsRender<TrajectoryPlotControl>(
            PlotModeProperty,
            StationsProperty,
            PlannedPointsProperty,
            ForecastProperty,
            TieInProperty,
            VerticalSectionAzimuthDegProperty,
            DlsWarnDegPer30mProperty,
            DlsCriticalDegPer30mProperty,
            SelectedStationUidProperty,
            IsDarkThemeProperty);
    }

    public TrajectoryPlotMode PlotMode
    {
        get => GetValue(PlotModeProperty);
        set => SetValue(PlotModeProperty, value);
    }

    public IReadOnlyList<ComputedTrajectoryPoint>? Stations
    {
        get => GetValue(StationsProperty);
        set => SetValue(StationsProperty, value);
    }

    public IReadOnlyList<PlannedTrajectoryPoint>? PlannedPoints
    {
        get => GetValue(PlannedPointsProperty);
        set => SetValue(PlannedPointsProperty, value);
    }

    public BitForecastResult? Forecast
    {
        get => GetValue(ForecastProperty);
        set => SetValue(ForecastProperty, value);
    }

    public TrajectoryTieIn? TieIn
    {
        get => GetValue(TieInProperty);
        set => SetValue(TieInProperty, value);
    }

    public double VerticalSectionAzimuthDeg
    {
        get => GetValue(VerticalSectionAzimuthDegProperty);
        set => SetValue(VerticalSectionAzimuthDegProperty, value);
    }

    public double DlsWarnDegPer30m
    {
        get => GetValue(DlsWarnDegPer30mProperty);
        set => SetValue(DlsWarnDegPer30mProperty, value);
    }

    public double DlsCriticalDegPer30m
    {
        get => GetValue(DlsCriticalDegPer30mProperty);
        set => SetValue(DlsCriticalDegPer30mProperty, value);
    }

    public string? SelectedStationUid
    {
        get => GetValue(SelectedStationUidProperty);
        set => SetValue(SelectedStationUidProperty, value);
    }

    public bool IsDarkTheme
    {
        get => GetValue(IsDarkThemeProperty);
        set => SetValue(IsDarkThemeProperty, value);
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (_hitTargets.Count == 0) return;

        Point pos = e.GetPosition(this);
        double bestDistSq = 18.0 * 18.0;
        string? bestUid = null;
        foreach (var (sp, pt) in _hitTargets)
        {
            double dx = sp.X - pos.X;
            double dy = sp.Y - pos.Y;
            double d2 = dx * dx + dy * dy;
            if (d2 < bestDistSq)
            {
                bestDistSq = d2;
                bestUid = pt.Station.Uid;
            }
        }

        if (bestUid is not null)
        {
            SelectedStationUid = bestUid;
            e.Handled = true;
        }
    }

    public override void Render(DrawingContext ctx)
    {
        base.Render(ctx);
        _hitTargets.Clear();

        double w = Bounds.Width;
        double h = Bounds.Height;
        if (w < 60 || h < 60) return;

        bool dark = IsDarkTheme;
        var bgBrush = new SolidColorBrush(dark ? Color.Parse("#0F172A") : Color.Parse("#FFFFFF"));
        var gridPen = new Pen(new SolidColorBrush(dark ? Color.Parse("#1E293B") : Color.Parse("#E2E8F0")), 1.0);
        var axisPen = new Pen(new SolidColorBrush(dark ? Color.Parse("#475569") : Color.Parse("#94A3B8")), 1.2);
        var textBrush = new SolidColorBrush(dark ? Color.Parse("#CBD5E1") : Color.Parse("#334155"));
        var mutedBrush = new SolidColorBrush(dark ? Color.Parse("#94A3B8") : Color.Parse("#64748B"));

        var planPen = new Pen(new SolidColorBrush(dark ? Color.Parse("#A78BFA") : Color.Parse("#7C3AED")), 1.6,
            new DashStyle([6, 4], 0));
        var normalPen = new Pen(new SolidColorBrush(dark ? Color.Parse("#38BDF8") : Color.Parse("#0284C7")), 2.3);
        var warnPen = new Pen(new SolidColorBrush(Color.Parse("#F59E0B")), 2.7);
        var critPen = new Pen(new SolidColorBrush(Color.Parse("#EF4444")), 3.0);
        var forecastPen = new Pen(new SolidColorBrush(dark ? Color.Parse("#34D399") : Color.Parse("#059669")), 2.3,
            new DashStyle([5, 4], 0));
        var bitBrush = new SolidColorBrush(dark ? Color.Parse("#34D399") : Color.Parse("#059669"));
        var selectedBrush = new SolidColorBrush(Color.Parse("#FACC15"));

        ctx.FillRectangle(bgBrush, new Rect(0, 0, w, h));

        const double padL = 56, padR = 18, padT = 28, padB = 34;
        var plot = new Rect(padL, padT, Math.Max(10, w - padL - padR), Math.Max(10, h - padT - padB));

        string title = PlotMode == TrajectoryPlotMode.VerticalProfile
            ? string.Create(Inv, $"ВЕРТИКАЛЬНЫЙ ПРОФИЛЬ (TVD / VS, аз. {TrajectoryCalculator.NormalizeDeg(VerticalSectionAzimuthDeg):F1}°)")
            : "ПЛАН ТРАЕКТОРИИ (СЕВЕР / ВОСТОК)";
        DrawText(ctx, title, new Point(padL, 7), 11.5, textBrush, FontWeight.SemiBold);

        var stations = Stations ?? [];
        var plan = PlannedPoints ?? [];
        var forecast = Forecast;
        var tieIn = TieIn;

        bool isProfile = PlotMode == TrajectoryPlotMode.VerticalProfile;
        double vsAzRad = TrajectoryCalculator.NormalizeDeg(VerticalSectionAzimuthDeg) * Math.PI / 180.0;

        // Collect all world X/Y coordinates to establish bounds
        double minX = double.PositiveInfinity, maxX = double.NegativeInfinity;
        double minY = double.PositiveInfinity, maxY = double.NegativeInfinity;
        void AddWorld(double wx, double wy)
        {
            if (!double.IsFinite(wx) || !double.IsFinite(wy)) return;
            if (wx < minX) minX = wx;
            if (wx > maxX) maxX = wx;
            if (wy < minY) minY = wy;
            if (wy > maxY) maxY = wy;
        }

        if (tieIn is not null)
        {
            double tieVs = tieIn.NorthM * Math.Cos(vsAzRad) + tieIn.EastM * Math.Sin(vsAzRad);
            AddWorld(isProfile ? tieVs : tieIn.EastM, isProfile ? tieIn.TvdM : tieIn.NorthM);
        }
        foreach (var p in plan)
            AddWorld(isProfile ? p.VerticalSectionM : p.EastM, isProfile ? p.TvdM : p.NorthM);
        foreach (var s in stations)
            AddWorld(isProfile ? s.VerticalSectionM : s.EastM, isProfile ? s.TvdM : s.NorthM);
        if (forecast is not null && forecast.HasPosition)
        {
            foreach (var fp in forecast.PathPoints)
                AddWorld(isProfile ? fp.VerticalSectionM : fp.EastM, isProfile ? fp.TvdM : fp.NorthM);
            AddWorld(isProfile ? forecast.VerticalSectionM : forecast.EastM, isProfile ? forecast.TvdM : forecast.NorthM);
        }

        if (!double.IsFinite(minX))
        {
            ctx.DrawRectangle(null, axisPen, plot);
            DrawText(ctx, "Нет подтверждённых станций или плана траектории",
                new Point(plot.X + 16, plot.Y + plot.Height * 0.45), 12, mutedBrush);
            return;
        }

        double spanX = Math.Max(10.0, maxX - minX);
        double spanY = Math.Max(10.0, maxY - minY);
        minX -= spanX * 0.12; maxX += spanX * 0.12;
        minY -= spanY * 0.10; maxY += spanY * 0.12;

        // Enforce 1:1 equal aspect ratio on Horizontal Plan so azimuth geometry is never distorted.
        if (!isProfile)
        {
            double worldW = maxX - minX;
            double worldH = maxY - minY;
            double scale = Math.Min(plot.Width / worldW, plot.Height / worldH);
            double cx = 0.5 * (minX + maxX);
            double cy = 0.5 * (minY + maxY);
            double halfW = 0.5 * plot.Width / scale;
            double halfH = 0.5 * plot.Height / scale;
            minX = cx - halfW; maxX = cx + halfW;
            minY = cy - halfH; maxY = cy + halfH;
        }

        Point ToScreen(double wx, double wy)
        {
            double nx = (wx - minX) / (maxX - minX);
            double ny = (wy - minY) / (maxY - minY);
            double sx = plot.X + nx * plot.Width;
            // Profile: TVD increases DOWNWARD; Plan: North increases UPWARD.
            double sy = isProfile
                ? plot.Y + ny * plot.Height
                : plot.Bottom - ny * plot.Height;
            return new Point(sx, sy);
        }

        // Grid & ticks
        double stepX = NiceStep((maxX - minX) / Math.Max(3, plot.Width / 85.0));
        double stepY = NiceStep((maxY - minY) / Math.Max(3, plot.Height / 55.0));

        for (double gx = Math.Ceiling(minX / stepX) * stepX; gx <= maxX; gx += stepX)
        {
            double sx = ToScreen(gx, minY).X;
            if (sx < plot.X - 1 || sx > plot.Right + 1) continue;
            ctx.DrawLine(gridPen, new Point(sx, plot.Y), new Point(sx, plot.Bottom));
            DrawText(ctx, string.Create(Inv, $"{gx:0.#}"), new Point(sx - 14, plot.Bottom + 4), 10, mutedBrush);
        }

        for (double gy = Math.Ceiling(minY / stepY) * stepY; gy <= maxY; gy += stepY)
        {
            double sy = ToScreen(minX, gy).Y;
            if (sy < plot.Y - 1 || sy > plot.Bottom + 1) continue;
            ctx.DrawLine(gridPen, new Point(plot.X, sy), new Point(plot.Right, sy));
            DrawText(ctx, string.Create(Inv, $"{gy:0.#}"), new Point(4, sy - 6), 10, mutedBrush);
        }

        ctx.DrawRectangle(null, axisPen, plot);
        DrawText(ctx, isProfile ? "VS, м" : "E (Восток), м", new Point(plot.Right - 72, h - 15), 10, mutedBrush);
        DrawText(ctx, isProfile ? "TVD, м ↓" : "N (Север), м ↑", new Point(4, padT - 14), 10, mutedBrush);

        using (ctx.PushClip(plot))
        {
            // 1. Planned trajectory polyline
            if (plan.Count >= 2)
            {
                for (int i = 1; i < plan.Count; i++)
                {
                    var a = ToScreen(isProfile ? plan[i - 1].VerticalSectionM : plan[i - 1].EastM,
                                     isProfile ? plan[i - 1].TvdM : plan[i - 1].NorthM);
                    var b = ToScreen(isProfile ? plan[i].VerticalSectionM : plan[i].EastM,
                                     isProfile ? plan[i].TvdM : plan[i].NorthM);
                    ctx.DrawLine(planPen, a, b);
                }
            }

            // 2. Tie-in marker
            Point? prevStationPt = null;
            if (tieIn is not null)
            {
                double tieVs = tieIn.NorthM * Math.Cos(vsAzRad) + tieIn.EastM * Math.Sin(vsAzRad);
                Point tp = ToScreen(isProfile ? tieVs : tieIn.EastM, isProfile ? tieIn.TvdM : tieIn.NorthM);
                prevStationPt = tp;
                DrawDiamond(ctx, tp, 5.0, new SolidColorBrush(Color.Parse("#A855F7")), axisPen);
                DrawText(ctx, string.Create(Inv, $"Tie-in {tieIn.MdM:0.#}"), new Point(tp.X + 7, tp.Y - 7), 9.5, mutedBrush);
            }

            // 3. Actual confirmed survey stations with DLS alarm coloring
            ComputedTrajectoryPoint? selectedPt = null;
            Point selectedScreen = default;
            double dlsWarn = DlsWarnDegPer30m;
            double dlsCrit = DlsCriticalDegPer30m;

            for (int i = 0; i < stations.Count; i++)
            {
                var st = stations[i];
                Point sp = ToScreen(isProfile ? st.VerticalSectionM : st.EastM, isProfile ? st.TvdM : st.NorthM);
                _hitTargets.Add((sp, st));

                Pen segPen = normalPen;
                if (dlsCrit > 0 && st.DoglegDegPer30M >= dlsCrit) segPen = critPen;
                else if (dlsWarn > 0 && st.DoglegDegPer30M >= dlsWarn) segPen = warnPen;

                if (prevStationPt is { } prev)
                {
                    ctx.DrawLine(segPen, prev, sp);
                }
                prevStationPt = sp;

                bool isSel = !string.IsNullOrEmpty(SelectedStationUid) &&
                             string.Equals(st.Station.Uid, SelectedStationUid, StringComparison.Ordinal);
                IBrush dotBrush = segPen.Brush!;
                ctx.DrawEllipse(dotBrush, null, sp, isSel ? 4.8 : 3.0, isSel ? 4.8 : 3.0);
                if (isSel)
                {
                    ctx.DrawEllipse(null, new Pen(selectedBrush, 2.0), sp, 7.2, 7.2);
                    selectedPt = st;
                    selectedScreen = sp;
                }
            }

            // 4. Isolated dashed Bit Forecast path + Bit marker
            if (forecast is not null && forecast.HasPosition)
            {
                if (forecast.Status == BitForecastStatus.Valid && forecast.PathPoints.Count >= 2)
                {
                    for (int i = 1; i < forecast.PathPoints.Count; i++)
                    {
                        var a = ToScreen(isProfile ? forecast.PathPoints[i - 1].VerticalSectionM : forecast.PathPoints[i - 1].EastM,
                                         isProfile ? forecast.PathPoints[i - 1].TvdM : forecast.PathPoints[i - 1].NorthM);
                        var b = ToScreen(isProfile ? forecast.PathPoints[i].VerticalSectionM : forecast.PathPoints[i].EastM,
                                         isProfile ? forecast.PathPoints[i].TvdM : forecast.PathPoints[i].NorthM);
                        ctx.DrawLine(forecastPen, a, b);
                    }
                }

                Point bitPt = ToScreen(isProfile ? forecast.VerticalSectionM : forecast.EastM,
                                       isProfile ? forecast.TvdM : forecast.NorthM);
                DrawDiamond(ctx, bitPt, 5.5, bitBrush, new Pen(bgBrush, 1.2));
                string bitLabel = forecast.Status == BitForecastStatus.Valid
                    ? string.Create(Inv, $"Долото {forecast.BitMdM:0.0}м (+{forecast.ForecastLengthM:0.0}м)")
                    : string.Create(Inv, $"Долото {forecast.BitMdM:0.0}м (подъём)");
                double lx = bitPt.X + 8;
                if (lx + 145 > plot.Right) lx = bitPt.X - 150;
                DrawText(ctx, bitLabel, new Point(Math.Max(plot.X + 4, lx), Math.Clamp(bitPt.Y - 14, plot.Y + 4, plot.Bottom - 16)),
                    10, bitBrush, FontWeight.SemiBold);
            }

            // 5. Selected station callout
            if (selectedPt is not null)
            {
                string info = string.Create(Inv,
                    $"MD {selectedPt.Station.MdM:0.1} · ЗУ {selectedPt.Station.InclinationDeg:0.2}° · Аз {selectedPt.Station.AzimuthTrueDeg:0.1}° · DLS {selectedPt.DoglegDegPer30M:0.2}");
                double bx = Math.Clamp(selectedScreen.X + 10, plot.X + 4, Math.Max(plot.X + 4, plot.Right - 270));
                double by = Math.Clamp(selectedScreen.Y - 24, plot.Y + 4, plot.Bottom - 22);
                ctx.FillRectangle(new SolidColorBrush(dark ? Color.FromArgb(225, 15, 23, 42) : Color.FromArgb(235, 248, 250, 252)),
                    new Rect(bx - 4, by - 2, 265, 18), 3);
                DrawText(ctx, info, new Point(bx, by), 10, selectedBrush, FontWeight.SemiBold);
            }
        }

        // Compact legend top-right
        double legX = Math.Max(padL + 240, w - 285);
        if (w > 420)
        {
            DrawLegendItem(ctx, legX, 11, normalPen, "Факт", mutedBrush);
            DrawLegendItem(ctx, legX + 58, 11, forecastPen, "Прогноз", mutedBrush);
            DrawLegendItem(ctx, legX + 132, 11, planPen, "План", mutedBrush);
            DrawLegendItem(ctx, legX + 188, 11, critPen, "DLS!", mutedBrush);
        }
    }

    private static void DrawLegendItem(DrawingContext ctx, double x, double y, Pen pen, string label, IBrush brush)
    {
        ctx.DrawLine(pen, new Point(x, y + 3), new Point(x + 16, y + 3));
        DrawText(ctx, label, new Point(x + 20, y - 4), 10, brush);
    }

    private static void DrawDiamond(DrawingContext ctx, Point c, double r, IBrush fill, Pen? stroke)
    {
        var geo = new StreamGeometry();
        using (var g = geo.Open())
        {
            g.BeginFigure(new Point(c.X, c.Y - r), true);
            g.LineTo(new Point(c.X + r, c.Y));
            g.LineTo(new Point(c.X, c.Y + r));
            g.LineTo(new Point(c.X - r, c.Y));
            g.EndFigure(true);
        }
        ctx.DrawGeometry(fill, stroke, geo);
    }

    private static void DrawText(DrawingContext ctx, string text, Point origin, double size, IBrush brush, FontWeight weight = FontWeight.Normal)
    {
        var ft = new FormattedText(text, Inv, FlowDirection.LeftToRight, new Typeface(MonoFont.FontFamily, FontStyle.Normal, weight), size, brush);
        ctx.DrawText(ft, origin);
    }

    private static double NiceStep(double raw)
    {
        if (!double.IsFinite(raw) || raw <= 0) return 10.0;
        double exp = Math.Floor(Math.Log10(raw));
        double f = raw / Math.Pow(10.0, exp);
        double nice = f <= 1.5 ? 1.0 : f <= 3.5 ? 2.0 : f <= 7.5 ? 5.0 : 10.0;
        return nice * Math.Pow(10.0, exp);
    }
}
