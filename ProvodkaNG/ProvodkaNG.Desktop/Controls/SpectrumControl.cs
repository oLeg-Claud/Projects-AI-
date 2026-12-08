using System.Globalization;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Styling;
using ProvodkaNG.Core;
using ProvodkaNG.Desktop.Services;

namespace ProvodkaNG.Desktop.Controls;

/// <summary>
/// Real-time FFT Spectrum &amp; Spectrogram (waterfall) analyzer window
/// supporting Spectrum, Spectrogram, and Combined split views, selectable
/// signal source (FIR / RAW), frequency span, dB floor, color palette,
/// peak-hold envelope, and active carrier frequency marker.
/// </summary>
public sealed class SpectrumControl : Control
{
    public static readonly StyledProperty<SpectrumSnapshot?> SpectrumProperty =
        AvaloniaProperty.Register<SpectrumControl, SpectrumSnapshot?>(nameof(Spectrum));

    public static readonly StyledProperty<IReadOnlyList<SpectrogramSlice>?> SpectrogramHistoryProperty =
        AvaloniaProperty.Register<SpectrumControl, IReadOnlyList<SpectrogramSlice>?>(nameof(SpectrogramHistory));

    public static readonly StyledProperty<double[]?> PeakHoldDbProperty =
        AvaloniaProperty.Register<SpectrumControl, double[]?>(nameof(PeakHoldDb));

    public static readonly StyledProperty<double> CarrierFreqHzProperty =
        AvaloniaProperty.Register<SpectrumControl, double>(nameof(CarrierFreqHz), 5.0);

    public static readonly StyledProperty<SpectrumDisplayMode> DisplayModeProperty =
        AvaloniaProperty.Register<SpectrumControl, SpectrumDisplayMode>(
            nameof(DisplayMode), SpectrumDisplayMode.Spectrum);

    public static readonly StyledProperty<SpectrumSignalSource> SignalSourceProperty =
        AvaloniaProperty.Register<SpectrumControl, SpectrumSignalSource>(
            nameof(SignalSource), SpectrumSignalSource.Filtered);

    public static readonly StyledProperty<SpectrogramPalette> PaletteProperty =
        AvaloniaProperty.Register<SpectrumControl, SpectrogramPalette>(
            nameof(Palette), SpectrogramPalette.Inferno);

    public static readonly StyledProperty<double> MaxFreqHzProperty =
        AvaloniaProperty.Register<SpectrumControl, double>(
            nameof(MaxFreqHz), SpectrumSettingsHelper.DefaultMaxFreqHz);

    public static readonly StyledProperty<double> FloorDbProperty =
        AvaloniaProperty.Register<SpectrumControl, double>(
            nameof(FloorDb), SpectrumSettingsHelper.DefaultFloorDb);

    public static readonly StyledProperty<int> HistoryRowsProperty =
        AvaloniaProperty.Register<SpectrumControl, int>(
            nameof(HistoryRows), SpectrumSettingsHelper.DefaultHistoryRows);

    public static readonly StyledProperty<bool> ShowGridProperty =
        AvaloniaProperty.Register<SpectrumControl, bool>(nameof(ShowGrid), true);

    public static readonly StyledProperty<bool> ShowPeakHoldProperty =
        AvaloniaProperty.Register<SpectrumControl, bool>(nameof(ShowPeakHold), false);

    public static readonly StyledProperty<bool> IsFrozenProperty =
        AvaloniaProperty.Register<SpectrumControl, bool>(nameof(IsFrozen), false);

    public static readonly StyledProperty<bool> IsDarkThemeProperty =
        AvaloniaProperty.Register<SpectrumControl, bool>(nameof(IsDarkTheme), true);

    private WriteableBitmap? _waterfallBitmap;
    private byte[]? _pixelBuffer;
    private int _bitmapWidth;
    private int _bitmapHeight;

