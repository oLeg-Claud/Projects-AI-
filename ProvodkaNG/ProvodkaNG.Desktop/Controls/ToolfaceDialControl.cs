using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;
using ProvodkaNG.Core.Models;
using ProvodkaNG.Core.Native;
using ProvodkaNG.Desktop.Services;

namespace ProvodkaNG.Desktop.Controls;

/// <summary>
/// High-DPI Zero-Latency 360° Toolface (OTK) dial rendered directly via Avalonia DrawingContext.
/// Supports GTF/MTF/OTKu channel coloring, per-dot channel history trail, 0..360° or ±180° (Л/П) scale,
/// configurable toolface offset, target steering sector with tolerance, crosshair toggle, and pause state.
/// </summary>
public sealed class ToolfaceDialControl : Control
{
    public static readonly StyledProperty<double> AngleDegProperty =
        AvaloniaProperty.Register<ToolfaceDialControl, double>(nameof(AngleDeg), 0.0);

    public static readonly StyledProperty<int> ReliabilityPctProperty =
        AvaloniaProperty.Register<ToolfaceDialControl, int>(nameof(ReliabilityPct), 0);

    public static readonly StyledProperty<double> LatencyMsProperty =
        AvaloniaProperty.Register<ToolfaceDialControl, double>(nameof(LatencyMs), 0.0);

    public static readonly StyledProperty<DspToolfaceChannel> ChannelProperty =
        AvaloniaProperty.Register<ToolfaceDialControl, DspToolfaceChannel>(nameof(Channel), DspToolfaceChannel.Gravity);

    public static readonly StyledProperty<IReadOnlyList<ToolfaceHistoryPoint>?> HistoryAnglesProperty =
        AvaloniaProperty.Register<ToolfaceDialControl, IReadOnlyList<ToolfaceHistoryPoint>?>(nameof(HistoryAngles));

    public static readonly StyledProperty<bool> IsDarkThemeProperty =
        AvaloniaProperty.Register<ToolfaceDialControl, bool>(nameof(IsDarkTheme), true);

    public static readonly StyledProperty<bool> IsLowReliabilityProperty =
        AvaloniaProperty.Register<ToolfaceDialControl, bool>(nameof(IsLowReliability), false);

    public static readonly StyledProperty<bool> IsAngleValidProperty =
        AvaloniaProperty.Register<ToolfaceDialControl, bool>(nameof(IsAngleValid), true);

    public static readonly StyledProperty<ToolfaceAngleFormat> AngleFormatProperty =
        AvaloniaProperty.Register<ToolfaceDialControl, ToolfaceAngleFormat>(
            nameof(AngleFormat), ToolfaceAngleFormat.Range0To360);

    public static readonly StyledProperty<double> OffsetDegProperty =
        AvaloniaProperty.Register<ToolfaceDialControl, double>(nameof(OffsetDeg), 0.0);

    public static readonly StyledProperty<bool> TargetEnabledProperty =
        AvaloniaProperty.Register<ToolfaceDialControl, bool>(nameof(TargetEnabled), false);

    public static readonly StyledProperty<double> TargetAngleDegProperty =
        AvaloniaProperty.Register<ToolfaceDialControl, double>(nameof(TargetAngleDeg), 0.0);

    public static readonly StyledProperty<double> ToleranceDegProperty =
        AvaloniaProperty.Register<ToolfaceDialControl, double>(
            nameof(ToleranceDeg), ToolfaceSettingsHelper.DefaultToleranceDeg);

    public static readonly StyledProperty<bool> ShowCrosshairsProperty =
        AvaloniaProperty.Register<ToolfaceDialControl, bool>(nameof(ShowCrosshairs), true);

    public static readonly StyledProperty<bool> HistoryMatchChannelProperty =
        AvaloniaProperty.Register<ToolfaceDialControl, bool>(nameof(HistoryMatchChannel), false);

    public static readonly StyledProperty<bool> IsFrozenProperty =
        AvaloniaProperty.Register<ToolfaceDialControl, bool>(nameof(IsFrozen), false);

    public static readonly StyledProperty<string> ElapsedTextProperty =
        AvaloniaProperty.Register<ToolfaceDialControl, string>(nameof(ElapsedText), "—");

