using System.Globalization;
using ProvodkaNG.Core.Native;

namespace ProvodkaNG.Desktop.Services;

public enum ToolfaceChannelFilter
{
    Auto = 0,
    GravityOnly = 1,
    MagneticOnly = 2,
    StaticOnly = 3
}

public enum ToolfaceAngleFormat
{
    Range0To360 = 0,
    SignedLeftRight = 1
}

/// <summary>
/// Serialization, normalization, and formatting helpers for Toolface (Отклонитель) window settings.
/// </summary>
public static class ToolfaceSettingsHelper
{
    public const int DefaultHistoryLength = 6;
    public const double DefaultToleranceDeg = 15.0;

    public const string AutoKey = "Auto";
    public const string GravityOnlyKey = "GravityOnly";
    public const string MagneticOnlyKey = "MagneticOnly";
    public const string StaticOnlyKey = "StaticOnly";

    public const string Range0To360Key = "Range0To360";
    public const string SignedLeftRightKey = "SignedLeftRight";

    public static ToolfaceChannelFilter ParseChannelFilter(string? stored)
    {
        if (string.Equals(stored, GravityOnlyKey, StringComparison.OrdinalIgnoreCase))
            return ToolfaceChannelFilter.GravityOnly;
        if (string.Equals(stored, MagneticOnlyKey, StringComparison.OrdinalIgnoreCase))
            return ToolfaceChannelFilter.MagneticOnly;
        if (string.Equals(stored, StaticOnlyKey, StringComparison.OrdinalIgnoreCase))
            return ToolfaceChannelFilter.StaticOnly;
        return ToolfaceChannelFilter.Auto;
    }

    public static string ToStoredString(ToolfaceChannelFilter filter) => filter switch
    {
        ToolfaceChannelFilter.GravityOnly => GravityOnlyKey,
        ToolfaceChannelFilter.MagneticOnly => MagneticOnlyKey,
        ToolfaceChannelFilter.StaticOnly => StaticOnlyKey,
        _ => AutoKey
    };

    public static ToolfaceAngleFormat ParseAngleFormat(string? stored)
    {
        if (string.Equals(stored, SignedLeftRightKey, StringComparison.OrdinalIgnoreCase))
            return ToolfaceAngleFormat.SignedLeftRight;
        return ToolfaceAngleFormat.Range0To360;
    }

    public static string ToStoredString(ToolfaceAngleFormat format)
        => format == ToolfaceAngleFormat.SignedLeftRight ? SignedLeftRightKey : Range0To360Key;

    public static bool MatchesChannelFilter(DspToolfaceChannel channel, ToolfaceChannelFilter filter) => filter switch
    {
        ToolfaceChannelFilter.GravityOnly => channel == DspToolfaceChannel.Gravity,
        ToolfaceChannelFilter.MagneticOnly => channel == DspToolfaceChannel.Magnetic,
        ToolfaceChannelFilter.StaticOnly => channel == DspToolfaceChannel.Static,
        _ => true
    };

    public static int NormalizeHistoryLength(int count) => count switch
    {
        <= 0 => 0,
        <= 8 => 6,
        <= 18 => 12,
        _ => 24
    };

    public static double NormalizeToleranceDeg(double tolDeg)
    {
        if (!double.IsFinite(tolDeg) || tolDeg <= 0.0)
            return DefaultToleranceDeg;
        if (tolDeg <= 7.5)
            return 5.0;
        if (tolDeg <= 12.5)
            return 10.0;
        if (tolDeg <= 22.5)
            return 15.0;
        return 30.0;
    }

    public static double NormalizeAngle360(double angleDeg)
    {
        if (!double.IsFinite(angleDeg))
            return 0.0;
        double mod = angleDeg % 360.0;
        if (mod < 0.0)
            mod += 360.0;
        return mod >= 360.0 ? 0.0 : mod;
    }

    public static double NormalizeOffsetDeg(double offsetDeg)
    {
        if (!double.IsFinite(offsetDeg))
            return 0.0;
        double wrapped = ((offsetDeg + 180.0) % 360.0 + 360.0) % 360.0 - 180.0;
        if (Math.Abs(wrapped + 180.0) < 1e-6)
            return 180.0;
        return Math.Abs(wrapped) < 1e-6 ? 0.0 : Math.Round(wrapped, 1);
    }

    public static double ToSignedAngle180(double angleDeg)
    {
        double a = NormalizeAngle360(angleDeg);
        return a > 180.0 ? a - 360.0 : a;
    }

    public static string FormatAngle(double angleDeg, ToolfaceAngleFormat format)
    {
        double a = NormalizeAngle360(angleDeg);
        if (format == ToolfaceAngleFormat.SignedLeftRight)
        {
            double signed = ToSignedAngle180(a);
            double abs = Math.Abs(signed);
            if (abs < 0.05)
                return "0.0°";
            if (Math.Abs(abs - 180.0) < 0.05)
                return "180.0°";
            string side = signed > 0.0 ? "П" : "Л";
            return string.Create(CultureInfo.InvariantCulture, $"{abs:0.0}° {side}");
        }

        return string.Create(CultureInfo.InvariantCulture, $"{a:0.0}°");
    }

    public static string FormatElapsedInterval(double? elapsedSec)
    {
        if (!elapsedSec.HasValue || !double.IsFinite(elapsedSec.Value) || elapsedSec.Value < 0.0)
            return "—";

        double sec = elapsedSec.Value;
        if (sec < 60.0)
            return string.Create(CultureInfo.InvariantCulture, $"{sec:0.0} с");

        int totalSeconds = (int)Math.Floor(sec);
        if (totalSeconds < 3600)
        {
            int mins = totalSeconds / 60;
            int remSec = totalSeconds % 60;
            return string.Create(CultureInfo.InvariantCulture, $"{mins}м {remSec:00}с");
        }

        int hours = totalSeconds / 3600;
        int remMins = (totalSeconds % 3600) / 60;
        return string.Create(CultureInfo.InvariantCulture, $"{hours}ч {remMins:00}м");
    }

    public static double EstimateNominalOtkIntervalSec(
        DspFrameFormat format,
        double carrierFreqHz,
        double? knownFramePeriodSec = null,
        int playbackSpeedMultiplier = 1)
    {
        double frameSec;
        if (knownFramePeriodSec.HasValue && double.IsFinite(knownFramePeriodSec.Value) && knownFramePeriodSec.Value > 0.5)
        {
            frameSec = knownFramePeriodSec.Value;
        }
        else
        {
            double carrier = double.IsFinite(carrierFreqHz) && carrierFreqHz > 0.1 ? carrierFreqHz : 5.0;
            int physVectors = format switch
            {
                DspFrameFormat.NdmGkRetr => 111,
                DspFrameFormat.GkRetr => 47,
                DspFrameFormat.Std => 33,
                DspFrameFormat.StdRetr => 41,
                DspFrameFormat.Geomash256 => 59,
                DspFrameFormat.Geomash256Retr => 63,
                DspFrameFormat.Geomash => 33,
                DspFrameFormat.GeomashRetr => 35,
                _ => 39
            };
            double totalChips = DspConstants.SyncChips + physVectors * DspConstants.VecChips;
            frameSec = totalChips / (2.0 * carrier);
        }

        double otkSlotsPerFrame = format == DspFrameFormat.NdmGkRetr ? 7.0 : 4.0;
        double speedMult = playbackSpeedMultiplier > 0 ? playbackSpeedMultiplier : 1.0;
        double nominal = (frameSec / otkSlotsPerFrame) / speedMult;
        return Math.Clamp(nominal, 0.25, 120.0);
    }
}
