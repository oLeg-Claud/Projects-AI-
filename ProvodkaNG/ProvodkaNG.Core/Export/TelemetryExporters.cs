using ProvodkaNG.Core.Models;
using System.Globalization;
using System.Text;
using ProvodkaNG.Core.Witsml;

namespace ProvodkaNG.Core.Export;

/// <summary>
/// Options controlling scope (summary wellbore vs specific run) and encoding for legacy exports.
/// </summary>
public sealed class ExportOptions
{
    /// <summary>When set, exports only that specific run; otherwise exports the stitched wellbore summary.</summary>
    public int? RunNumber { get; set; }

    /// <summary>When true, includes unapproved stations in .stat/.in/.sur (default false — only approved).</summary>
    public bool IncludeUnapproved { get; set; } = false;
}

/// <summary>
/// Common contract for backward-compatible industry report exporters (.las, .stat, .in, .sur, _geotrack.txt).
/// </summary>
public interface IFileExporter
{
    string FormatKey { get; }
    string DisplayName { get; }
    string DefaultExtension { get; }

    string BuildContent(WellProjectWorkspace workspace, ExportOptions? options = null);

    void ExportToFile(WellProjectWorkspace workspace, string outputPath, ExportOptions? options = null);
}

public abstract class FileExporterBase : IFileExporter
{
    protected static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    protected const double NullValue = -9999.0;

    public abstract string FormatKey { get; }
    public abstract string DisplayName { get; }
    public abstract string DefaultExtension { get; }

    public abstract string BuildContent(WellProjectWorkspace workspace, ExportOptions? options = null);

    public void ExportToFile(WellProjectWorkspace workspace, string outputPath, ExportOptions? options = null)
    {
        if (string.IsNullOrWhiteSpace(outputPath))
            throw new ArgumentException("Output path must not be empty.", nameof(outputPath));

        string? dir = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        string content = BuildContent(workspace, options);
        string tmp = outputPath + ".tmp";
        File.WriteAllText(tmp, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        File.Move(tmp, outputPath, overwrite: true);
    }

    protected static IReadOnlyList<TrajectoryStationRecord> SelectStations(WellProjectWorkspace ws, ExportOptions? opt)
    {
        bool includeAll = opt?.IncludeUnapproved ?? false;
        IEnumerable<TrajectoryStationRecord> source;

        if (opt?.RunNumber is int runNo)
        {
            var run = ws.Runs.FirstOrDefault(r => r.BhaRun.RunNumber == runNo);
            source = run?.Stations ?? Enumerable.Empty<TrajectoryStationRecord>();
        }
        else if (ws.SummaryTrajectory.Count > 0 && !includeAll)
        {
            source = ws.SummaryTrajectory;
        }
        else
        {
            source = ws.Runs.OrderBy(r => r.BhaRun.RunNumber).SelectMany(r => r.Stations);
        }

        return (includeAll ? source : source.Where(s => s.IsApproved))
            .OrderBy(s => s.MdM)
            .ThenBy(s => s.TimestampUtc)
            .ToList();
    }

    protected static IReadOnlyList<DepthLogRecord> SelectDepthLogs(WellProjectWorkspace ws, ExportOptions? opt)
    {
        IEnumerable<DepthLogRecord> source;
        if (opt?.RunNumber is int runNo)
        {
            var run = ws.Runs.FirstOrDefault(r => r.BhaRun.RunNumber == runNo);
            source = run?.DepthLogs ?? Enumerable.Empty<DepthLogRecord>();
        }
        else if (ws.SummaryDepthLogs.Count > 0)
        {
            source = ws.SummaryDepthLogs;
        }
        else
        {
            source = ws.Runs.OrderBy(r => r.BhaRun.RunNumber).SelectMany(r => r.DepthLogs);
        }

        return source.OrderBy(r => r.MdM).ThenBy(r => r.TimestampUtc).ToList();
    }

    protected static SensorOffsets SelectOffsets(WellProjectWorkspace ws, ExportOptions? opt)
    {
        var run = opt?.RunNumber is int runNo
            ? ws.Runs.FirstOrDefault(r => r.BhaRun.RunNumber == runNo)
            : ws.GetActiveRun();
        return run?.BhaRun.Offsets ?? new SensorOffsets();
    }

    protected static string FmtNull(double value, int decimals = 3, int width = 10)
    {
        double v = double.IsFinite(value) ? value : NullValue;
        return v.ToString($"F{decimals}", Inv).PadLeft(width);
    }

    protected static string FmtNum(double value, int decimals = 2) =>
        (double.IsFinite(value) ? value : 0.0).ToString($"F{decimals}", Inv);
}

/// <summary>
/// LAS 2.0 exporter (.las) with ~V, ~W, ~C, ~P, ~A sections, NULL = -9999.000,
/// and legacy-compatible mnemonics (DEPTH.M, ZENIT_ZTS.grad, AZmag_ZTS.grad, AZist_ZTS.grad,
/// OTK_ZTS.grad, GK_ZTS.mcR/h, ZENIT_NDM.grad, etc.).
/// </summary>
public sealed class Las2Exporter : FileExporterBase
{
    public override string FormatKey => "las";
    public override string DisplayName => "LAS 2.0 (.las)";
    public override string DefaultExtension => ".las";

