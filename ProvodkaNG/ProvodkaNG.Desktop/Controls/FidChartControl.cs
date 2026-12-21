using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Styling;
using ProvodkaNG.Desktop.ViewModels;

namespace ProvodkaNG.Desktop.Controls;

public sealed class FidChartControl : Control
{
    public static readonly StyledProperty<FidPlot?> PlotProperty =
        AvaloniaProperty.Register<FidChartControl, FidPlot?>(nameof(Plot));
    public static readonly StyledProperty<int> RevisionProperty =
        AvaloniaProperty.Register<FidChartControl, int>(nameof(Revision));
    public FidPlot? Plot { get => GetValue(PlotProperty); set => SetValue(PlotProperty, value); }
    public int Revision { get => GetValue(RevisionProperty); set => SetValue(RevisionProperty, value); }
    private double? _cursor;
    static FidChartControl() => AffectsRender<FidChartControl>(PlotProperty, RevisionProperty);
    public FidChartControl()
    {
        ClipToBounds = true;
        ActualThemeVariantChanged += (_, _) => InvalidateVisual();
    }
    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        _cursor = e.GetPosition(this).X;
        InvalidateVisual();
    }
    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        _cursor = null;
        InvalidateVisual();
    }

    public override void Render(DrawingContext ctx)
    {
        base.Render(ctx);
        if (Plot is not { } plot || Bounds.Width < 170) return;
        bool dark = ActualThemeVariant == ThemeVariant.Dark;
        IBrush Ink(string night, string day) => new SolidColorBrush(Color.Parse(dark ? night : day));
        var text = Ink("#E2E8F0", "#0F172A");
        var muted = Ink("#A1B2CA", "#475569");
        var error = Ink("#FF8585", "#B91C1C");
        var grid = new Pen(Ink("#27364B", "#DCE4EF"), 1);
        IBrush[] colors = [Ink("#38BDF8", "#0369A1"), Ink("#34D399", "#047857"),
            Ink("#FBBF24", "#A16207"), Ink("#C4B5FD", "#6D28D9")];
        var font = new Typeface("Consolas, monospace");
        void Label(string value, double x, double y, IBrush brush, double size = 11) =>
            ctx.DrawText(new FormattedText(value, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                font, size, brush), new Point(x, y));
        ctx.FillRectangle(Ink("#0C1421", "#F8FAFC"), new Rect(Bounds.Size));
        var samples = plot.Samples;
        var channels = plot.VisibleChannels;
        if (samples.Length == 0 || channels.Length == 0)
        {
            Label(channels.Length == 0 ? "Выберите каналы" : "Нет пакетов FID для выбранного источника", 12, 12, muted);
            return;
        }
        const double left = 130;
        double width = Bounds.Width - left - 16;
        int n = samples.Length;
        double X(int i) => left + width * (n == 1 ? 0.5 : i / (n - 1d));
        int selected = _cursor is double x ? (int)Math.Round(Math.Clamp((x - left) / width, 0, 1) * (n - 1)) : n - 1;
        var sample = samples[selected];
        Label($"Код · №{sample.Number}", 8, 5, text);
        Label(sample.Valid ? "CRC16 OK" : sample.Quality, left, 5, sample.Valid ? colors[1] : error);
        double height = (Bounds.Height - 44) / channels.Length;
        bool Included(FidSample item) => item.Valid || plot.ShowErrors;
        for (int row = 0; row < channels.Length; row++)
        {
            var channel = channels[row];
            int k = channel.Index;
            var ink = colors[k % colors.Length];
            var pen = new Pen(ink, 1.6);
            double top = 26 + row * height;
            int maxCode = channel.Name == "Поле 5 бит" ? 31 : 1023;
            int min = 0, max = maxCode;
            if (plot.AutoScale)
            {
                var values = samples.Where(Included).Select(s => s.Values[k]).ToArray();
                if (values.Length > 0)
                {
                    int margin = Math.Max(1, (values.Max() - values.Min()) / 10);
                    min = Math.Max(0, values.Min() - margin);
                    max = Math.Min(maxCode, values.Max() + margin);
                }
            }
            Label(channel.Name, 8, top + 4, muted);
            Label(Included(sample) ? sample.Values[k].ToString() : "—", 8, top + 20, sample.Valid ? ink : error, 16);
            Label(max.ToString(), 90, top, muted);
            Label(min.ToString(), 90, top + height - 16, muted);
            if (plot.ShowGrid)
            {
                for (int line = 0; line <= 2; line++)
                {
                    double y = top + 5 + (height - 12) * line / 2;
                    ctx.DrawLine(grid, new Point(left, y), new Point(left + width, y));
                }
                for (int col = 0; col <= 4; col++)
                {
                    double gx = left + width * col / 4;
                    ctx.DrawLine(grid, new Point(gx, top), new Point(gx, top + height));
                }
            }
            Point? prev = null;
            for (int i = 0; i < n; i++)
            {
                var item = samples[i];
                if (!Included(item)) { prev = null; continue; }
                double y = top + 5 + (max - item.Values[k]) * (height - 12) / (max - min);
                var point = new Point(X(i), y);
                if (prev.HasValue && item.Valid) ctx.DrawLine(pen, prev.Value, point);
                if (!item.Valid || i == selected || n <= 50 || prev is null)
                {
                    double radius = i == selected ? 4 : 2.5;
                    ctx.DrawEllipse(item.Valid ? ink : error, null, point, radius, radius);
                }
                prev = item.Valid ? point : null;
            }
        }
        ctx.DrawLine(new Pen(muted, 1, DashStyle.Dash), new Point(X(selected), 22), new Point(X(selected), Bounds.Height - 18));
        Label("№ пакета", 8, Bounds.Height - 17, muted);
        int step = Math.Max(1, (int)Math.Ceiling(n * 50 / width));
        for (int i = 0; i < n; i += step)
            Label(samples[i].Number.ToString(), X(i) - 9, Bounds.Height - 17, muted);
    }
}