    public static readonly StyledProperty<IReadOnlyList<double>?> HistoryFreshnessProperty =
        AvaloniaProperty.Register<ToolfaceDialControl, IReadOnlyList<double>?>(nameof(HistoryFreshness));

    public static readonly StyledProperty<double?> PreviewTargetAngleDegProperty =
        AvaloniaProperty.Register<ToolfaceDialControl, double?>(nameof(PreviewTargetAngleDeg));

    static ToolfaceDialControl()
    {
        AffectsRender<ToolfaceDialControl>(
            AngleDegProperty,
            ReliabilityPctProperty,
            LatencyMsProperty,
            ChannelProperty,
            HistoryAnglesProperty,
            IsDarkThemeProperty,
            IsLowReliabilityProperty,
            IsAngleValidProperty,
            AngleFormatProperty,
            OffsetDegProperty,
            TargetEnabledProperty,
            TargetAngleDegProperty,
            ToleranceDegProperty,
            ShowCrosshairsProperty,
            HistoryMatchChannelProperty,
            IsFrozenProperty,
            ElapsedTextProperty,
            HistoryFreshnessProperty,
            PreviewTargetAngleDegProperty);
    }

    public ToolfaceDialControl()
    {
        ActualThemeVariantChanged += (_, _) => InvalidateVisual();
    }

    public double AngleDeg
    {
        get => GetValue(AngleDegProperty);
        set => SetValue(AngleDegProperty, value);
    }

    public int ReliabilityPct
    {
        get => GetValue(ReliabilityPctProperty);
        set => SetValue(ReliabilityPctProperty, value);
    }

    public double LatencyMs
    {
        get => GetValue(LatencyMsProperty);
        set => SetValue(LatencyMsProperty, value);
    }

    public DspToolfaceChannel Channel
    {
        get => GetValue(ChannelProperty);
        set => SetValue(ChannelProperty, value);
    }

    public IReadOnlyList<ToolfaceHistoryPoint>? HistoryAngles
    {
        get => GetValue(HistoryAnglesProperty);
        set => SetValue(HistoryAnglesProperty, value);
    }

    public bool IsDarkTheme
    {
        get => GetValue(IsDarkThemeProperty);
        set => SetValue(IsDarkThemeProperty, value);
    }

    public bool IsLowReliability
    {
        get => GetValue(IsLowReliabilityProperty);
        set => SetValue(IsLowReliabilityProperty, value);
    }

    public bool IsAngleValid
    {
        get => GetValue(IsAngleValidProperty);
        set => SetValue(IsAngleValidProperty, value);
    }

    public ToolfaceAngleFormat AngleFormat
    {
        get => GetValue(AngleFormatProperty);
        set => SetValue(AngleFormatProperty, value);
    }

    public double OffsetDeg
    {
        get => GetValue(OffsetDegProperty);
        set => SetValue(OffsetDegProperty, value);
    }

    public bool TargetEnabled
    {
        get => GetValue(TargetEnabledProperty);
        set => SetValue(TargetEnabledProperty, value);
    }

    public double TargetAngleDeg
    {
        get => GetValue(TargetAngleDegProperty);
        set => SetValue(TargetAngleDegProperty, value);
    }

    public double ToleranceDeg
    {
        get => GetValue(ToleranceDegProperty);
        set => SetValue(ToleranceDegProperty, value);
    }

    public bool ShowCrosshairs
    {
        get => GetValue(ShowCrosshairsProperty);
        set => SetValue(ShowCrosshairsProperty, value);
    }

    public bool HistoryMatchChannel
    {
        get => GetValue(HistoryMatchChannelProperty);
        set => SetValue(HistoryMatchChannelProperty, value);
    }

    public bool IsFrozen
    {
        get => GetValue(IsFrozenProperty);
        set => SetValue(IsFrozenProperty, value);
    }

    public string ElapsedText
    {
        get => GetValue(ElapsedTextProperty);
        set => SetValue(ElapsedTextProperty, value);
    }

    public IReadOnlyList<double>? HistoryFreshness
    {
        get => GetValue(HistoryFreshnessProperty);
        set => SetValue(HistoryFreshnessProperty, value);
    }

    public double? PreviewTargetAngleDeg
    {
        get => GetValue(PreviewTargetAngleDegProperty);
        set => SetValue(PreviewTargetAngleDegProperty, value);
    }