    public override string BuildContent(WellProjectWorkspace workspace, ExportOptions? options = null)
    {
        var rows = SelectDepthLogs(workspace, options);
        var offsets = SelectOffsets(workspace, options);

        double startMd = rows.Count > 0 ? rows[0].MdM : 0.0;
        double stopMd = rows.Count > 0 ? rows[^1].MdM : 0.0;
        double stepMd = 0.0;
        if (rows.Count >= 2)
        {
            double diff = Math.Round(rows[1].MdM - rows[0].MdM, 3);
            bool uniform = true;
            for (int i = 2; i < rows.Count; i++)
            {
                if (Math.Abs((rows[i].MdM - rows[i - 1].MdM) - diff) > 0.01)
                {
                    uniform = false;
                    break;
                }
            }
            stepMd = uniform ? diff : 0.0;
        }

        var sb = new StringBuilder(4096);
        sb.AppendLine("~Version Information");
        sb.AppendLine(" VERS.                  2.0 : CWLS LOG ASCII STANDARD - VERSION 2.0");
        sb.AppendLine(" WRAP.                   NO : ONE LINE PER DEPTH STEP");
        sb.AppendLine(" PROD.         PROVODKA NG : SOFTWARE PRODUCER");

        sb.AppendLine("~Well Information");
        sb.AppendLine($" STRT.M      {FmtNum(startMd, 3),14} : START DEPTH");
        sb.AppendLine($" STOP.M      {FmtNum(stopMd, 3),14} : STOP DEPTH");
        sb.AppendLine($" STEP.M      {FmtNum(stepMd, 3),14} : STEP");
        sb.AppendLine(" NULL.            -9999.000 : NULL VALUE");
        sb.AppendLine($" COMP. {workspace.Well.OperatorName,-20} : COMPANY");
        sb.AppendLine($" WELL. {workspace.Well.Name,-20} : WELL");
        sb.AppendLine($" FLD . {workspace.Well.Field,-20} : FIELD");
        sb.AppendLine($" LOC . {workspace.Well.Pad,-20} : PAD / LOCATION");
        sb.AppendLine($" UWI . {workspace.Wellbore.UidWellbore,-20} : UNIQUE WELLBORE ID");
        sb.AppendLine($" DATE. {DateTimeOffset.UtcNow:yyyy-MM-dd}           : LOG DATE (UTC)");

        sb.AppendLine("~Curve Information");
        sb.AppendLine(" DEPTH.M                    : 1  Measured Depth (ZTS)");
        sb.AppendLine(" ZENIT_ZTS.grad             : 2  Inclination ZTS");
        sb.AppendLine(" AZmag_ZTS.grad             : 3  Magnetic Azimuth ZTS");
        sb.AppendLine(" AZist_ZTS.grad             : 4  True Azimuth ZTS");
        sb.AppendLine(" OTK_ZTS.grad               : 5  Toolface ZTS");
        sb.AppendLine(" GK_ZTS.mcR/h               : 6  Gamma Ray ZTS");
        sb.AppendLine(" TEMP_ZTS.C                 : 7  Temperature ZTS");
        sb.AppendLine(" RPM_ZTS.rpm                : 8  Rotation Speed ZTS");
        sb.AppendLine(" VIBR_ZTS.unit              : 9  Vibration ZTS");
        sb.AppendLine(" ZENIT_NDM.grad             : 10 Inclination NDM");
        sb.AppendLine(" GK_UP_NDM.mcR/h            : 11 Upper Gamma Ray NDM");
        sb.AppendLine(" GK_DN_NDM.mcR/h            : 12 Lower Gamma Ray NDM");
        sb.AppendLine(" WOB_NDM.t                  : 13 Weight On Bit NDM");
        sb.AppendLine(" TRQ_NDM.kNm                : 14 Torque NDM");
        sb.AppendLine(" PRESS_NDM.MPa              : 15 Pressure NDM");

        sb.AppendLine("~Parameter Information");
        sb.AppendLine($" MKONEC_ZTS.M      {FmtNum(offsets.MkonecZtsM, 3),8} : Distance bit to ZTS inclinometer");
        sb.AppendLine($" MKONEC_GKZTS.M    {FmtNum(offsets.MkonecGkZtsM, 3),8} : Distance bit to ZTS gamma sensor");
        sb.AppendLine($" MKONEC_NDM.M      {FmtNum(offsets.MkonecNdmM, 3),8} : Distance bit to NDM module");
        sb.AppendLine($" MAG_DEC.grad      {FmtNum(workspace.Wellbore.RefDecDeg, 3),8} : Magnetic declination");
        sb.AppendLine($" MAG_HOP.nT        {FmtNum(workspace.Wellbore.RefHopNt, 1),8} : Reference geomagnetic field");
        sb.AppendLine($" MAG_DIP.grad      {FmtNum(workspace.Wellbore.RefDipDeg, 3),8} : Reference geomagnetic dip");

        sb.AppendLine("~A  DEPTH      ZENIT_ZTS  AZmag_ZTS  AZist_ZTS  OTK_ZTS    GK_ZTS     TEMP_ZTS   RPM_ZTS    VIBR_ZTS   ZENIT_NDM  GK_UP_NDM  GK_DN_NDM  WOB_NDM    TRQ_NDM    PRESS_NDM");
        foreach (var r in rows)
        {
            sb.Append(' ');
            sb.Append(FmtNull(r.MdM, 3, 10)).Append(' ');
            sb.Append(FmtNull(r.ZuZtsDeg, 3, 10)).Append(' ');
            sb.Append(FmtNull(r.AzMagZtsDeg, 3, 10)).Append(' ');
            sb.Append(FmtNull(r.AzTrueZtsDeg, 3, 10)).Append(' ');
            sb.Append(FmtNull(ToolfaceCorrection.Rounded(r.OtkZtsDeg, 3), 3, 10)).Append(' ');
            sb.Append(FmtNull(r.GkZts, 3, 10)).Append(' ');
            sb.Append(FmtNull(r.TempZtsC, 3, 10)).Append(' ');
            sb.Append(FmtNull(r.RpmZts, 3, 10)).Append(' ');
            sb.Append(FmtNull(r.VibrZts, 3, 10)).Append(' ');
            sb.Append(FmtNull(r.ZuNdmDeg, 3, 10)).Append(' ');
            sb.Append(FmtNull(r.GkUpNdm, 3, 10)).Append(' ');
            sb.Append(FmtNull(r.GkDnNdm, 3, 10)).Append(' ');
            sb.Append(FmtNull(r.WobNdm, 3, 10)).Append(' ');
            sb.Append(FmtNull(r.TorqueNdm, 3, 10)).Append(' ');
            sb.Append(FmtNull(r.PressNdm, 3, 10));
            sb.AppendLine();
        }

        return sb.ToString();
    }
}

/// <summary>
/// Legacy .stat table of approved static surveys with sensor-offset header and fixed columns:
/// MD, ZU_ZTS, ZU_NDM, AZ_RAW, AZ_MAG, AZ_IST, OTK_STAT, Gx, Gy, Gz, Hx, Hy, Hz, H_ref, G_ref, UTime.
/// </summary>
public sealed class StatExporter : FileExporterBase
{
    public override string FormatKey => "stat";
    public override string DisplayName => "Статика (.stat)";
    public override string DefaultExtension => ".stat";

