using ProvodkaNG.Core.Witsml;

namespace ProvodkaNG.Core.Depth;

// Seconds on the session's monotonic clock. A depth jump never changes the clock model.
public sealed record DepthPoint(double Seconds, DepthSourceKind Source, double? Bit, double? Hole,
    string ClockSection, DateTimeOffset ReceivedUtc, DateTimeOffset? GtiUtc = null, string? Raw = null);

public sealed record DepthFix(double? Bit, double? Hole, double? Sensor, string Status,
    double? Left = null, double? Right = null);

public sealed class HistoricalDepth
{
    private readonly List<DepthPoint> _points = new();
    public double MaxIntervalSeconds { get; init; } = 15;
    public double MaxBitSpeed { get; init; } = 2;

    public void Add(DepthPoint point)
    {
        if (point.Bit == null && point.Hole == null) return;
        int n = LowerBound(point.Seconds);
        _points.Insert(n, point);
    }

    private int LowerBound(double t)
    {
        int l = 0, r = _points.Count;
        while (l < r)
        {
            int m = (l + r) / 2;
            if (_points[m].Seconds < t) l = m + 1;
            else r = m;
        }
        return l;
    }

    public DepthFix At(double t, double sensorOffset)
    {
        int i = LowerBound(t);
        (double? value, string status, double? left, double? right) Read(bool bit)
        {
            double? Value(DepthPoint p) => bit ? p.Bit : p.Hole;
            if (i == _points.Count) return (null, "waiting", null, null);
            var anchor = _points[i];
            bool Same(DepthPoint p) => p.Source == anchor.Source && p.ClockSection == anchor.ClockSection;
            int lo = i - 1, hi = i;
            while (hi < _points.Count && Same(_points[hi]) && Value(_points[hi]) == null) hi++;
            if (hi == _points.Count) return (null, "waiting", null, null);
            var b = _points[hi];
            if (!Same(b)) return (null, "boundary", null, null);
            bool Unique(int n)
            {
                var current = _points[n];
                for (int j = LowerBound(current.Seconds); j < _points.Count && _points[j].Seconds == current.Seconds; j++)
                    if (!Same(_points[j]) || (Value(_points[j]) is double d && d != Value(current))) return false;
                return true;
            }
            if (!Unique(hi)) return (null, "conflict", null, null);
            if (b.Seconds == t) return (Value(b), "exact", t, t);
            if (anchor.Source == DepthSourceKind.Manual) return (null, "manual", null, null);
            while (lo >= 0 && Same(_points[lo]) && Value(_points[lo]) == null) lo--;
            if (lo < 0 || !Same(_points[lo])) return (null, "boundary", null, null);
            var a = _points[lo];
            if (!Unique(lo)) return (null, "conflict", null, null);
            double dt = b.Seconds - a.Seconds;
            if (dt <= 0 || dt > MaxIntervalSeconds) return (null, "gap", a.Seconds, b.Seconds);
            double delta = (Value(b) - Value(a))!.Value;
            if (Math.Abs(delta) > MaxBitSpeed * dt) return (null, "jump", a.Seconds, b.Seconds);
            return (Value(a) + delta * ((t - a.Seconds) / dt), "interpolated", a.Seconds, b.Seconds);
        }
        var bit = Read(true);
        var hole = Read(false);
        return new(bit.value, hole.value, bit.value - sensorOffset, bit.status, bit.left, bit.right);
    }
}
