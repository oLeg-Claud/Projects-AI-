using ProvodkaNG.Core.Models;
using System.Globalization;
using System.Text.Json.Serialization;

namespace ProvodkaNG.Core.Witsml;

/// <summary>
/// Energistics WITSML 1.4.1.1 well passport (well.xml).
/// </summary>
public sealed class WellPassport
{
    public string UidWell { get; set; } = string.Empty;
    public string Name { get; set; } = "Скважина 1";
    public string Field { get; set; } = "Месторождение";
    public string Pad { get; set; } = "Куст 1";
    public string OperatorName { get; set; } = string.Empty;
    public string Country { get; set; } = "RU";
    public string Region { get; set; } = string.Empty;

    /// <summary>
    /// Standard (non-DST) well time zone per WITSML 1.4.1.1 grp_well/timeZone ("Z" or "±HH:MM").
    /// Empty for legacy pre-fix well.xml files until explicitly confirmed by the operator.
    /// </summary>
    public string TimeZone { get; set; } = string.Empty;

    [JsonIgnore]
    public bool IsTimeZoneConfirmed => WitsmlXmlSerializer.IsValidTimeZone(TimeZone);

    public WellPassport Clone() => (WellPassport)MemberwiseClone();

    public double AltitudeM { get; set; } = 0.0;
    public double LatitudeDeg { get; set; } = 0.0;
    public double LongitudeDeg { get; set; } = 0.0;
    public DateTimeOffset CreatedUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset LastModifiedUtc { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>
/// Energistics WITSML 1.4.1.1 wellbore passport (wellbore.xml) including reference magnetic field.
/// </summary>
public sealed class WellborePassport
{
    public string UidWell { get; set; } = string.Empty;
    public string UidWellbore { get; set; } = string.Empty;
    public string Name { get; set; } = "Ствол 1";
    public string WellboreType { get; set; } = "initial";
    public string Status { get; set; } = "active";
    public double KickoffMdM { get; set; } = 0.0;
    public double PlannedMdM { get; set; } = 3000.0;

    /// <summary>Reference geomagnetic field intensity H_ref (nT).</summary>
    public double RefHopNt { get; set; } = 46500.0;

    /// <summary>Reference geomagnetic inclination / dip (deg).</summary>
    public double RefDipDeg { get; set; } = 71.0;

    /// <summary>Magnetic declination (deg).</summary>
    public double RefDecDeg { get; set; } = 0.0;

    /// <summary>Grid convergence / meridian correction (deg).</summary>
    public double MeridianConvergenceDeg { get; set; } = 0.0;

    /// <summary>Reference gravity G_ref (g).</summary>
    public double RefGravityG { get; set; } = 1.0;

    /// <summary>Reference azimuth Az_op for vertical section (deg).</summary>
    public double RefAzOpDeg { get; set; } = 0.0;

    /// <summary>Optional trajectory tie-in point for drilling starting below surface (MD > 0).</summary>
    public bool HasTieIn { get; set; }
    public double TieInMdM { get; set; }
    public double TieInInclinationDeg { get; set; }
    public double TieInAzimuthTrueDeg { get; set; }
    public double TieInTvdM { get; set; }
    public double TieInNorthM { get; set; }
    public double TieInEastM { get; set; }

    public TrajectoryTieIn? ToTieIn() =>
        HasTieIn && double.IsFinite(TieInMdM) && TieInMdM >= 0.0
            ? new TrajectoryTieIn(
                TieInMdM,
                double.IsFinite(TieInInclinationDeg) ? TieInInclinationDeg : 0.0,
                double.IsFinite(TieInAzimuthTrueDeg) ? TieInAzimuthTrueDeg : 0.0,
                double.IsFinite(TieInTvdM) ? TieInTvdM : TieInMdM,
                double.IsFinite(TieInNorthM) ? TieInNorthM : 0.0,
                double.IsFinite(TieInEastM) ? TieInEastM : 0.0)
            : null;

    public DateTimeOffset LastModifiedUtc { get; set; } = DateTimeOffset.UtcNow;

    public WellborePassport Clone() => (WellborePassport)MemberwiseClone();
}

/// <summary>
/// Sensor-to-bit distances ("мертвые концы", m) from bharun.xml Tubular / SensorOffset section.
/// </summary>
public sealed class SensorOffsets
{
    /// <summary>mkonec_zts: distance from bit to ZTS inclinometer package (m).</summary>
    public double MkonecZtsM { get; set; } = 12.5;

    /// <summary>mkonec_gkzts: distance from bit to ZTS gamma-ray sensor (m).</summary>
    public double MkonecGkZtsM { get; set; } = 14.0;

    /// <summary>mkonec_ndm: distance from bit to near-bit module NDM (m).</summary>
    public double MkonecNdmM { get; set; } = 2.0;

    public SensorOffsets Clone() => new()
    {
        MkonecZtsM = MkonecZtsM,
        MkonecGkZtsM = MkonecGkZtsM,
        MkonecNdmM = MkonecNdmM
    };
}

/// <summary>
/// Energistics WITSML 1.4.1.1 BHA Run passport (bharun.xml).
/// </summary>
public sealed class BhaRunPassport
{
    public string UidWell { get; set; } = string.Empty;
    public string UidWellbore { get; set; } = string.Empty;
    public string UidBhaRun { get; set; } = string.Empty;
    public string UidTubular { get; set; } = string.Empty;
    public int RunNumber { get; set; } = 1;
    public string Name { get; set; } = "Рейс 01";
    public string ReasonTrip { get; set; } = "Бурение";
    public string BhaDescription { get; set; } = "КНБК ЗТС + НДМ";
    public double BitDiameterMm { get; set; } = 215.9;
    public double StartMdM { get; set; } = 0.0;
    public double EndMdM { get; set; } = 0.0;
    public DateTimeOffset StartTimeUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? EndTimeUtc { get; set; }
    // Signed mark-to-bent-sub-up angle from the run's setup record, never a workstation preference.
    // The default preserves old run documents that did not have this parameter.
    private readonly double _toolfaceOffsetDeg;
    public double ToolfaceOffsetDeg
    {
        get => _toolfaceOffsetDeg;
        init => _toolfaceOffsetDeg = double.IsFinite(value)
            ? value
            : throw new ArgumentOutOfRangeException(nameof(value), "Toolface offset must be finite.");
    }

    public SensorOffsets Offsets { get; set; } = new();

    /// <summary>Manual technological DLS warning alarm threshold for this run (deg / 30 m; &lt;= 0 disables).</summary>
    public double DlsWarnDegPer30m { get; set; } = 2.0;

    /// <summary>Manual technological DLS critical alarm threshold for this run (deg / 30 m; &lt;= 0 disables).</summary>
    public double DlsCriticalDegPer30m { get; set; } = 3.5;
}

/// <summary>
/// Static survey station (trajectoryStation in trajectory_runXX.xml and trajectory_survey.xml).
/// </summary>
public sealed class TrajectoryStationRecord
{
    public string Uid { get; set; } = Guid.NewGuid().ToString("N")[..12];
    public int RunNumber { get; set; } = 1;
    public string UidBhaRun { get; set; } = string.Empty;
    public DateTimeOffset TimestampUtc { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>Bit measured depth at station capture (m).</summary>
    public double BitMdM { get; set; }

    /// <summary>Inclinometer measured depth MD_sensor = MD_bit - mkonec_zts (m).</summary>
    public double MdM { get; set; }

    /// <summary>Inclination / zenith angle ZTS (deg).</summary>
    public double InclinationDeg { get; set; }

    /// <summary>True azimuth (deg, 0..360).</summary>
    public double AzimuthTrueDeg { get; set; }

    /// <summary>Magnetic corrected azimuth (deg, 0..360).</summary>
    public double AzimuthMagDeg { get; set; }

    /// <summary>Raw uncorrected azimuth (deg, 0..360).</summary>
    public double AzimuthRawDeg { get; set; }

    /// <summary>Static toolface angle (deg).</summary>
    public double OtkStaticDeg { get; set; }

    /// <summary>Near-bit inclination NDM (deg), NaN if unavailable.</summary>
    public double ZuNdmDeg { get; set; } = double.NaN;

    /// <summary>Gravity vector components and total magnitude (g).</summary>
    public double Gx { get; set; }
    public double Gy { get; set; }
    public double Gz { get; set; }
    public double GTotal { get; set; } = 1.0;

    /// <summary>Magnetic field vector components and total magnitude (nT).</summary>
    public double Hx { get; set; }
    public double Hy { get; set; }
    public double Hz { get; set; }
    public double HTotal { get; set; }
    public double DipCalcDeg { get; set; }

    /// <summary>Reference H and G active during capture.</summary>
    public double RefHopNt { get; set; } = 46500.0;
    public double RefGravityG { get; set; } = 1.0;

    /// <summary>Quality indicator (0..100%) and CRC status.</summary>
    public int QualityPct { get; set; } = 100;
    public int CrcValid { get; set; } = 1;

    /// <summary>Only approved stations are stitched into trajectory_survey.xml and exported to .stat/.in/.sur.</summary>
    public bool IsApproved { get; set; } = true;

    public string Comment { get; set; } = string.Empty;
}

/// <summary>
/// Minimum-curvature computed 3D trajectory coordinates for a station.
/// </summary>
public sealed record ComputedTrajectoryPoint(
    TrajectoryStationRecord Station,
    double TvdM,
    double NorthM,
    double EastM,
    double DoglegDegPer30M,
    double VerticalSectionM);

/// <summary>
/// Depth-indexed drilling log row (log_depth_runXX.xml and log_summary_depth.xml).
/// Missing values are stored as double.NaN and exported as -9999.000 in LAS 2.0.
/// </summary>
public sealed class DepthLogRecord
{
    public DateTimeOffset TimestampUtc { get; set; } = DateTimeOffset.UtcNow;
    public int RunNumber { get; set; } = 1;

    /// <summary>Primary index depth (m) — sensor-corrected ZTS MD (or bit MD when offsets=0).</summary>
    public double MdM { get; set; }

    /// <summary>Bit measured depth (m).</summary>
    public double BitMdM { get; set; }

    /// <summary>Bottom-hole measured depth (m).</summary>
    public double BottomHoleMdM { get; set; }

    /// <summary>Gamma-ray sensor MD (m).</summary>
    public double GkZtsMdM { get; set; }

    /// <summary>NDM sensor MD (m).</summary>
    public double NdmMdM { get; set; }

    public double ZuZtsDeg { get; set; } = double.NaN;
    public double AzMagZtsDeg { get; set; } = double.NaN;
    public double AzTrueZtsDeg { get; set; } = double.NaN;
    public double OtkZtsDeg { get; set; } = double.NaN;
    public double GkZts { get; set; } = double.NaN;
    public double TempZtsC { get; set; } = double.NaN;
    public double RpmZts { get; set; } = double.NaN;
    private BatReading _vibration = BatTelemetry.Vibration(double.NaN);
    public double VibrZts { get => _vibration.Value; set => _vibration = BatTelemetry.Vibration(value); }
    public BatStatus VibrStatus { get => _vibration.Status; set => _vibration = _vibration.WithStatus(value); }

    public double ZuNdmDeg { get; set; } = double.NaN;
    public double GkUpNdm { get; set; } = double.NaN;
    public double GkDnNdm { get; set; } = double.NaN;
    public double WobNdm { get; set; } = double.NaN;
    public double TorqueNdm { get; set; } = double.NaN;
    public double PressNdm { get; set; } = double.NaN;
}

/// <summary>
/// Time-indexed telemetry log row (log_time_runXX.xml).
/// </summary>
public sealed class TimeLogRecord
{
    public DateTimeOffset? GtiTimestampUtc { get; set; }
    public DateTimeOffset? DepthReceivedUtc { get; set; }
    public DateTimeOffset? DepthTimeUtc { get; set; }
    public DateTimeOffset TimestampUtc { get; set; } = DateTimeOffset.UtcNow;
    public int FrameNumber { get; set; }
    public bool IsStaticMode { get; set; }
    public double BitMdM { get; set; }
    public double BottomHoleMdM { get; set; }
    public double ZuZtsDeg { get; set; }
    public double AzTrueZtsDeg { get; set; }
    public double OtkDeg { get; set; }
    public double GkZts { get; set; }
    public double TempZtsC { get; set; }
    public double VoltZts { get; set; }
    public double RpmZts { get; set; } = double.NaN;
    private BatReading _vibration = BatTelemetry.Vibration(double.NaN);
    public double VibrZts { get => _vibration.Value; set => _vibration = BatTelemetry.Vibration(value); }
    public BatStatus VibrStatus { get => _vibration.Status; set => _vibration = _vibration.WithStatus(value); }
    private BatReading _battery = BatTelemetry.Battery(double.NaN);
    public double BatteryPct { get => _battery.Value; set => _battery = BatTelemetry.Battery(value); }
    public BatStatus BatteryStatus { get => _battery.Status; set => _battery = _battery.WithStatus(value); }
    public int SyncCorrPct { get; set; }
    public double ZuNdmDeg { get; set; } = double.NaN;
    public double GkUpNdm { get; set; } = double.NaN;
    public double GkDnNdm { get; set; } = double.NaN;
}

/// <summary>
/// Event / operator / alarm message (message_runXX.xml).
/// </summary>
public sealed class RunMessageRecord
{
    public string Uid { get; set; } = Guid.NewGuid().ToString("N")[..12];
    public DateTimeOffset TimestampUtc { get; set; } = DateTimeOffset.UtcNow;
    public double? MdM { get; set; }
    public string Category { get; set; } = "ИНФО";
    public string Severity { get; set; } = "informational";
    public string MessageText { get; set; } = string.Empty;
}

public enum OutboxStatus
{
    Pending = 0,
    Failed = 1,
    Sent = 2
}

/// <summary>
/// Persistent Outbox queue entry for background SOAP synchronization with a WITSML 1.4.1.1 server.
/// </summary>
public sealed class WitsmlOutboxItem
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public long Version { get; set; } = 1;
    public string DeduplicationKey { get; set; } = string.Empty;
    public string WmlTypeIn { get; set; } = "trajectory";
    public string SoapMethod { get; set; } = "WMLS_UpdateInStore";
    public string XmlIn { get; set; } = string.Empty;
    public DateTimeOffset CreatedUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? LastAttemptUtc { get; set; }
    public int AttemptCount { get; set; }
    public OutboxStatus Status { get; set; } = OutboxStatus.Pending;
    public string LastError { get; set; } = string.Empty;

    public WitsmlOutboxItem Clone() => new()
    {
        Id = Id,
        Version = Math.Max(1, Version),
        DeduplicationKey = DeduplicationKey,
        WmlTypeIn = WmlTypeIn,
        SoapMethod = SoapMethod,
        XmlIn = XmlIn,
        CreatedUtc = CreatedUtc,
        LastAttemptUtc = LastAttemptUtc,
        AttemptCount = AttemptCount,
        Status = Status,
        LastError = LastError
    };
}

/// <summary>
/// In-memory representation of a single run folder (Рейс_XX/).
/// </summary>
public sealed class RunWorkspace
{
    public string RunDirectory { get; set; } = string.Empty;
    public string RawDirectory { get; set; } = string.Empty;
    public BhaRunPassport BhaRun { get; set; } = new();
    public List<TrajectoryStationRecord> Stations { get; set; } = new();
    public List<DepthLogRecord> DepthLogs { get; set; } = new();
    public List<TimeLogRecord> TimeLogs { get; set; } = new();
    public List<RunMessageRecord> Messages { get; set; } = new();

    public string RunCode => $"Рейс_{BhaRun.RunNumber:D2}";
}

/// <summary>
/// In-memory representation of an entire well project folder (Заезд_...).
/// </summary>
public sealed class WellProjectWorkspace
{
    public string RootDirectory { get; set; } = string.Empty;
    public WellPassport Well { get; set; } = new();
    public WellborePassport Wellbore { get; set; } = new();
    public List<RunWorkspace> Runs { get; set; } = new();
    public List<TrajectoryStationRecord> SummaryTrajectory { get; set; } = new();
    public List<PlannedTrajectoryPoint> PlannedTrajectory { get; set; } = new();
    public List<DepthLogRecord> SummaryDepthLogs { get; set; } = new();
    public List<WitsmlOutboxItem> Outbox { get; set; } = new();
    public int ActiveRunNumber { get; set; }

    private volatile bool _isOutboxDetached;
    private volatile bool _hasPassportSaveFailure;
    private volatile bool _isProjectSaveIncomplete;

    // These flags fence new run creation and outbound traffic during a save and
    // after a failed save. Local telemetry/archive persistence is not disabled.
    [JsonIgnore]
    public bool HasPassportSaveFailure
    {
        get => _hasPassportSaveFailure;
        internal set => _hasPassportSaveFailure = value;
    }

    [JsonIgnore]
    public bool IsProjectSaveIncomplete
    {
        get => _isProjectSaveIncomplete;
        set => _isProjectSaveIncomplete = value;
    }

    /// <summary>
    /// Set to true when a workspace instance is detached by the UI upon switching/reopening
    /// a project, preventing any stale in-flight Outbox sweep from overwriting the new outbox.json.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsOutboxDetached
    {
        get => _isOutboxDetached;
        set => _isOutboxDetached = value;
    }

    public RunWorkspace? GetActiveRun() =>
        Runs.FirstOrDefault(r => r.BhaRun.RunNumber == ActiveRunNumber) ?? Runs.LastOrDefault();
}

/// <summary>
/// Optional trajectory tie-in reference point for drilling starting below surface (e.g. sidetrack or intermediate section).
/// </summary>
public sealed record TrajectoryTieIn(
    double MdM,
    double InclinationDeg,
    double AzimuthTrueDeg,
    double TvdM,
    double NorthM,
    double EastM);

/// <summary>
/// Standard Minimum Curvature 3D trajectory solver (SPE / industry standard).
/// </summary>
public static class TrajectoryCalculator
{
    private const double DegToRad = Math.PI / 180.0;
    private const double RadToDeg = 180.0 / Math.PI;

    public static IReadOnlyList<ComputedTrajectoryPoint> ComputeMinimumCurvature(
        IEnumerable<TrajectoryStationRecord> stations,
        double verticalSectionAzimuthDeg = 0.0,
        TrajectoryTieIn? tieIn = null)
    {
        var ordered = stations
            .Where(s => double.IsFinite(s.MdM) && double.IsFinite(s.InclinationDeg) &&
                        (double.IsFinite(s.AzimuthTrueDeg) || Math.Abs(s.InclinationDeg) < 0.5))
            .OrderBy(s => s.MdM)
            .ThenBy(s => s.TimestampUtc)
            .ToList();

        var result = new List<ComputedTrajectoryPoint>(ordered.Count);
        if (ordered.Count == 0)
            return result;

        double tvd;
        double north;
        double east;
        double prevMd;
        double prevInc;
        double prevAz;

        double vsAzRad = NormalizeDeg(verticalSectionAzimuthDeg) * DegToRad;

        if (tieIn is not null)
        {
            tvd = tieIn.TvdM;
            north = tieIn.NorthM;
            east = tieIn.EastM;
            prevMd = Math.Max(0.0, tieIn.MdM);
            prevInc = Math.Clamp(tieIn.InclinationDeg, 0.0, 180.0) * DegToRad;
            prevAz = NormalizeDeg(tieIn.AzimuthTrueDeg) * DegToRad;
        }
        else
        {
            // Assume tie-in from surface (0,0,0) to first station if MD > 0
            tvd = 0.0;
            north = 0.0;
            east = 0.0;
            prevMd = 0.0;
            prevInc = 0.0;
            prevAz = NormalizeDeg(double.IsFinite(ordered[0].AzimuthTrueDeg) ? ordered[0].AzimuthTrueDeg : 0.0) * DegToRad;
        }

        foreach (var st in ordered)
        {
            double md = Math.Max(0.0, st.MdM);
            if (tieIn is not null && md < prevMd - 1e-6)
                continue;

            double inc = Math.Clamp(st.InclinationDeg, 0.0, 180.0) * DegToRad;
            double az = double.IsFinite(st.AzimuthTrueDeg)
                ? NormalizeDeg(st.AzimuthTrueDeg) * DegToRad
                : prevAz;

            double dMd = md - prevMd;
            double dls = 0.0;

            if (dMd > 1e-6)
            {
                double cosDl = Math.Cos(inc - prevInc)
                             - Math.Sin(prevInc) * Math.Sin(inc) * (1.0 - Math.Cos(az - prevAz));
                cosDl = Math.Clamp(cosDl, -1.0, 1.0);
                double dl = Math.Acos(cosDl);

                double rf = dl > 1e-7
                    ? (2.0 / dl) * Math.Tan(dl / 2.0)
                    : 1.0;

                double halfMdRf = 0.5 * dMd * rf;
                tvd += halfMdRf * (Math.Cos(prevInc) + Math.Cos(inc));
                north += halfMdRf * (Math.Sin(prevInc) * Math.Cos(prevAz) + Math.Sin(inc) * Math.Cos(az));
                east += halfMdRf * (Math.Sin(prevInc) * Math.Sin(prevAz) + Math.Sin(inc) * Math.Sin(az));

                dls = (dl * RadToDeg) * (30.0 / dMd);
            }

            double vs = north * Math.Cos(vsAzRad) + east * Math.Sin(vsAzRad);
            result.Add(new ComputedTrajectoryPoint(st, tvd, north, east, dls, vs));

            prevMd = md;
            prevInc = inc;
            prevAz = az;
        }

        return result;
    }

    public static double NormalizeDeg(double deg)
    {
        if (double.IsNaN(deg) || double.IsInfinity(deg))
            return 0.0;
        double r = deg % 360.0;
        return r < 0 ? r + 360.0 : r;
    }

    public static string Fmt(double value, int decimals = 2)
    {
        if (double.IsNaN(value) || double.IsInfinity(value))
            return string.Empty;
        return value.ToString($"F{decimals}", CultureInfo.InvariantCulture);
    }
}