    public override string BuildContent(WellProjectWorkspace workspace, ExportOptions? options = null)
    {
        var stations = SelectStations(workspace, options);
        var offsets = SelectOffsets(workspace, options);

        var sb = new StringBuilder(2048);
        sb.AppendLine($"# PROVODKA NG STAT REPORT");
        sb.AppendLine($"# Field={workspace.Well.Field}; Pad={workspace.Well.Pad}; Well={workspace.Well.Name}; Wellbore={workspace.Wellbore.Name}");
        sb.AppendLine($"# mkonec_zts={FmtNum(offsets.MkonecZtsM, 3)}; mkonec_gkzts={FmtNum(offsets.MkonecGkZtsM, 3)}; mkonec_ndm={FmtNum(offsets.MkonecNdmM, 3)}");
        sb.AppendLine($"# RefHopNt={FmtNum(workspace.Wellbore.RefHopNt, 1)}; RefDipDeg={FmtNum(workspace.Wellbore.RefDipDeg, 2)}; RefDecDeg={FmtNum(workspace.Wellbore.RefDecDeg, 2)}; RefG={FmtNum(workspace.Wellbore.RefGravityG, 4)}");
        sb.AppendLine("MD\tZU_ZTS\tZU_NDM\tAZ_RAW\tAZ_MAG\tAZ_IST\tOTK_STAT\tGx\tGy\tGz\tHx\tHy\tHz\tH_ref\tG_ref\tUTime");

        foreach (var s in stations)
        {
            string zuNdm = double.IsFinite(s.ZuNdmDeg) ? FmtNum(s.ZuNdmDeg, 2) : "-9999.000";
            long utime = s.TimestampUtc.ToUnixTimeSeconds();
            sb.AppendLine(string.Join('\t',
                FmtNum(s.MdM, 2),
                FmtNum(s.InclinationDeg, 2),
                zuNdm,
                FmtNum(s.AzimuthRawDeg, 2),
                FmtNum(s.AzimuthMagDeg, 2),
                FmtNum(s.AzimuthTrueDeg, 2),
                FmtNull(ToolfaceCorrection.Rounded(s.OtkStaticDeg, 2), 2, 0),
                FmtNum(s.Gx, 4),
                FmtNum(s.Gy, 4),
                FmtNum(s.Gz, 4),
                FmtNum(s.Hx, 1),
                FmtNum(s.Hy, 1),
                FmtNum(s.Hz, 1),
                FmtNum(s.RefHopNt, 1),
                FmtNum(s.RefGravityG, 4),
                utime.ToString(Inv)));
        }

        return sb.ToString();
    }
}

public enum InExportRevision
{
    Rev4 = 4,
    Rev5 = 5
}

/// <summary>
/// Baker / Abacus .in inclinometry exporter supporting rev4 and rev5 formats.
/// </summary>
public sealed class BakerAbacusInExporter : FileExporterBase
{
    private readonly InExportRevision _revision;