    /// <summary>
    /// Converts a pointer position relative to the dial control into a compass angle (0° at top, clockwise).
    /// Returns false if the point lies outside the dial bounds or right on the dead center (&lt; 4 px).
    /// </summary>
    public static bool TryComputeAngleFromPoint(Size boundsSize, Point point, out double angleDeg)
    {
        angleDeg = 0.0;
        if (boundsSize.Width < 60.0 || boundsSize.Height < 60.0)
            return false;
        if (point.X < 0.0 || point.Y < 0.0 || point.X > boundsSize.Width || point.Y > boundsSize.Height)
            return false;

        double dx = point.X - boundsSize.Width * 0.5;
        double dy = point.Y - boundsSize.Height * 0.5;
        if (dx * dx + dy * dy < 16.0)
            return false;

        double deg = Math.Atan2(dy, dx) * 180.0 / Math.PI + 90.0;
        double normalized = ToolfaceSettingsHelper.NormalizeAngle360(deg);
        double rounded = Math.Round(normalized, 0, MidpointRounding.AwayFromZero);
        angleDeg = rounded >= 360.0 ? 0.0 : rounded;
        return true;
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);

        double w = Bounds.Width;
        double h = Bounds.Height;
        double size = Math.Min(w, h);
        if (size < 60)
            return;

        Point center = new(w * 0.5, h * 0.5);
        double outerRadius = (size * 0.5) - 12.0;
        double innerRadius = outerRadius * 0.62;

        bool dark = IsSet(IsDarkThemeProperty) ? IsDarkTheme : ActualThemeVariant != ThemeVariant.Light;
        var faceBg = new SolidColorBrush(dark ? Color.Parse("#0F151D") : Color.Parse("#FFFFFF"));
        var ringColor = dark ? Color.Parse("#2B384A") : Color.Parse("#94A3B8");
        var tickMajorColor = dark ? Color.Parse("#CBD5E1") : Color.Parse("#334155");
        var tickMinorColor = dark ? Color.Parse("#475569") : Color.Parse("#94A3B8");
        var textPrimary = new SolidColorBrush(dark ? Color.Parse("#F8FAFC") : Color.Parse("#0F172A"));
        var textMuted = new SolidColorBrush(dark ? Color.Parse("#94A3B8") : Color.Parse("#475569"));

        Color accentColor = ResolveChannelAccentColor(Channel, dark);

        bool lowRel = IsLowReliability;
        Color lowRelColor = dark ? Color.FromArgb(174, 0xE5, 0x6B, 0x6F) : Color.FromArgb(174, 0xA3, 0x2D, 0x2D);
        var accentBrush = new SolidColorBrush(accentColor);
        var readoutBrush = lowRel ? new SolidColorBrush(lowRelColor) : textPrimary;
        var needleBrush = lowRel ? new SolidColorBrush(lowRelColor) : accentBrush;
        var modeBrush = lowRel ? new SolidColorBrush(lowRelColor) : accentBrush;
        var metaBrush = lowRel ? new SolidColorBrush(lowRelColor) : textMuted;
        var ringPen = new Pen(new SolidColorBrush(ringColor), 2.0);
        var majorPen = new Pen(new SolidColorBrush(tickMajorColor), 2.0);
        var minorPen = new Pen(new SolidColorBrush(tickMinorColor), 1.0);
        var crossPen = new Pen(new SolidColorBrush(ringColor), 1.0, DashStyle.Dash);

        // Dial background & outer ring
        context.DrawEllipse(faceBg, ringPen, center, outerRadius, outerRadius);

        bool hasValidAngle = IsAngleValid;
        double offset = double.IsFinite(OffsetDeg) ? OffsetDeg : 0.0;
        double displayedAngle = ToolfaceSettingsHelper.NormalizeAngle360(AngleDeg + offset);

        // Optional Target Steering Sector (annular wedge + outer rim marker)
        if (TargetEnabled)
        {
            DrawTargetSector(context, center, innerRadius, outerRadius, TargetAngleDeg, ToleranceDeg, displayedAngle, hasValidAngle, dark);
        }

