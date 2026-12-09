using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;

namespace ProvodkaNG.Desktop.Controls;

/// <summary>
/// Live Correlation Diagnostic Control:
/// - Top strip: Sync Preamble (СП) correlation history (%) + DCP threshold line + PIK5 drift.
/// - Bottom chart: All 16 RM(1,4) orthogonal code correlations (-100%..+100%) from AVX2 SoftCorrelator.
/// </summary>
public sealed class CorrelationControl : Control
{
    public static readonly StyledProperty<int[]?> LiveSyncCorrTraceProperty =
        AvaloniaProperty.Register<CorrelationControl, int[]?>(nameof(LiveSyncCorrTrace));

    public static readonly StyledProperty<int> LiveSyncPeakPctProperty =
        AvaloniaProperty.Register<CorrelationControl, int>(nameof(LiveSyncPeakPct), 0);

    public static readonly StyledProperty<int[]?> CodeScoresPctProperty =
        AvaloniaProperty.Register<CorrelationControl, int[]?>(nameof(CodeScoresPct));

    public static readonly StyledProperty<IReadOnlyList<int>?> SyncCorrHistoryProperty =
        AvaloniaProperty.Register<CorrelationControl, IReadOnlyList<int>?>(nameof(SyncCorrHistory));

    public static readonly StyledProperty<int> WinningCode5BitProperty =
        AvaloniaProperty.Register<CorrelationControl, int>(nameof(WinningCode5Bit), -1);

    public static readonly StyledProperty<int> DcpThresholdProperty =
        AvaloniaProperty.Register<CorrelationControl, int>(nameof(DcpThreshold), 55);

    public static readonly StyledProperty<int> LatestSyncCorrPctProperty =
        AvaloniaProperty.Register<CorrelationControl, int>(nameof(LatestSyncCorrPct), 0);

    public static readonly StyledProperty<int> LastPikDriftProperty =
        AvaloniaProperty.Register<CorrelationControl, int>(nameof(LastPikDrift), 0);

    public static readonly StyledProperty<bool> IsDarkThemeProperty =
        AvaloniaProperty.Register<CorrelationControl, bool>(nameof(IsDarkTheme), true);

    public static readonly StyledProperty<string> SpStatusBadgeProperty =
        AvaloniaProperty.Register<CorrelationControl, string>(nameof(SpStatusBadge), string.Empty);

    public static readonly StyledProperty<bool> IsSpSynchronizedProperty =
        AvaloniaProperty.Register<CorrelationControl, bool>(nameof(IsSpSynchronized), false);

    public static readonly StyledProperty<bool> IsSpSyncLostProperty =
        AvaloniaProperty.Register<CorrelationControl, bool>(nameof(IsSpSyncLost), false);

    public static readonly StyledProperty<string> SyncStatusTextProperty =
        AvaloniaProperty.Register<CorrelationControl, string>(nameof(SyncStatusText), string.Empty);

    static CorrelationControl()
    {
        AffectsRender<CorrelationControl>(
            LiveSyncCorrTraceProperty,
            LiveSyncPeakPctProperty,
            CodeScoresPctProperty,
            SyncCorrHistoryProperty,
            WinningCode5BitProperty,
            DcpThresholdProperty,
            LatestSyncCorrPctProperty,
            LastPikDriftProperty,
            IsDarkThemeProperty,
            SpStatusBadgeProperty,
            IsSpSynchronizedProperty,
            IsSpSyncLostProperty,
            SyncStatusTextProperty);
    }

    public CorrelationControl()
    {
        MinHeight = 140;
        ClipToBounds = true;
        ActualThemeVariantChanged += (_, _) => InvalidateVisual();
    }

    public int[]? LiveSyncCorrTrace
    {
        get => GetValue(LiveSyncCorrTraceProperty);
        set => SetValue(LiveSyncCorrTraceProperty, value);
    }

    public int LiveSyncPeakPct
    {
        get => GetValue(LiveSyncPeakPctProperty);
        set => SetValue(LiveSyncPeakPctProperty, value);
    }

    public int[]? CodeScoresPct
    {
        get => GetValue(CodeScoresPctProperty);
        set => SetValue(CodeScoresPctProperty, value);
    }

    public IReadOnlyList<int>? SyncCorrHistory
    {
        get => GetValue(SyncCorrHistoryProperty);
        set => SetValue(SyncCorrHistoryProperty, value);
    }

    public int WinningCode5Bit
    {
        get => GetValue(WinningCode5BitProperty);
        set => SetValue(WinningCode5BitProperty, value);
    }

    public int DcpThreshold
    {
        get => GetValue(DcpThresholdProperty);
        set => SetValue(DcpThresholdProperty, value);
    }

    public int LatestSyncCorrPct
    {
        get => GetValue(LatestSyncCorrPctProperty);
        set => SetValue(LatestSyncCorrPctProperty, value);
    }

    public int LastPikDrift
    {
        get => GetValue(LastPikDriftProperty);
        set => SetValue(LastPikDriftProperty, value);
    }