    public BakerAbacusInExporter(InExportRevision revision = InExportRevision.Rev5)
    {
        _revision = revision;
    }

    public override string FormatKey => _revision == InExportRevision.Rev4 ? "in_rev4" : "in_rev5";
    public override string DisplayName => _revision == InExportRevision.Rev4 ? "Baker/Abacus rev4 (.in)" : "Baker/Abacus rev5 (.in)";
    public override string DefaultExtension => ".in";

    public override string BuildContent(WellProjectWorkspace workspace, ExportOptions? options = null)
    {
        var stations = SelectStations(workspace, options);
        var points = TrajectoryCalculator.ComputeMinimumCurvature(stations, workspace.Wellbore.RefAzOpDeg);

        var sb = new StringBuilder(2048);
        sb.AppendLine($"! BAKER/ABACUS SURVEY FILE (REV{(int)_revision})");
        sb.AppendLine($"FIELD      : {workspace.Well.Field}");
        sb.AppendLine($"PAD        : {workspace.Well.Pad}");
        sb.AppendLine($"WELL       : {workspace.Well.Name}");
        sb.AppendLine($"WELLBORE   : {workspace.Wellbore.Name}");
        sb.AppendLine($"DECLINATION: {FmtNum(workspace.Wellbore.RefDecDeg, 3)} deg");
        sb.AppendLine($"CONVERGENCE: {FmtNum(workspace.Wellbore.MeridianConvergenceDeg, 3)} deg");
        sb.AppendLine($"VS_AZIMUTH : {FmtNum(workspace.Wellbore.RefAzOpDeg, 2)} deg");

        if (_revision == InExportRevision.Rev4)
        {
            sb.AppendLine("   MD(m)   INC(deg)  AZI(deg)    TVD(m)     N/S(m)     E/W(m)  DLS(d/30m)");
            foreach (var p in points)
            {
                sb.AppendLine(
                    $"{FmtNum(p.Station.MdM, 2),8} {FmtNum(p.Station.InclinationDeg, 2),10} {FmtNum(p.Station.AzimuthTrueDeg, 2),9} " +
                    $"{FmtNum(p.TvdM, 2),9} {FmtNum(p.NorthM, 2),10} {FmtNum(p.EastM, 2),10} {FmtNum(p.DoglegDegPer30M, 2),11}");
            }
        }
        else
        {
            sb.AppendLine("   MD(m)   INC(deg)  AZI(deg)    TVD(m)     N/S(m)     E/W(m)     VS(m)  DLS(d/30m)   Gtot(g)   Htot(nT)  Dip(deg) Run");
            foreach (var p in points)
            {
                sb.AppendLine(
                    $"{FmtNum(p.Station.MdM, 2),8} {FmtNum(p.Station.InclinationDeg, 2),10} {FmtNum(p.Station.AzimuthTrueDeg, 2),9} " +
                    $"{FmtNum(p.TvdM, 2),9} {FmtNum(p.NorthM, 2),10} {FmtNum(p.EastM, 2),10} {FmtNum(p.VerticalSectionM, 2),9} " +
                    $"{FmtNum(p.DoglegDegPer30M, 2),11} {FmtNum(p.Station.GTotal, 4),9} {FmtNum(p.Station.HTotal, 1),10} " +
                    $"{FmtNum(p.Station.DipCalcDeg, 2),9} {p.Station.RunNumber,3}");
            }
        }

        return sb.ToString();
    }
}

/// <summary>
/// SUCOP (.sur) trajectory table exporter.
/// </summary>
public sealed class SucopSurExporter : FileExporterBase
{
    public override string FormatKey => "sur";
    public override string DisplayName => "SUCOP (.sur)";
    public override string DefaultExtension => ".sur";