        // Preview target direction ray while mouse right-click context menu is open
        if (PreviewTargetAngleDeg is { } previewDeg && double.IsFinite(previewDeg))
        {
            double pRad = (ToolfaceSettingsHelper.NormalizeAngle360(previewDeg) - 90.0) * Math.PI / 180.0;
            Color previewColor = dark ? Color.Parse("#34D399") : Color.Parse("#059669");
            var previewBrush = new SolidColorBrush(Color.FromArgb(220, previewColor.R, previewColor.G, previewColor.B));
            var previewPen = new Pen(previewBrush, 1.8, DashStyle.Dash);
            Point pIn = new(center.X + Math.Cos(pRad) * (innerRadius * 0.88), center.Y + Math.Sin(pRad) * (innerRadius * 0.88));
            Point pOut = new(center.X + Math.Cos(pRad) * outerRadius, center.Y + Math.Sin(pRad) * outerRadius);
            context.DrawLine(previewPen, pIn, pOut);
            context.DrawEllipse(faceBg, new Pen(previewBrush, 2.0), pOut, 4.5, 4.5);
        }

        if (ShowCrosshairs)
        {
            context.DrawEllipse(null, new Pen(new SolidColorBrush(ringColor), 1.0), center, innerRadius, innerRadius);
            context.DrawLine(crossPen, new Point(center.X - outerRadius, center.Y), new Point(center.X + outerRadius, center.Y));
            context.DrawLine(crossPen, new Point(center.X, center.Y - outerRadius), new Point(center.X, center.Y + outerRadius));
        }

        // 360° compass ticks (every 10°, major every 30°)
        var labelTypeface = new Typeface("Consolas", FontStyle.Normal, FontWeight.SemiBold);
        bool signedScale = AngleFormat == ToolfaceAngleFormat.SignedLeftRight;
        for (int deg = 0; deg < 360; deg += 10)
        {
            bool isMajor = deg % 30 == 0;
            if (!isMajor && !ShowCrosshairs)
                continue;

            double rad = (deg - 90.0) * Math.PI / 180.0;
            double r1 = outerRadius;
            double r2 = outerRadius - (isMajor ? 11.0 : 6.0);

            Point p1 = new(center.X + Math.Cos(rad) * r1, center.Y + Math.Sin(rad) * r1);
            Point p2 = new(center.X + Math.Cos(rad) * r2, center.Y + Math.Sin(rad) * r2);
            context.DrawLine(isMajor ? majorPen : minorPen, p1, p2);

            if (deg % 90 == 0)
            {
                string cardinal = deg switch
                {
                    0 => Channel == DspToolfaceChannel.Magnetic ? "N" : "0°",
                    90 => signedScale ? "90°П" : "90°",
                    180 => "180°",
                    270 => signedScale ? "90°Л" : "270°",
                    _ => deg.ToString(CultureInfo.InvariantCulture)
                };

                var ft = new FormattedText(
                    cardinal,
                    CultureInfo.InvariantCulture,
                    FlowDirection.LeftToRight,
                    labelTypeface,
                    11.0,
                    deg == 0 ? accentBrush : textMuted);

                double lr = outerRadius - 22.0;
                Point lp = new(
                    center.X + Math.Cos(rad) * lr - ft.Width * 0.5,
                    center.Y + Math.Sin(rad) * lr - ft.Height * 0.5);
                context.DrawText(ft, lp);
            }
        }

        // History trail dots (each dot keeps its own channel color and ages smoothly at synchronized OTK cadence)
        if (HistoryAngles is { Count: > 0 } trail)
        {
            IReadOnlyList<double>? freshness = HistoryFreshness;
            bool useFreshness = freshness is not null && freshness.Count == trail.Count;
            bool matchOnly = HistoryMatchChannel;
            int visibleCount = 0;
            if (!useFreshness)
            {
                if (matchOnly)
                {
                    for (int i = 0; i < trail.Count; i++)
                    {
                        if (trail[i].Channel == Channel)
                            visibleCount++;
                    }
                }
                else
                {
                    visibleCount = trail.Count;
                }
            }

            if (useFreshness || visibleCount > 0)
            {
                int idx = 0;
                for (int i = 0; i < trail.Count; i++)
                {
                    ToolfaceHistoryPoint pt = trail[i];
                    if (matchOnly && pt.Channel != Channel)
                        continue;

                    double ptAngle = ToolfaceSettingsHelper.NormalizeAngle360(pt.AngleDeg + offset);
                    double rad = (ptAngle - 90.0) * Math.PI / 180.0;
                    double t = useFreshness
                        ? Math.Clamp(freshness![i], 0.0, 1.0)
                        : (double)(idx + 1) / (visibleCount + 1);
                    idx++;
                    double dotR = outerRadius * (0.70 + 0.16 * t);
                    double dotSize = 2.0 + 3.5 * t;
                    byte alpha = (byte)Math.Clamp((int)Math.Round(24.0 + 206.0 * t), 0, 255);

                    Color dotColor = ResolveChannelAccentColor(pt.Channel, dark);
                    var dotBrush = new SolidColorBrush(Color.FromArgb(alpha, dotColor.R, dotColor.G, dotColor.B));
                    Point dp = new(center.X + Math.Cos(rad) * dotR, center.Y + Math.Sin(rad) * dotR);
                    context.DrawEllipse(dotBrush, null, dp, dotSize, dotSize);
                }
            }
        }