    static SpectrumControl()
    {
        AffectsRender<SpectrumControl>(
            SpectrumProperty,
            SpectrogramHistoryProperty,
            PeakHoldDbProperty,
            CarrierFreqHzProperty,
            DisplayModeProperty,
            SignalSourceProperty,
            PaletteProperty,
            MaxFreqHzProperty,
            FloorDbProperty,
            HistoryRowsProperty,
            ShowGridProperty,
            ShowPeakHoldProperty,
            IsFrozenProperty,
            IsDarkThemeProperty);
    }

    public SpectrumControl()
    {
        MinHeight = 140;
        ClipToBounds = true;
        ActualThemeVariantChanged += (_, _) => InvalidateVisual();
    }

    public SpectrumSnapshot? Spectrum
    {
        get => GetValue(SpectrumProperty);
        set => SetValue(SpectrumProperty, value);
    }

    public IReadOnlyList<SpectrogramSlice>? SpectrogramHistory
    {
        get => GetValue(SpectrogramHistoryProperty);
        set => SetValue(SpectrogramHistoryProperty, value);
    }

    public double[]? PeakHoldDb
    {
        get => GetValue(PeakHoldDbProperty);
        set => SetValue(PeakHoldDbProperty, value);
    }

    public double CarrierFreqHz
    {
        get => GetValue(CarrierFreqHzProperty);
        set => SetValue(CarrierFreqHzProperty, value);
    }

    public SpectrumDisplayMode DisplayMode
    {
        get => GetValue(DisplayModeProperty);
        set => SetValue(DisplayModeProperty, value);
    }

    public SpectrumSignalSource SignalSource
    {
        get => GetValue(SignalSourceProperty);
        set => SetValue(SignalSourceProperty, value);
    }

    public SpectrogramPalette Palette
    {
        get => GetValue(PaletteProperty);
        set => SetValue(PaletteProperty, value);
    }

    public double MaxFreqHz
    {
        get => GetValue(MaxFreqHzProperty);
        set => SetValue(MaxFreqHzProperty, value);
    }

    public double FloorDb
    {
        get => GetValue(FloorDbProperty);
        set => SetValue(FloorDbProperty, value);
    }

    public int HistoryRows
    {
        get => GetValue(HistoryRowsProperty);
        set => SetValue(HistoryRowsProperty, value);
    }

    public bool ShowGrid
    {
        get => GetValue(ShowGridProperty);
        set => SetValue(ShowGridProperty, value);
    }

    public bool ShowPeakHold
    {
        get => GetValue(ShowPeakHoldProperty);
        set => SetValue(ShowPeakHoldProperty, value);
    }

    public bool IsFrozen
    {
        get => GetValue(IsFrozenProperty);
        set => SetValue(IsFrozenProperty, value);
    }

    public bool IsDarkTheme
    {
        get => GetValue(IsDarkThemeProperty);
        set => SetValue(IsDarkThemeProperty, value);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        ReleaseWaterfallBitmap();
    }

    private void ReleaseWaterfallBitmap()
    {
        _waterfallBitmap?.Dispose();
        _waterfallBitmap = null;
        _pixelBuffer = null;
        _bitmapWidth = 0;
        _bitmapHeight = 0;
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);

        double w = Bounds.Width;
        double h = Bounds.Height;
        if (w < 60 || h < 50)
            return;

        bool dark = IsSet(IsDarkThemeProperty) ? IsDarkTheme : ActualThemeVariant != ThemeVariant.Light;
        var bgColor = dark ? Color.Parse("#090D12") : Color.Parse("#FFFFFF");
        var bg = new SolidColorBrush(bgColor);
        var gridPen = new Pen(new SolidColorBrush(dark ? Color.Parse("#1E293B") : Color.Parse("#E2E8F0")), 1.0);
        var overlayGridPen = new Pen(new SolidColorBrush(dark ? Color.FromArgb(80, 226, 232, 240) : Color.FromArgb(95, 15, 23, 42)), 1.0);
        var linePen = new Pen(new SolidColorBrush(dark ? Color.Parse("#22D3EE") : Color.Parse("#0284C7")), 1.6);
        var peakHoldPen = new Pen(new SolidColorBrush(dark ? Color.FromArgb(185, 245, 158, 11) : Color.FromArgb(185, 180, 83, 9)), 1.15);
        var fillBrush = new SolidColorBrush(dark ? Color.FromArgb(48, 34, 211, 238) : Color.FromArgb(40, 2, 132, 199));
        var carrierPen = new Pen(new SolidColorBrush(dark ? Color.Parse("#F59E0B") : Color.Parse("#B45309")), 1.5, DashStyle.Dash);
        var mutedBrush = new SolidColorBrush(dark ? Color.Parse("#94A3B8") : Color.Parse("#475569"));
        var accentBrush = new SolidColorBrush(dark ? Color.Parse("#F59E0B") : Color.Parse("#B45309"));
        var typeface = new Typeface("Consolas", FontStyle.Normal, FontWeight.SemiBold);