    public override string BuildContent(WellProjectWorkspace workspace, ExportOptions? options = null)
    {
        var stations = SelectStations(workspace, options);
        var points = TrajectoryCalculator.ComputeMinimumCurvature(stations, workspace.Wellbore.RefAzOpDeg);

        var sb = new StringBuilder(2048);
        sb.AppendLine($"SUCOP SURVEY EXPORT");
        sb.AppendLine($"WELL={workspace.Well.Name}; WELLBORE={workspace.Wellbore.Name}; FIELD={workspace.Well.Field}; PAD={workspace.Well.Pad}");
        sb.AppendLine("MD\tINC\tAZI\tTVD\tNORTH\tEAST\tDLS");

        foreach (var p in points)
        {
            sb.AppendLine(string.Join('\t',
                FmtNum(p.Station.MdM, 2),
                FmtNum(p.Station.InclinationDeg, 2),
                FmtNum(p.Station.AzimuthTrueDeg, 2),
                FmtNum(p.TvdM, 2),
                FmtNum(p.NorthM, 2),
                FmtNum(p.EastM, 2),
                FmtNum(p.DoglegDegPer30M, 2)));
        }

        return sb.ToString();
    }
}

/// <summary>
/// GeoTrack (_geotrack.txt) exchange file exporter matching legacy «ПРОВОДКА» column ordering.
/// </summary>
public sealed class GeoTrackExporter : FileExporterBase
{
    public override string FormatKey => "geotrack";
    public override string DisplayName => "GeoTrack (_geotrack.txt)";
    public override string DefaultExtension => "_geotrack.txt";