        // Primary needle
        if (hasValidAngle)
        {
            double angleRad = (displayedAngle - 90.0) * Math.PI / 180.0;
            Point tip = new(
                center.X + Math.Cos(angleRad) * (outerRadius - 6.0),
                center.Y + Math.Sin(angleRad) * (outerRadius - 6.0));
            Point innerBase = new(
                center.X + Math.Cos(angleRad) * (innerRadius * 0.85),
                center.Y + Math.Sin(angleRad) * (innerRadius * 0.85));

            context.DrawLine(new Pen(needleBrush, 4.0, lineCap: PenLineCap.Round), innerBase, tip);
            context.DrawEllipse(needleBrush, new Pen(faceBg, 2.0), tip, 5.5, 5.5);
        }

        // Center digital readout
        string modeLabel = Channel switch
        {
            DspToolfaceChannel.Magnetic => "MTF (МАГН.)",
            DspToolfaceChannel.Static => "OTKu (СТАТ.)",
            _ => "GTF (ГРАВ.)"
        };

        var modeText = new FormattedText(
            modeLabel,
            CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            labelTypeface,
            11.0,
            modeBrush);
        context.DrawText(modeText, new Point(center.X - modeText.Width * 0.5, center.Y - 34.0));

        string angleStr = hasValidAngle
            ? ToolfaceSettingsHelper.FormatAngle(displayedAngle, AngleFormat)
            : "Н/Д";
        double angleFontSize = signedScale
            ? Math.Clamp(size * 0.095, 16.0, 28.0)
            : Math.Clamp(size * 0.115, 20.0, 34.0);

        var angleText = new FormattedText(
            angleStr,
            CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            new Typeface("Consolas", FontStyle.Normal, FontWeight.Bold),
            angleFontSize,
            hasValidAngle ? readoutBrush : (lowRel ? readoutBrush : textMuted));
        context.DrawText(angleText, new Point(center.X - angleText.Width * 0.5, center.Y - angleText.Height * 0.5));

        string elapsedStr = string.IsNullOrWhiteSpace(ElapsedText) ? "—" : ElapsedText;
        string metaStr = $"ДСП {ReliabilityPct}%  •  {elapsedStr}";
        var metaText = new FormattedText(
            metaStr,
            CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            labelTypeface,
            10.5,
            metaBrush);
        context.DrawText(metaText, new Point(center.X - metaText.Width * 0.5, center.Y + 22.0));

        // Corner status badges (offset / target / pause)
        if (Math.Abs(offset) >= 0.05)
        {
            string offStr = string.Create(CultureInfo.InvariantCulture, $"Δ {offset:+0.#;-0.#;0}°");
            DrawCornerBadge(context, offStr, dark ? Color.Parse("#334155") : Color.Parse("#475569"), 4, 4, labelTypeface);
        }

        if (TargetEnabled)
        {
            string tgtStr = string.Create(CultureInfo.InvariantCulture, $"Цель {ToolfaceSettingsHelper.NormalizeAngle360(TargetAngleDeg):0.#}° ±{ToleranceDeg:0}°");
            double yPos = Math.Abs(offset) >= 0.05 ? 24 : 4;
            DrawCornerBadge(context, tgtStr, dark ? Color.Parse("#065F46") : Color.Parse("#047857"), 4, yPos, labelTypeface);
        }