        context.FillRectangle(bg, new Rect(0, 0, w, h));

        SpectrumDisplayMode mode = DisplayMode;
        bool hasWaterfall = mode is SpectrumDisplayMode.Spectrogram or SpectrumDisplayMode.Combined;
        double padLeft = 38;
        double padRight = hasWaterfall ? 42 : 10;
        double padTop = 24;
        double padBottom = 20;
        double plotW = Math.Max(10, w - padLeft - padRight);
        double plotH = Math.Max(10, h - padTop - padBottom);

        SpectrumSnapshot? spec = Spectrum;
        double nyquist = spec?.SampleRateHz * 0.5 ?? 125.0;
        if (nyquist <= 0.1) nyquist = 125.0;

        double requestedMaxFreq = MaxFreqHz;
        double maxFreqHz = (requestedMaxFreq > 0.0 && double.IsFinite(requestedMaxFreq))
            ? Math.Min(nyquist, requestedMaxFreq)
            : nyquist;
        if (maxFreqHz < 1.0) maxFreqHz = nyquist;

        double minDb = SpectrumSettingsHelper.NormalizeFloorDb(FloorDb);
        const double maxDb = 0.0;

        ResolveFrequencySteps(maxFreqHz, plotW, out double gridStepHz, out double labelStepHz);

        if (mode == SpectrumDisplayMode.Spectrum)
        {
            var specRect = new Rect(padLeft, padTop, plotW, plotH);
            RenderSpectrumPlot(
                context, specRect, spec, maxFreqHz, minDb, maxDb,
                gridStepHz, gridPen, linePen, fillBrush, peakHoldPen, carrierPen, mutedBrush, typeface);
            DrawFrequencyAxisLabels(context, padLeft, padTop + plotH, plotW, maxFreqHz, gridStepHz, labelStepHz, mutedBrush, typeface);
        }
        else if (mode == SpectrumDisplayMode.Spectrogram)
        {
            var wfRect = new Rect(padLeft, padTop, plotW, plotH);
            RenderSpectrogramPlot(
                context, wfRect, dark, maxFreqHz, minDb, maxDb,
                gridStepHz, gridPen, overlayGridPen, carrierPen, mutedBrush, typeface);
            DrawFrequencyAxisLabels(context, padLeft, padTop + plotH, plotW, maxFreqHz, gridStepHz, labelStepHz, mutedBrush, typeface);
        }
        else
        {
            // Combined: top FFT spectrum + bottom aligned waterfall sharing the exact frequency axis
            double gap = 8;
            double usableH = Math.Max(20, plotH - gap);
            double topH = Math.Max(36, Math.Round(usableH * 0.38));
            double botH = Math.Max(36, usableH - topH);

            var topRect = new Rect(padLeft, padTop, plotW, topH);
            var botRect = new Rect(padLeft, padTop + topH + gap, plotW, botH);

            RenderSpectrumPlot(
                context, topRect, spec, maxFreqHz, minDb, maxDb,
                gridStepHz, gridPen, linePen, fillBrush, peakHoldPen, carrierPen, mutedBrush, typeface);
            RenderSpectrogramPlot(
                context, botRect, dark, maxFreqHz, minDb, maxDb,
                gridStepHz, gridPen, overlayGridPen, carrierPen, mutedBrush, typeface);
            DrawFrequencyAxisLabels(context, padLeft, botRect.Bottom, plotW, maxFreqHz, gridStepHz, labelStepHz, mutedBrush, typeface);
        }