    public override string BuildContent(WellProjectWorkspace workspace, ExportOptions? options = null)
    {
        var stations = SelectStations(workspace, options);
        var points = TrajectoryCalculator.ComputeMinimumCurvature(stations, workspace.Wellbore.RefAzOpDeg);
        var depthLogs = SelectDepthLogs(workspace, options);

        var sb = new StringBuilder(2048);
        sb.AppendLine($"GEOTRACK\t{workspace.Well.Field}\t{workspace.Well.Pad}\t{workspace.Well.Name}\t{workspace.Wellbore.Name}");
        sb.AppendLine("MD\tBIT_MD\tINC\tAZI_TRUE\tAZI_MAG\tTVD\tN\tE\tDLS\tGK_ZTS\tTEMP_ZTS\tRUN\tUTC_TIME");

        foreach (var p in points)
        {
            var nearestLog = depthLogs
                .OrderBy(l => Math.Abs(l.MdM - p.Station.MdM))
                .FirstOrDefault(l => Math.Abs(l.MdM - p.Station.MdM) <= 2.0);

            string gk = nearestLog is not null && double.IsFinite(nearestLog.GkZts) ? FmtNum(nearestLog.GkZts, 2) : "-9999.000";
            string temp = nearestLog is not null && double.IsFinite(nearestLog.TempZtsC) ? FmtNum(nearestLog.TempZtsC, 1) : "-9999.000";

            sb.AppendLine(string.Join('\t',
                FmtNum(p.Station.MdM, 2),
                FmtNum(p.Station.BitMdM, 2),
                FmtNum(p.Station.InclinationDeg, 2),
                FmtNum(p.Station.AzimuthTrueDeg, 2),
                FmtNum(p.Station.AzimuthMagDeg, 2),
                FmtNum(p.TvdM, 2),
                FmtNum(p.NorthM, 2),
                FmtNum(p.EastM, 2),
                FmtNum(p.DoglegDegPer30M, 2),
                gk,
                temp,
                p.Station.RunNumber.ToString(Inv),
                p.Station.TimestampUtc.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss", Inv)));
        }

        return sb.ToString();
    }
}

public static class TelemetryExporterRegistry
{
    public static IReadOnlyList<IFileExporter> All { get; } =
    [
        new Las2Exporter(),
        new StatExporter(),
        new BakerAbacusInExporter(InExportRevision.Rev4),
        new BakerAbacusInExporter(InExportRevision.Rev5),
        new SucopSurExporter(),
        new GeoTrackExporter()
    ];

    public static IFileExporter? FindByKey(string? formatKey) =>
        All.FirstOrDefault(e => string.Equals(e.FormatKey, formatKey, StringComparison.OrdinalIgnoreCase));
}