        if (IsFrozen)
        {
            var ft = new FormattedText("ПАУЗА", CultureInfo.InvariantCulture, FlowDirection.LeftToRight, labelTypeface, 9.0, Brushes.White);
            double badgeW = ft.Width + 10;
            DrawCornerBadge(context, "ПАУЗА", dark ? Color.Parse("#B45309") : Color.Parse("#D97706"), Math.Max(4, w - badgeW - 4), 4, labelTypeface);
        }
    }

    private static void DrawTargetSector(
        DrawingContext context,
        Point center,
        double innerRadius,
        double outerRadius,
        double targetDeg,
        double tolDeg,
        double currentDeg,
        bool hasValidAngle,
        bool dark)
    {
        double tol = Math.Clamp(double.IsFinite(tolDeg) ? tolDeg : ToolfaceSettingsHelper.DefaultToleranceDeg, 1.0, 90.0);
        double target = ToolfaceSettingsHelper.NormalizeAngle360(targetDeg);

        double diff = Math.Abs(ToolfaceSettingsHelper.ToSignedAngle180(currentDeg - target));
        bool onTarget = hasValidAngle && diff <= tol;

        Color sectorBase = onTarget
            ? (dark ? Color.Parse("#10B981") : Color.Parse("#059669"))
            : (dark ? Color.Parse("#34D399") : Color.Parse("#0D9488"));

        var sectorFill = new SolidColorBrush(Color.FromArgb(onTarget ? (byte)64 : (byte)38, sectorBase.R, sectorBase.G, sectorBase.B));
        var sectorEdgePen = new Pen(new SolidColorBrush(Color.FromArgb(165, sectorBase.R, sectorBase.G, sectorBase.B)), 1.4);
        var centerPen = new Pen(new SolidColorBrush(Color.FromArgb(220, sectorBase.R, sectorBase.G, sectorBase.B)), 2.0, DashStyle.Dash);

        int steps = Math.Max(8, (int)Math.Ceiling((tol * 2.0) / 3.0));
        double startDeg = target - tol;
        double endDeg = target + tol;

        var geo = new StreamGeometry();
        using (var gctx = geo.Open())
        {
            for (int i = 0; i <= steps; i++)
            {
                double aDeg = startDeg + (endDeg - startDeg) * i / steps;
                double rad = (aDeg - 90.0) * Math.PI / 180.0;
                Point pt = new(center.X + Math.Cos(rad) * outerRadius, center.Y + Math.Sin(rad) * outerRadius);
                if (i == 0)
                    gctx.BeginFigure(pt, true);
                else
                    gctx.LineTo(pt);
            }
            for (int i = steps; i >= 0; i--)
            {
                double aDeg = startDeg + (endDeg - startDeg) * i / steps;
                double rad = (aDeg - 90.0) * Math.PI / 180.0;
                Point pt = new(center.X + Math.Cos(rad) * innerRadius, center.Y + Math.Sin(rad) * innerRadius);
                gctx.LineTo(pt);
            }
            gctx.EndFigure(true);
        }

        context.DrawGeometry(sectorFill, sectorEdgePen, geo);

        double tgtRad = (target - 90.0) * Math.PI / 180.0;
        Point tgtIn = new(center.X + Math.Cos(tgtRad) * innerRadius, center.Y + Math.Sin(tgtRad) * innerRadius);
        Point tgtOut = new(center.X + Math.Cos(tgtRad) * outerRadius, center.Y + Math.Sin(tgtRad) * outerRadius);
        context.DrawLine(centerPen, tgtIn, tgtOut);
        context.DrawEllipse(new SolidColorBrush(sectorBase), null, tgtOut, 3.5, 3.5);
    }

    private static void DrawCornerBadge(DrawingContext context, string text, Color bgColor, double x, double y, Typeface typeface)
    {
        var ft = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, typeface, 9.0, Brushes.White);
        var rect = new Rect(x, y, ft.Width + 10, ft.Height + 2);
        context.FillRectangle(new SolidColorBrush(bgColor), rect, 3.0f);
        context.DrawText(ft, new Point(x + 5, y + 1));
    }

    private static Color ResolveChannelAccentColor(DspToolfaceChannel channel, bool dark) => channel switch
    {
        DspToolfaceChannel.Magnetic => dark ? Color.Parse("#22D3EE") : Color.Parse("#0284C7"),
        DspToolfaceChannel.Static => dark ? Color.Parse("#10B981") : Color.Parse("#047857"),
        _ => dark ? Color.Parse("#F59E0B") : Color.Parse("#B45309")
    };
}