        DrawHeaderAndBadges(context, w, padLeft, dark, mode, spec, maxFreqHz, accentBrush, typeface);
    }

    private void RenderSpectrumPlot(
        DrawingContext context,
        Rect rect,
        SpectrumSnapshot? spec,
        double maxFreqHz,
        double minDb,
        double maxDb,
        double gridStepHz,
        IPen gridPen,
        IPen linePen,
        IBrush fillBrush,
        IPen peakHoldPen,
        IPen carrierPen,
        IBrush mutedBrush,
        Typeface typeface)
    {
        double dbStep = (maxDb - minDb) <= 45.0 ? 10.0 : 20.0;
        if (rect.Height < 75 && dbStep < 20.0)
            dbStep = 20.0;
        if (rect.Height < 55)
            dbStep = Math.Max(dbStep, (maxDb - minDb) * 0.5);

        // Horizontal dB grid
        if (ShowGrid)
        {
            for (double db = maxDb; db >= minDb - 0.1; db -= dbStep)
            {
                double clampedDb = Math.Max(db, minDb);
                double y = rect.Top + (maxDb - clampedDb) / (maxDb - minDb) * rect.Height;
                context.DrawLine(gridPen, new Point(rect.Left, y), new Point(rect.Right, y));
                var lbl = new FormattedText($"{clampedDb:0}", CultureInfo.InvariantCulture, FlowDirection.LeftToRight, typeface, 9.5, mutedBrush);
                context.DrawText(lbl, new Point(Math.Max(2, rect.Left - lbl.Width - 5), y - lbl.Height * 0.5));
            }

            // Vertical frequency grid
            for (double f = 0; f <= maxFreqHz + 0.05; f += gridStepHz)
            {
                double x = rect.Left + (f / maxFreqHz) * rect.Width;
                context.DrawLine(gridPen, new Point(x, rect.Top), new Point(x, rect.Bottom));
            }
        }
        else
        {
            context.DrawRectangle(null, gridPen, rect);
            // Always keep min/max dB labels for scale readability
            var topLbl = new FormattedText("0", CultureInfo.InvariantCulture, FlowDirection.LeftToRight, typeface, 9.5, mutedBrush);
            context.DrawText(topLbl, new Point(Math.Max(2, rect.Left - topLbl.Width - 5), rect.Top - topLbl.Height * 0.5));
            var botLbl = new FormattedText($"{minDb:0}", CultureInfo.InvariantCulture, FlowDirection.LeftToRight, typeface, 9.5, mutedBrush);
            context.DrawText(botLbl, new Point(Math.Max(2, rect.Left - botLbl.Width - 5), rect.Bottom - botLbl.Height * 0.5));
        }

        // Active carrier frequency marker
        if (ShowGrid && CarrierFreqHz > 0 && CarrierFreqHz <= maxFreqHz)
        {
            double cx = rect.Left + (CarrierFreqHz / maxFreqHz) * rect.Width;
            context.DrawLine(carrierPen, new Point(cx, rect.Top), new Point(cx, rect.Bottom));
        }

        if (spec is { FrequenciesHz.Length: > 1 })
        {
            // Optional Peak Hold envelope
            double[]? peakHold = PeakHoldDb;
            if (ShowPeakHold && peakHold is not null && peakHold.Length == spec.FrequenciesHz.Length)
            {
                var holdGeo = new StreamGeometry();
                using (var hctx = holdGeo.Open())
                {
                    bool started = false;
                    for (int i = 0; i < spec.FrequenciesHz.Length; i++)
                    {
                        double f = spec.FrequenciesHz[i];
                        if (f > maxFreqHz) break;

                        double db = Math.Clamp(peakHold[i], minDb, maxDb);
                        double x = rect.Left + (f / maxFreqHz) * rect.Width;
                        double y = rect.Top + (maxDb - db) / (maxDb - minDb) * rect.Height;
                        if (!started)
                        {
                            hctx.BeginFigure(new Point(x, y), false);
                            started = true;
                        }
                        else
                        {
                            hctx.LineTo(new Point(x, y));
                        }
                    }
                }
                context.DrawGeometry(null, peakHoldPen, holdGeo);
            }

            // Live spectrum trace + area fill
            var lineGeo = new StreamGeometry();
            var fillGeo = new StreamGeometry();
            using (var lctx = lineGeo.Open())
            using (var fctx = fillGeo.Open())
            {
                bool started = false;
                double lastX = rect.Left;
                for (int i = 0; i < spec.FrequenciesHz.Length; i++)
                {
                    double f = spec.FrequenciesHz[i];
                    if (f > maxFreqHz) break;

                    double db = Math.Clamp(spec.MagnitudesDb[i], minDb, maxDb);
                    double x = rect.Left + (f / maxFreqHz) * rect.Width;
                    double y = rect.Top + (maxDb - db) / (maxDb - minDb) * rect.Height;
                    lastX = x;

                    if (!started)
                    {
                        lctx.BeginFigure(new Point(x, y), false);
                        fctx.BeginFigure(new Point(x, rect.Bottom), true);
                        fctx.LineTo(new Point(x, y));
                        started = true;
                    }
                    else
                    {
                        lctx.LineTo(new Point(x, y));
                        fctx.LineTo(new Point(x, y));
                    }
                }

                if (started)
                {
                    fctx.LineTo(new Point(lastX, rect.Bottom));
                    fctx.EndFigure(true);
                }
            }

            context.DrawGeometry(fillBrush, null, fillGeo);
            context.DrawGeometry(null, linePen, lineGeo);
        }
    }

    private void RenderSpectrogramPlot(
        DrawingContext context,
        Rect rect,
        bool dark,
        double maxFreqHz,
        double minDb,
        double maxDb,
        double gridStepHz,
        IPen borderPen,
        IPen overlayGridPen,
        IPen carrierPen,
        IBrush mutedBrush,
        Typeface typeface)
    {
        int bmpW = Math.Clamp((int)Math.Round(rect.Width), 64, 1024);
        int bmpH = SpectrumSettingsHelper.NormalizeHistoryRows(HistoryRows);

        EnsureWaterfallBitmap(bmpW, bmpH);

        byte[] lut = SpectrumSettingsHelper.GetPaletteBgraLut(Palette);
        IReadOnlyList<SpectrogramSlice>? history = SpectrogramHistory;
        int sliceCount = history?.Count ?? 0;

        byte bgB = dark ? (byte)16 : (byte)242;
        byte bgG = dark ? (byte)12 : (byte)245;
        byte bgR = dark ? (byte)9 : (byte)248;

        if (_waterfallBitmap is not null && _pixelBuffer is not null)
        {
            double invRange = 1.0 / Math.Max(1.0, maxDb - minDb);
            int rowStride = bmpW * 4;
            int rowsToRender = Math.Min(bmpH, sliceCount);

            // Render newest slice at top (row 0) scrolling downward
            for (int row = 0; row < rowsToRender; row++)
            {
                SpectrogramSlice slice = history![sliceCount - 1 - row];
                float[] mags = slice.MagnitudesDb;
                int bins = mags.Length;
                int rowOffset = row * rowStride;

                if (bins < 2 || slice.SampleRateHz <= 0.1)
                {
                    FillRowSolid(_pixelBuffer, rowOffset, bmpW, bgB, bgG, bgR);
                    continue;
                }

                // Bin spacing df = Fs / (2 * bins), so binIdx = f * (2 * bins / Fs)
                double binsPerHz = (2.0 * bins) / slice.SampleRateHz;
                double freqScale = maxFreqHz / bmpW;

                for (int px = 0; px < bmpW; px++)
                {
                    double f = (px + 0.5) * freqScale;
                    double fBin = f * binsPerHz;
                    int b0 = (int)fBin;
                    double db;
                    if (b0 >= bins - 1)
                    {
                        db = mags[bins - 1];
                    }
                    else if (b0 < 0)
                    {
                        db = mags[0];
                    }
                    else
                    {
                        double frac = fBin - b0;
                        db = mags[b0] + (mags[b0 + 1] - mags[b0]) * frac;
                    }

                    double norm = (db - minDb) * invRange;
                    int lutIdx = Math.Clamp((int)(norm * 255.0 + 0.5), 0, 255) * 4;
                    int dst = rowOffset + px * 4;
                    _pixelBuffer[dst] = lut[lutIdx];
                    _pixelBuffer[dst + 1] = lut[lutIdx + 1];
                    _pixelBuffer[dst + 2] = lut[lutIdx + 2];
                    _pixelBuffer[dst + 3] = 255;
                }
            }

            // Fill remaining empty history rows with subtle background
            for (int row = rowsToRender; row < bmpH; row++)
            {
                FillRowSolid(_pixelBuffer, row * rowStride, bmpW, bgB, bgG, bgR);
            }

            using (ILockedFramebuffer fb = _waterfallBitmap.Lock())
            {
                if (fb.RowBytes == rowStride)
                {
                    Marshal.Copy(_pixelBuffer, 0, fb.Address, _pixelBuffer.Length);
                }
                else
                {
                    for (int row = 0; row < bmpH; row++)
                    {
                        Marshal.Copy(_pixelBuffer, row * rowStride, IntPtr.Add(fb.Address, row * fb.RowBytes), rowStride);
                    }
                }
            }

            context.DrawImage(_waterfallBitmap, new Rect(0, 0, bmpW, bmpH), rect);
        }

        // Frame border
        context.DrawRectangle(null, borderPen, rect);

        // Semi-transparent vertical frequency grid & carrier marker
        if (ShowGrid)
        {
            for (double f = gridStepHz; f < maxFreqHz - 0.05; f += gridStepHz)
            {
                double x = rect.Left + (f / maxFreqHz) * rect.Width;
                context.DrawLine(overlayGridPen, new Point(x, rect.Top), new Point(x, rect.Bottom));
            }

            if (CarrierFreqHz > 0 && CarrierFreqHz <= maxFreqHz)
            {
                double cx = rect.Left + (CarrierFreqHz / maxFreqHz) * rect.Width;
                context.DrawLine(carrierPen, new Point(cx, rect.Top), new Point(cx, rect.Bottom));
            }
        }

        // Time axis labels on the left edge (newest 0 с at top -> older downward)
        DrawSpectrogramTimeAxis(context, rect, history, bmpH, mutedBrush, typeface);

        // Palette colorbar legend on the right edge (0 dB top -> floorDb bottom)
        DrawColorbarLegend(context, rect, lut, minDb, maxDb, borderPen, mutedBrush, typeface);
    }

    private void EnsureWaterfallBitmap(int width, int height)
    {
        if (_waterfallBitmap is not null && _bitmapWidth == width && _bitmapHeight == height)
            return;

        ReleaseWaterfallBitmap();
        _waterfallBitmap = new WriteableBitmap(
            new PixelSize(width, height),
            new Vector(96, 96),
            PixelFormats.Bgra8888,
            AlphaFormat.Opaque);
        _pixelBuffer = new byte[width * height * 4];
        _bitmapWidth = width;
        _bitmapHeight = height;
    }

    private static void FillRowSolid(byte[] buffer, int rowOffset, int width, byte b, byte g, byte r)
    {
        for (int px = 0; px < width; px++)
        {
            int dst = rowOffset + px * 4;
            buffer[dst] = b;
            buffer[dst + 1] = g;
            buffer[dst + 2] = r;
            buffer[dst + 3] = 255;
        }
    }

    private static void DrawSpectrogramTimeAxis(
        DrawingContext context,
        Rect rect,
        IReadOnlyList<SpectrogramSlice>? history,
        int totalRows,
        IBrush mutedBrush,
        Typeface typeface)
    {
        var topLbl = new FormattedText("0с", CultureInfo.InvariantCulture, FlowDirection.LeftToRight, typeface, 9.0, mutedBrush);
        context.DrawText(topLbl, new Point(Math.Max(2, rect.Left - topLbl.Width - 5), rect.Top));

        if (history is not { Count: >= 2 })
            return;

        double newestSec = history[history.Count - 1].TimestampSec;
        double oldestSec = history[0].TimestampSec;
        double spanSec = Math.Max(0.0, newestSec - oldestSec);
        if (spanSec <= 0.05)
            return;

        double avgDtPerRow = spanSec / Math.Max(1, history.Count - 1);
        double fullSpanSec = avgDtPerRow * Math.Max(1, totalRows - 1);

        if (rect.Height >= 90)
        {
            double midSec = fullSpanSec * 0.5;
            string midText = FormatRelSeconds(midSec);
            var midLbl = new FormattedText(midText, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, typeface, 9.0, mutedBrush);
            double midY = rect.Top + rect.Height * 0.5 - midLbl.Height * 0.5;
            context.DrawText(midLbl, new Point(Math.Max(2, rect.Left - midLbl.Width - 5), midY));
        }

        string botText = FormatRelSeconds(fullSpanSec);
        var botLbl = new FormattedText(botText, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, typeface, 9.0, mutedBrush);
        context.DrawText(botLbl, new Point(Math.Max(2, rect.Left - botLbl.Width - 5), rect.Bottom - botLbl.Height));
    }

    private static string FormatRelSeconds(double seconds)
    {
        if (seconds >= 100.0)
            return string.Create(CultureInfo.InvariantCulture, $"-{seconds:0}с");
        if (seconds >= 10.0)
            return string.Create(CultureInfo.InvariantCulture, $"-{seconds:0}с");
        return string.Create(CultureInfo.InvariantCulture, $"-{seconds:0.0}с");
    }

    private static void DrawColorbarLegend(
        DrawingContext context,
        Rect plotRect,
        byte[] lut,
        double minDb,
        double maxDb,
        IPen borderPen,
        IBrush mutedBrush,
        Typeface typeface)
    {
        double barX = plotRect.Right + 6;
        double barW = 8;
        var barRect = new Rect(barX, plotRect.Top, barW, plotRect.Height);

        var grad = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0.5, 0.0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(0.5, 1.0, RelativeUnit.Relative)
        };
        const int stops = 8;
        for (int i = 0; i <= stops; i++)
        {
            double offset = (double)i / stops;
            int idx = Math.Clamp((int)Math.Round((1.0 - offset) * 255.0), 0, 255) * 4;
            grad.GradientStops.Add(new GradientStop(Color.FromRgb(lut[idx + 2], lut[idx + 1], lut[idx]), offset));
        }

        context.FillRectangle(grad, barRect);
        context.DrawRectangle(null, borderPen, barRect);

        double textX = barRect.Right + 3;
        var maxLbl = new FormattedText($"{maxDb:0}", CultureInfo.InvariantCulture, FlowDirection.LeftToRight, typeface, 8.5, mutedBrush);
        context.DrawText(maxLbl, new Point(textX, barRect.Top - 2));

        if (barRect.Height >= 80)
        {
            double midDb = (maxDb + minDb) * 0.5;
            var midLbl = new FormattedText($"{midDb:0}", CultureInfo.InvariantCulture, FlowDirection.LeftToRight, typeface, 8.5, mutedBrush);
            context.DrawText(midLbl, new Point(textX, barRect.Top + barRect.Height * 0.5 - midLbl.Height * 0.5));
        }

        var minLbl = new FormattedText($"{minDb:0}", CultureInfo.InvariantCulture, FlowDirection.LeftToRight, typeface, 8.5, mutedBrush);
        context.DrawText(minLbl, new Point(textX, barRect.Bottom - minLbl.Height + 1));
    }

    private static void ResolveFrequencySteps(double maxFreqHz, double plotW, out double gridStepHz, out double labelStepHz)
    {
        if (maxFreqHz <= 30.0)
        {
            gridStepHz = 5.0;
            labelStepHz = plotW < 240 ? 10.0 : 5.0;
        }
        else if (maxFreqHz <= 70.0)
        {
            gridStepHz = 5.0;
            labelStepHz = plotW < 340 ? 10.0 : 5.0;
        }
        else if (maxFreqHz <= 140.0)
        {
            gridStepHz = 10.0;
            labelStepHz = plotW < 340 ? 20.0 : 10.0;
        }
        else
        {
            gridStepHz = 25.0;
            labelStepHz = plotW < 340 ? 50.0 : 25.0;
        }
    }

    private static void DrawFrequencyAxisLabels(
        DrawingContext context,
        double left,
        double bottomY,
        double width,
        double maxFreqHz,
        double gridStepHz,
        double labelStepHz,
        IBrush mutedBrush,
        Typeface typeface)
    {
        for (double f = 0; f <= maxFreqHz + 0.05; f += gridStepHz)
        {
            double x = left + (f / maxFreqHz) * width;
            bool showLabel = Math.Abs(f % labelStepHz) < 0.01 || Math.Abs(f - maxFreqHz) < 0.1;
            if (!showLabel) continue;

            var lbl = new FormattedText($"{f:0}", CultureInfo.InvariantCulture, FlowDirection.LeftToRight, typeface, 9.5, mutedBrush);
            double lx = Math.Clamp(x - lbl.Width * 0.5, left, left + width - lbl.Width);
            context.DrawText(lbl, new Point(lx, bottomY + 3));
        }
    }

    private void DrawHeaderAndBadges(
        DrawingContext context,
        double width,
        double padLeft,
        bool dark,
        SpectrumDisplayMode mode,
        SpectrumSnapshot? spec,
        double maxFreqHz,
        IBrush accentBrush,
        Typeface typeface)
    {
        string modeTitle = mode switch
        {
            SpectrumDisplayMode.Spectrogram => "Спектрограмма",
            SpectrumDisplayMode.Combined => "Спектр + водопад",
            _ => "Спектр"
        };

        string header = spec is not null
            ? $"{modeTitle} (0–{maxFreqHz:0} Гц)   Несущая: {CarrierFreqHz:0.#} Гц   Пик: {spec.PeakFrequencyHz:0.0} Гц   Шум: {spec.NoiseFloorDb:0.0} дБ"
            : $"{modeTitle} (0–{maxFreqHz:0} Гц)   Несущая: {CarrierFreqHz:0.#} Гц   Ожидание данных...";

        double rightEdge = width - 8;
        if (IsFrozen)
        {
            rightEdge = DrawRightBadge(context, "ПАУЗА", dark ? Color.Parse("#B45309") : Color.Parse("#D97706"), rightEdge, typeface) - 4;
        }
        if (SignalSource == SpectrumSignalSource.Raw)
        {
            rightEdge = DrawRightBadge(context, "RAW", dark ? Color.Parse("#0E7490") : Color.Parse("#0284C7"), rightEdge, typeface) - 4;
        }
        if (ShowPeakHold && mode != SpectrumDisplayMode.Spectrogram)
        {
            rightEdge = DrawRightBadge(context, "ПИК", dark ? Color.Parse("#475569") : Color.Parse("#64748B"), rightEdge, typeface) - 4;
        }

        double maxHeaderWidth = Math.Max(40, rightEdge - padLeft - 6);
        var headerText = new FormattedText(header, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, typeface, 10.5, accentBrush);
        using (context.PushClip(new Rect(padLeft, 0, maxHeaderWidth, 22)))
        {
            context.DrawText(headerText, new Point(padLeft, 5));
        }
    }

    private static double DrawRightBadge(DrawingContext context, string text, Color bgColor, double rightEdgeX, Typeface typeface)
    {
        var ft = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, typeface, 9.0, Brushes.White);
        double badgeW = ft.Width + 10;
        double badgeH = ft.Height + 2;
        double x = rightEdgeX - badgeW;
        var rect = new Rect(x, 4, badgeW, badgeH);
        context.FillRectangle(new SolidColorBrush(bgColor), rect, 3.0f);
        context.DrawText(ft, new Point(x + 5, 5));
        return x;
    }
}
