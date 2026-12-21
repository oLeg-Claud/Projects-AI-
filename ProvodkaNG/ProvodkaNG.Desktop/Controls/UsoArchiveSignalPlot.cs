using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;

namespace ProvodkaNG.Desktop.Controls;

/// <summary>Draws the most recent block without interpolating over clipped or missing samples.</summary>
public sealed class UsoArchiveSignalPlot : Control
{
    private double[] _samples = [];

    public UsoArchiveSignalPlot()
    {
        ClipToBounds = true;
        ActualThemeVariantChanged += (_, _) => InvalidateVisual();
    }

    public void SetSamples(double[]? samples)
    {
        _samples = samples ?? [];
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (Bounds.Width < 165 || Bounds.Height < 40)
            return;

        bool dark = ActualThemeVariant == ThemeVariant.Dark;
        var ink = new SolidColorBrush(Color.Parse(dark ? "#CBD5E1" : "#334155"));
        var grid = new Pen(new SolidColorBrush(Color.Parse(dark ? "#29364A" : "#DCE5EF")), 1);
        var trace = new Pen(new SolidColorBrush(Color.Parse(dark ? "#67D8FF" : "#03698A")), 1.2);
        context.FillRectangle(new SolidColorBrush(Color.Parse(dark ? "#101B2A" : "#F3F7FA")), new Rect(Bounds.Size));

        void Label(string value, double x, double y)
            => context.DrawText(new FormattedText(value, CultureInfo.CurrentCulture,
                FlowDirection.LeftToRight, new Typeface("Consolas, monospace"), 11, ink), new Point(x, y));

        double min = double.PositiveInfinity, max = double.NegativeInfinity;
        foreach (double sample in _samples)
        {
            if (!double.IsFinite(sample))
                continue;
            min = Math.Min(min, sample);
            max = Math.Max(max, sample);
        }
        if (!double.IsFinite(min) || !double.IsFinite(max))
        {
            Label("Нет отсчётов", 10, 7);
            return;
        }

        const double left = 79, top = 9;
        double width = Bounds.Width - left - 10, height = Bounds.Height - 19;
        // Normalize before subtracting to keep the axis finite even for extreme values.
        double magnitude = Math.Max(1, Math.Max(Math.Abs(min), Math.Abs(max)));
        double minN = min / magnitude, maxN = max / magnitude;
        double Y(double sample) => maxN == minN
            ? top + height * .5
            : top + height * Math.Clamp((maxN - sample / magnitude) / (maxN - minN), 0, 1);

        for (int i = 0; i <= 2; i++)
        {
            double y = top + height * i / 2;
            context.DrawLine(grid, new Point(left, y), new Point(left + width, y));
        }
        Label(max.ToString("G5", CultureInfo.CurrentCulture), 7, top - 3);
        if (max != min)
            Label(min.ToString("G5", CultureInfo.CurrentCulture), 7, top + height - 10);

        if (_samples.Length == 1)
        {
            context.DrawEllipse(trace.Brush, null, new Point(left, Y(_samples[0])), 2, 2);
            return;
        }

        // A min/max envelope preserves brief peaks at speeds where several samples share a pixel.
        int bins = Math.Min(_samples.Length, Math.Max(2, (int)width));
        Point? previous = null;
        for (int bin = 0; bin < bins; bin++)
        {
            int start = (int)((long)bin * _samples.Length / bins);
            int end = (int)((long)(bin + 1) * _samples.Length / bins);
            double low = double.PositiveInfinity, high = double.NegativeInfinity;
            double? first = null, last = null;
            bool missing = false;
            for (int i = start; i < end; i++)
            {
                double sample = _samples[i];
                if (!double.IsFinite(sample))
                {
                    missing = true;
                    continue;
                }
                first ??= sample;
                last = sample;
                low = Math.Min(low, sample);
                high = Math.Max(high, sample);
            }
            if (!first.HasValue)
            {
                previous = null;
                continue;
            }
            double x = left + width * bin / (bins - 1d);
            if (high != low)
                context.DrawLine(trace, new Point(x, Y(high)), new Point(x, Y(low)));
            if (!missing && previous is Point p)
                context.DrawLine(trace, p, new Point(x, Y(first.Value)));
            previous = missing ? null : new Point(x, Y(last.GetValueOrDefault()));
        }
    }
}