    public bool IsDarkTheme
    {
        get => GetValue(IsDarkThemeProperty);
        set => SetValue(IsDarkThemeProperty, value);
    }

    public string SpStatusBadge
    {
        get => GetValue(SpStatusBadgeProperty);
        set => SetValue(SpStatusBadgeProperty, value);
    }

    public bool IsSpSynchronized
    {
        get => GetValue(IsSpSynchronizedProperty);
        set => SetValue(IsSpSynchronizedProperty, value);
    }

    public bool IsSpSyncLost
    {
        get => GetValue(IsSpSyncLostProperty);
        set => SetValue(IsSpSyncLostProperty, value);
    }

    public string SyncStatusText
    {
        get => GetValue(SyncStatusTextProperty);
        set => SetValue(SyncStatusTextProperty, value);
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);

        double w = Bounds.Width;
        double h = Bounds.Height;
        if (w < 80 || h < 70)
            return;

        bool dark = IsSet(IsDarkThemeProperty) ? IsDarkTheme : ActualThemeVariant != ThemeVariant.Light;
        var bg = new SolidColorBrush(dark ? Color.Parse("#090D12") : Color.Parse("#FFFFFF"));
        var gridPen = new Pen(new SolidColorBrush(dark ? Color.Parse("#1E293B") : Color.Parse("#E2E8F0")), 1.0);
        var zeroPen = new Pen(new SolidColorBrush(dark ? Color.Parse("#334155") : Color.Parse("#94A3B8")), 1.2);
        var mutedBrush = new SolidColorBrush(dark ? Color.Parse("#94A3B8") : Color.Parse("#475569"));
        var okBrush = new SolidColorBrush(dark ? Color.Parse("#10B981") : Color.Parse("#047857"));
        var warnBrush = new SolidColorBrush(dark ? Color.Parse("#F59E0B") : Color.Parse("#B45309"));
        var alarmBrush = new SolidColorBrush(dark ? Color.Parse("#EF4444") : Color.Parse("#B91C1C"));
        var barIdleBrush = new SolidColorBrush(dark ? Color.Parse("#334155") : Color.Parse("#94A3B8"));
        var barWinPosBrush = new SolidColorBrush(dark ? Color.Parse("#10B981") : Color.Parse("#047857"));
        var barWinNegBrush = new SolidColorBrush(dark ? Color.Parse("#22D3EE") : Color.Parse("#0284C7"));
        var typeface = new Typeface("Consolas", FontStyle.Normal, FontWeight.SemiBold);

        context.FillRectangle(bg, new Rect(0, 0, w, h));

        double padL = 32;
        double padR = 10;
        double plotW = Math.Max(10, w - padL - padR);

        bool synced = IsSpSynchronized || WinningCode5Bit >= 0;
        bool syncLost = !synced && IsSpSyncLost;

        // --- TOP ZONE (38%): Live |СП| Correlation + Locked Peaks ---
        double topY = 22;
        double topH = Math.Max(32, (h - 46) * 0.38);
        int thr = Math.Clamp(DcpThreshold, 0, 100);

        string badge = string.IsNullOrWhiteSpace(SpStatusBadge) ? string.Empty : $"   [{SpStatusBadge}]";
        string spHeaderStr = syncLost
            ? $"СП: ПОТЕРЯ СИНХРОНИЗАЦИИ   Пик: {LiveSyncPeakPct}%   Порог: {thr}%{badge}"
            : !synced
                ? $"СП: нет синхронизации   Пик: {LiveSyncPeakPct}%   Порог: {thr}%{badge}"
                : $"СП: захв. {LatestSyncCorrPct}%   Пик: {LiveSyncPeakPct}%   Порог: {thr}%   Дрейф: {LastPikDrift:+#;-#;0}{badge}";
        IBrush spHeaderBrush = syncLost ? alarmBrush : (synced ? okBrush : warnBrush);

        var spHeader = new FormattedText(
            spHeaderStr,
            CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            typeface,
            10.5,
            spHeaderBrush);
        context.DrawText(spHeader, new Point(padL, 4));

        context.DrawRectangle(null, gridPen, new Rect(padL, topY, plotW, topH));
        double halfTopY = topY + topH * 0.5;
        context.DrawLine(gridPen, new Point(padL, halfTopY), new Point(padL + plotW, halfTopY));
        if (LiveSyncCorrTrace is { Length: 53 } profile)
        {
            double scale = Math.Max(1, profile.Max(v => Math.Abs(v)));
            int center = profile.Length / 2;
            int polarity = profile[center] < 0 ? -1 : 1;
            double slot = plotW / profile.Length;
            double width = slot * 0.65;
            for (int i = 0; i < profile.Length; ++i)
            {
                double height = profile[i] * polarity / scale * topH * 0.47;
                if (height == 0) continue;
                double x = padL + (i + 0.5) * slot - width / 2;
                var brush = i == center ? (polarity < 0 ? barWinNegBrush : barWinPosBrush) : barIdleBrush;
                context.FillRectangle(brush, new Rect(x, halfTopY - Math.Max(0, height), width, Math.Abs(height)));
            }
        }

