using ProvodkaNG.Core.Native;

namespace ProvodkaNG.Core.Models;

/// <summary>Converts a measured toolface to the bent-sub reference. Never rotate
/// azimuth, inclination, an already corrected result, or a protocol sentinel.</summary>
public static class ToolfaceCorrection
{
    public static bool IsMeasured(double rawDeg) => rawDeg is >= 0.0 and <= 360.0;

    public static double Apply(double rawDeg, double offsetDeg)
    {
        if (!IsMeasured(rawDeg) || !double.IsFinite(offsetDeg)) return double.NaN;
        double result = (rawDeg + offsetDeg % 360.0) % 360.0;
        if (result < 0.0) result += 360.0;
        return result is 0.0 or >= 360.0 ? 0.0 : result;
    }

    public static FrameSnapshot Apply(FrameSnapshot raw, double offsetDeg)
    {
        bool unavailable = raw.FormatId is DspFrameFormat.Geomash or DspFrameFormat.GeomashRetr
            or DspFrameFormat.Geomash256 or DspFrameFormat.Geomash256Retr;
        return raw with
        {
            OtkGravDeg = unavailable ? double.NaN : Apply(raw.OtkGravDeg, offsetDeg),
            OtkMagDeg  = unavailable ? double.NaN : Apply(raw.OtkMagDeg, offsetDeg),
            OtkStatDeg = unavailable ? double.NaN : Apply(raw.OtkStatDeg, offsetDeg)
        };
    }

    /// <summary>Round for the published precision and wrap 360 back to 0.</summary>
    public static double Rounded(double deg, int decimals) =>
        IsMeasured(deg) ? Math.Round(deg, decimals, MidpointRounding.ToEven) % 360.0 : double.NaN;
}
