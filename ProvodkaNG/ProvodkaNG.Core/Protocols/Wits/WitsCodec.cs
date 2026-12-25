using System.Globalization;
using System.Text;
using ProvodkaNG.Core.Depth;
using ProvodkaNG.Core.Models;
using ProvodkaNG.Core.Native;
using ProvodkaNG.Core.Witsml;

namespace ProvodkaNG.Core.Protocols.Wits;

/// <summary>
/// Strict WITS Level 0 packet encoder and parser ("&amp;&amp;\r\n&lt;4-digit-code&gt;&lt;value&gt;\r\n!!\r\n").
/// Guarantees CultureInfo.InvariantCulture (decimal dot '.') on every numeric value.
/// </summary>
public static class WitsCodec
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static string BuildPriorityToolfacePacket(
        ToolfaceReading reading,
        SensorDepths? depths,
        WitsMappingProfile profile)
    {
        if (!ToolfaceCorrection.IsMeasured(reading.AngleDeg)) return string.Empty;
        var items = new List<(string Code, string Value)>(3);

        if (depths is not null && depths.ZtsMdM > 0)
            AddNumeric(items, profile, "SurveyMd", depths.ZtsMdM);

        string key = reading.Channel == DspToolfaceChannel.Magnetic ? "OtkMag" : "OtkGrav";
        AddNumeric(items, profile, key, reading.AngleDeg);

        return FormatPacket(items);
    }

    public static string BuildTelemetryFramePacket(
        FrameSnapshot frame,
        SensorDepths? depths,
        WitsMappingProfile profile)
    {
        var items = new List<(string Code, string Value)>(20);

        if (depths is not null)
        {
            if (depths.BottomHoleMdM > 0 || depths.BitMdM > 0)
            {
                var utc = DateTimeOffset.UtcNow;
                items.Add(("0105", utc.ToString("yyMMdd", Inv)));
                items.Add(("0106", utc.ToString("HHmmss", Inv)));
                AddNumeric(items, profile, "BitMd", depths.BitMdM);
                AddNumeric(items, profile, "BottomHoleMd", depths.BottomHoleMdM);
            }
            if (depths.ZtsMdM > 0) AddNumeric(items, profile, "SurveyMd", depths.ZtsMdM);
            if (depths.GkZtsMdM > 0) AddNumeric(items, profile, "GkMd", depths.GkZtsMdM);
        }

        // Record 07 — Directional / Inclinometry
        AddNumeric(items, profile, "ZuZts", frame.ZuDeg);
        if (frame.AzTrueDeg > -9000.0) AddNumeric(items, profile, "AzTrueZts", frame.AzTrueDeg);
        if (frame.AzKorrDeg > -9000.0) AddNumeric(items, profile, "AzMagZts", frame.AzKorrDeg);
        if (ToolfaceCorrection.IsMeasured(frame.OtkGravDeg)) AddNumeric(items, profile, "OtkGrav", frame.OtkGravDeg);
        if (ToolfaceCorrection.IsMeasured(frame.OtkMagDeg)) AddNumeric(items, profile, "OtkMag", frame.OtkMagDeg);
        AddNumeric(items, profile, "GTotal", frame.GTotal);
        AddNumeric(items, profile, "HTotal", frame.HTotal);
        AddNumeric(items, profile, "DipCalc", frame.DipCalcDeg);

        // Record 08 — MWD / LWD Logging
        AddNumeric(items, profile, "GkZts", frame.GkZts);
        AddNumeric(items, profile, "TempZts", frame.TempZts);
        AddNumeric(items, profile, "VibrZts", BatTelemetry.Vibration(frame.VibrZts).Value);
        AddNumeric(items, profile, "VoltZts", frame.VoltZts);
        AddNumeric(items, profile, "BatteryPct", BatTelemetry.Battery(frame.BatteryPct).Value);
        AddNumeric(items, profile, "RpmZts", frame.RpmZts);

        if (frame.FormatId == DspFrameFormat.NdmGkRetr)
        {
            AddNumeric(items, profile, "ZuNdm", frame.ZuNdmDeg);
            AddNumeric(items, profile, "GkUpNdm", frame.GkUpNdm);
            AddNumeric(items, profile, "GkDnNdm", frame.GkDnNdm);
            AddNumeric(items, profile, "WobNdm", frame.WobNdm);
            AddNumeric(items, profile, "TorqueNdm", frame.TorqueNdm);
            AddNumeric(items, profile, "PressNdm", frame.PressNdm);
        }

        return FormatPacket(items);
    }

    public static string BuildStaticSurveyPacket(TrajectoryStationRecord station, WitsMappingProfile profile)
    {
        var items = new List<(string Code, string Value)>(10);
        AddNumeric(items, profile, "SurveyMd", station.MdM);
        AddNumeric(items, profile, "ZuZts", station.InclinationDeg);
        AddNumeric(items, profile, "AzTrueZts", station.AzimuthTrueDeg);
        AddNumeric(items, profile, "AzMagZts", station.AzimuthMagDeg);
        AddNumeric(items, profile, "OtkGrav", station.OtkStaticDeg);
        AddNumeric(items, profile, "GTotal", station.GTotal);
        AddNumeric(items, profile, "HTotal", station.HTotal);
        AddNumeric(items, profile, "DipCalc", station.DipCalcDeg);
        return FormatPacket(items);
    }

    public static string BuildServiceEventPacket(double? mdM, string message, WitsMappingProfile profile)
    {
        var items = new List<(string Code, string Value)>(2);
        if (mdM.HasValue && mdM.Value > 0)
            AddNumeric(items, profile, "EventMd", mdM.Value);

        var textMap = profile.FindByInternalKey("EventText");
        if (textMap is not null && !string.IsNullOrWhiteSpace(message))
        {
            string clean = message.Replace("\r", " ").Replace("\n", " ").Trim();
            if (clean.Length > 120) clean = clean[..120];
            items.Add((textMap.WitsCode, clean));
        }

        return FormatPacket(items);
    }

    public static string FormatPacket(IReadOnlyList<(string Code, string Value)> items)
    {
        if (items.Count == 0) return string.Empty;
        var sb = new StringBuilder(128);
        sb.Append("&&\r\n");
        foreach (var (code, val) in items)
        {
            if (string.IsNullOrWhiteSpace(code) || string.IsNullOrEmpty(val))
                continue;
            sb.Append(code).Append(val).Append("\r\n");
        }
        sb.Append("!!\r\n");
        return sb.ToString();
    }

    public static WitsInboundPacket? TryParseInboundPacket(string rawFrame, WitsMappingProfile profile, DateTimeOffset? receivedUtc = null)
    {
        var received = receivedUtc ?? DateTimeOffset.UtcNow;
        if (string.IsNullOrWhiteSpace(rawFrame)) return null;

        var rawItems = new Dictionary<string, string>(StringComparer.Ordinal);
        string[] lines = rawFrame.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        foreach (string rawLine in lines)
        {
            string line = rawLine.Trim();
            if (line.Length < 5 || line == "&&" || line == "!!") continue;

            string code = line[..4];
            if (!IsFourDigits(code)) continue;

            string val = line[4..].Trim();
            rawItems[code] = val;
        }

        if (rawItems.Count == 0) return null;

        double? bhMd = ExtractConvertedValue(rawItems, profile, "BottomHoleMd", "0110");
        double? bitMd = ExtractConvertedValue(rawItems, profile, "BitMd", "0108");

        DateTimeOffset? gti = null;
        if (rawItems.TryGetValue("0105", out var date) && rawItems.TryGetValue("0106", out var time)
            && date.Length is 6 or 8 && time.Length is >= 1 and <= 6)
        {
            // Resolve YY against the receiving century, including a year boundary.
            if (date.Length == 6 && int.TryParse(date[..2], NumberStyles.None, Inv, out int yy))
            {
                int year = received.Year / 100 * 100 + yy;
                if (year > received.Year + 49) year -= 100;
                if (year < received.Year - 50) year += 100;
                date = year.ToString("D4", Inv) + date[2..];
            }
            if (DateTimeOffset.TryParseExact(date + time.PadLeft(6, '0'), "yyyyMMddHHmmss", Inv,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var timestamp))
                gti = timestamp;
        }
        return new WitsInboundPacket(received, rawFrame, rawItems, bhMd, bitMd, gti);
    }

    /// <summary>
    /// Converts an inbound WITS packet with converted metric depths back to a normalized metric WITS string
    /// for feeding into DepthDispatcher.WitsProvider.
    /// </summary>
    public static string BuildNormalizedMetricDepthPacket(double? bottomHoleMdM, double? bitMdM)
    {
        var items = new List<(string, string)>(2);
        if (bottomHoleMdM.HasValue)
            items.Add(("0110", bottomHoleMdM.Value.ToString("F3", Inv)));
        if (bitMdM.HasValue)
            items.Add(("0108", bitMdM.Value.ToString("F3", Inv)));
        return FormatPacket(items);
    }

    private static void AddNumeric(
        List<(string Code, string Value)> items,
        WitsMappingProfile profile,
        string internalKey,
        double internalValue)
    {
        if (!double.IsFinite(internalValue) || internalValue < -9000.0)
            return;

        var map = profile.FindByInternalKey(internalKey);
        if (map is null || string.IsNullOrWhiteSpace(map.WitsCode))
            return;

        double converted = profile.ConvertOutgoing(internalValue, map);
        int dec = Math.Clamp(map.Decimals, 0, 4);
        if (internalKey is "OtkGrav" or "OtkMag" && map.UnitKind == WitsUnitKind.None && converted == internalValue)
            converted = ToolfaceCorrection.Rounded(internalValue, dec);
        items.Add((map.WitsCode, converted.ToString($"F{dec}", Inv)));
    }

    private static double? ExtractConvertedValue(
        Dictionary<string, string> rawItems,
        WitsMappingProfile profile,
        string internalKey,
        string fallbackCode)
    {
        var map = profile.FindByInternalKey(internalKey);
        if (map is null && profile.Channels.Any(c => string.Equals(c.InternalKey, internalKey, StringComparison.OrdinalIgnoreCase)))
            return null; // Explicitly disabled channel.
        string code = map?.WitsCode ?? fallbackCode;

        if (!rawItems.TryGetValue(code, out string? rawVal))
            return null;

        string normalized = rawVal.Replace(',', '.');
        if (!double.TryParse(normalized, NumberStyles.Float, Inv, out double extVal) || !double.IsFinite(extVal))
            return null;

        double internalVal = map is not null ? profile.ConvertIncoming(extVal, map) : extVal / profile.GetUnitFactorFromInternal(WitsUnitKind.Length);
        return internalVal >= 0.0 && internalVal < 100000.0 ? internalVal : null;
    }

    private static bool IsFourDigits(string s) =>
        s.Length == 4 && char.IsDigit(s[0]) && char.IsDigit(s[1]) && char.IsDigit(s[2]) && char.IsDigit(s[3]);
}
