using System.Globalization;

namespace ProvodkaNG.Desktop.Services;

public enum OscilloscopeSweepMode
{
    Cyclic = 0,
    Scroll = 1
}

public enum OscilloscopeDisplayUnit
{
    Volts = 0,
    AdcCounts = 1
}

public enum OscilloscopeCoupling
{
    Ac = 0,
    Dc = 1
}

/// <summary>
/// Converts signed 32-bit ADS1262 / uco32 samples into physical input voltages
/// (Vref = 2.5 V internal reference, full-scale = ±2^31 counts, PGA gain = 2^gainIndex)
/// and formats AC/DC readings in human-readable units (В, мВ, мкВ, нВ).
/// </summary>
public static class OscilloscopeVoltageFormatter
{
    public const double AdcReferenceVolts = 2.5;
    public const double AdcFullScaleCounts = 2147483648.0; // 2^31

    public const string CyclicKey = "Cyclic";
    public const string ScrollKey = "Scroll";
    public const string VoltsKey = "Volts";
    public const string AdcCountsKey = "AdcCounts";
    public const string AcKey = "Ac";
    public const string DcKey = "Dc";

    public static int GetPgaGainFactor(int gainIndex)
        => 1 << Math.Clamp(gainIndex, 0, 5);

    public static double CountsToVolts(double counts, int gainIndex, bool divideByPga = true)
    {
        if (!double.IsFinite(counts))
            return 0.0;

        double divisor = divideByPga ? GetPgaGainFactor(gainIndex) : 1.0;
        return counts * (AdcReferenceVolts / AdcFullScaleCounts) / divisor;
    }

    public static double VoltsToCounts(double volts, int gainIndex, bool divideByPga = true)
    {
        if (!double.IsFinite(volts) || volts <= 0.0)
            return 0.0;

        double multiplier = divideByPga ? GetPgaGainFactor(gainIndex) : 1.0;
        return volts * multiplier * (AdcFullScaleCounts / AdcReferenceVolts);
    }

    public static string FormatVolts(double volts, bool showPlusSign = false)
    {
        if (!double.IsFinite(volts))
            return "0.0 мкВ";

        double abs = Math.Abs(volts);
        string sign = volts < -1e-12
            ? "-"
            : (showPlusSign && volts > 1e-12 ? "+" : string.Empty);

        if (abs >= 1.0)
        {
            string fmt = abs >= 10.0 ? "0.00" : "0.000";
            return $"{sign}{abs.ToString(fmt, CultureInfo.InvariantCulture)} В";
        }

        if (abs >= 1e-3)
        {
            double mv = abs * 1e3;
            string fmt = mv >= 100.0 ? "0.0" : (mv >= 10.0 ? "0.00" : "0.00");
            return $"{sign}{mv.ToString(fmt, CultureInfo.InvariantCulture)} мВ";
        }

        if (abs >= 1e-6)
        {
            double uv = abs * 1e6;
            string fmt = uv >= 100.0 ? "0" : "0.0";
            return $"{sign}{uv.ToString(fmt, CultureInfo.InvariantCulture)} мкВ";
        }

        if (abs >= 1e-9)
        {
            double nv = abs * 1e9;
            return $"{sign}{nv.ToString("0", CultureInfo.InvariantCulture)} нВ";
        }

        return "0.0 мкВ";
    }

    public static string FormatCounts(double counts, bool showPlusSign = false)
    {
        if (!double.IsFinite(counts))
            return "0";

        double abs = Math.Abs(counts);
        string sign = counts < -0.5
            ? "-"
            : (showPlusSign && counts > 0.5 ? "+" : string.Empty);

        if (abs >= 1_000_000.0)
            return $"{sign}{(abs / 1_000_000.0).ToString("0.00", CultureInfo.InvariantCulture)}M";
        if (abs >= 10_000.0)
            return $"{sign}{(abs / 1_000.0).ToString("0.0", CultureInfo.InvariantCulture)}k";

        return $"{sign}{abs.ToString("0", CultureInfo.InvariantCulture)}";
    }

    public static string FormatAmplitude(
        double peakCounts,
        OscilloscopeDisplayUnit unit,
        int gainIndex,
        bool divideByPga = true)
    {
        double absCounts = double.IsFinite(peakCounts) ? Math.Abs(peakCounts) : 0.0;
        if (unit == OscilloscopeDisplayUnit.AdcCounts)
            return $"±{FormatCounts(absCounts)}";

        double volts = CountsToVolts(absCounts, gainIndex, divideByPga);
        return $"±{FormatVolts(volts)}";
    }

    public static string FormatSignedValue(
        double counts,
        OscilloscopeDisplayUnit unit,
        int gainIndex,
        bool divideByPga = true)
    {
        if (unit == OscilloscopeDisplayUnit.AdcCounts)
            return FormatCounts(counts, showPlusSign: true);

        double volts = CountsToVolts(counts, gainIndex, divideByPga);
        return FormatVolts(volts, showPlusSign: true);
    }

    public static OscilloscopeSweepMode ParseSweepMode(string? stored)
    {
        if (string.Equals(stored, ScrollKey, StringComparison.OrdinalIgnoreCase))
            return OscilloscopeSweepMode.Scroll;
        return OscilloscopeSweepMode.Cyclic;
    }

    public static string ToStoredString(OscilloscopeSweepMode mode)
        => mode == OscilloscopeSweepMode.Scroll ? ScrollKey : CyclicKey;

    public static OscilloscopeDisplayUnit ParseDisplayUnit(string? stored)
    {
        if (string.Equals(stored, AdcCountsKey, StringComparison.OrdinalIgnoreCase))
            return OscilloscopeDisplayUnit.AdcCounts;
        return OscilloscopeDisplayUnit.Volts;
    }

    public static string ToStoredString(OscilloscopeDisplayUnit unit)
        => unit == OscilloscopeDisplayUnit.AdcCounts ? AdcCountsKey : VoltsKey;

    public static OscilloscopeCoupling ParseCoupling(string? stored)
    {
        if (string.Equals(stored, DcKey, StringComparison.OrdinalIgnoreCase))
            return OscilloscopeCoupling.Dc;
        return OscilloscopeCoupling.Ac;
    }

    public static string ToStoredString(OscilloscopeCoupling coupling)
        => coupling == OscilloscopeCoupling.Dc ? DcKey : AcKey;
}