        // --- BOTTOM ZONE (65%): 16 RM(1,4) Orthogonal Code Bars ---
        double botHeaderY = topY + topH + 6;
        string winLabel = WinningCode5Bit >= 0
            ? $"Коды (16)   Победитель: C{WinningCode5Bit & 0x0F} ({WinningCode5Bit:X2}, {(WinningCode5Bit >= 16 ? "-" : "+")})"
            : syncLost
                ? "Коды (16) — ПОТЕРЯ СИНХРОНИЗАЦИИ СП"
                : !synced
                    ? "Коды (16) — нет синхронизации СП"
                    : "Коды (16) — ожидание вектора...";
        IBrush rmHeaderBrush = syncLost ? alarmBrush : (WinningCode5Bit >= 0 ? mutedBrush : (!synced ? warnBrush : mutedBrush));

        var rmHeader = new FormattedText(winLabel, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, typeface, 10.5, rmHeaderBrush);
        context.DrawText(rmHeader, new Point(padL, botHeaderY));

        double botY = botHeaderY + 16;
        double botH = Math.Max(28, h - botY - 18);
        double midY = botY + botH * 0.5;

        var botRect = new Rect(padL, botY, plotW, botH);
        if (syncLost)
        {
            Color tint = dark ? Color.FromArgb(26, 0xEF, 0x44, 0x44) : Color.FromArgb(20, 0xB9, 0x1C, 0x1C);
            context.FillRectangle(new SolidColorBrush(tint), botRect);
            context.DrawRectangle(null, new Pen(alarmBrush, 1.0), botRect);
        }
        else
        {
            context.DrawRectangle(null, gridPen, botRect);
        }
        context.DrawLine(zeroPen, new Point(padL, midY), new Point(padL + plotW, midY));

        // +100% / 0 / -100% axis ticks
        context.DrawText(new FormattedText("+100", CultureInfo.InvariantCulture, FlowDirection.LeftToRight, typeface, 8.5, mutedBrush), new Point(2, botY - 4));
        context.DrawText(new FormattedText("0", CultureInfo.InvariantCulture, FlowDirection.LeftToRight, typeface, 8.5, mutedBrush), new Point(16, midY - 5));
        context.DrawText(new FormattedText("-100", CultureInfo.InvariantCulture, FlowDirection.LeftToRight, typeface, 8.5, mutedBrush), new Point(2, botY + botH - 8));

        int[]? scores = CodeScoresPct;
        int winBase = WinningCode5Bit >= 0 ? (WinningCode5Bit & 0x0F) : -1;
        double slotW = plotW / 16.0;
        double barW = Math.Max(4.0, slotW * 0.65);

        for (int c = 0; c < 16; c++)
        {
            double cx = padL + c * slotW + (slotW - barW) * 0.5;
            int val = (scores is not null && c < scores.Length) ? Math.Clamp(scores[c], -100, 100) : 0;
            double barH = Math.Abs(val) / 100.0 * (botH * 0.46);
            double by = val >= 0 ? midY - barH : midY;

            IBrush brush = c == winBase
                ? (val >= 0 ? barWinPosBrush : barWinNegBrush)
                : barIdleBrush;

            if (barH >= 1.0)
            {
                context.FillRectangle(brush, new Rect(cx, by, barW, barH));
            }

            var cLbl = new FormattedText(c.ToString("X", CultureInfo.InvariantCulture), CultureInfo.InvariantCulture, FlowDirection.LeftToRight, typeface, 9.0, c == winBase ? okBrush : mutedBrush);
            context.DrawText(cLbl, new Point(padL + c * slotW + (slotW - cLbl.Width) * 0.5, botY + botH + 2));
        }

        if (WinningCode5Bit < 0 && !synced)
        {
            string overlayMsg = !string.IsNullOrWhiteSpace(SyncStatusText)
                ? SyncStatusText
                : (syncLost ? "Синхронизация СП потеряна — поиск СП..." : "Ожидание синхронизации СП...");
            var overlayFt = new FormattedText(
                overlayMsg,
                CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight,
                typeface,
                11.0,
                syncLost ? alarmBrush : mutedBrush);

            using (context.PushClip(botRect))
            {
                double ox = padL + Math.Max(6, (plotW - overlayFt.Width) * 0.5);
                double oy = botY + Math.Max(4, (botH - overlayFt.Height) * 0.5);
                var pillRect = new Rect(ox - 8, oy - 3, overlayFt.Width + 16, overlayFt.Height + 6);
                Color pillBg = dark ? Color.FromArgb(215, 0x0F, 0x15, 0x1D) : Color.FromArgb(230, 0xF8, 0xFA, 0xFC);
                context.FillRectangle(new SolidColorBrush(pillBg), pillRect, 4.0f);
                if (syncLost)
                    context.DrawRectangle(null, new Pen(alarmBrush, 1.0), pillRect, 4.0f, 4.0f);
                context.DrawText(overlayFt, new Point(ox, oy));
            }
        }
    }
}
