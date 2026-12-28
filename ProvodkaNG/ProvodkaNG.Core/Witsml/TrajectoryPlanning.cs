using System.Globalization;
using System.Text;

namespace ProvodkaNG.Core.Witsml;

/// <summary>
/// Single station along a planned (design) wellbore trajectory.
/// </summary>
public sealed record PlannedTrajectoryPoint(
    double MdM,
    double InclinationDeg,
    double AzimuthTrueDeg,
    double TvdM,
    double NorthM,
    double EastM,
    double VerticalSectionM,
    double DlsDegPer30m);

/// <summary>
/// Deviations of an actual or forecast point against a planned trajectory:
/// both at identical MD and to the closest 3D point on the planned polyline (ROADMAP §6).
/// </summary>
public sealed record PlanDeviationResult(
    bool HasSameMd,
    double PlanMdM,
    double DeltaIncDeg,
    double DeltaAzDeg,
    double DeltaTvdM,
    double DeltaNorthM,
    double DeltaEastM,
    double DeltaVsM,
    double DistanceSameMdM,
    bool HasClosestPoint,
    double ClosestPlanMdM,
    double ClosestDistance3DM,
    double UpDownM,
    double LeftRightM);

/// <summary>
/// Parses CSV/TXT planned trajectories (MD, Inc, Az and optional TVD, N, E)
/// and computes minimum-curvature coordinates plus same-MD and closest-3D deviations.
/// </summary>
public static class PlannedTrajectoryParser
{
    private const double DegToRad = Math.PI / 180.0;
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static IReadOnlyList<PlannedTrajectoryPoint> Parse(
        string text,
        double verticalSectionAzimuthDeg = 0.0,
        TrajectoryTieIn? tieIn = null)
    {
        if (string.IsNullOrWhiteSpace(text))
            return [];

        string[] lines = text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        var rawRows = new List<(double Md, double Inc, double Az, double? Tvd, double? N, double? E)>();

        int colMd = 0, colInc = 1, colAz = 2, colTvd = -1, colN = -1, colE = -1;
        bool headerMapped = false;

        foreach (string rawLine in lines)
        {
            string line = rawLine.Trim();
            if (string.IsNullOrEmpty(line) || line.StartsWith('#') || line.StartsWith("//", StringComparison.Ordinal))
                continue;

            string[] tokens = SplitTokens(line, out bool commaDecimalAllowed);
            if (tokens.Length < 3)
                continue;

            if (!headerMapped && !TryParseNum(tokens[0], commaDecimalAllowed, out _))
            {
                if (TryMapHeader(tokens, out int hMd, out int hInc, out int hAz, out int hTvd, out int hN, out int hE))
                {
                    colMd = hMd; colInc = hInc; colAz = hAz;
                    colTvd = hTvd; colN = hN; colE = hE;
                    headerMapped = true;
                }
                continue;
            }

            if (colMd >= tokens.Length || colInc >= tokens.Length || colAz >= tokens.Length)
                continue;

            if (!TryParseNum(tokens[colMd], commaDecimalAllowed, out double md) ||
                !TryParseNum(tokens[colInc], commaDecimalAllowed, out double inc) ||
                !TryParseNum(tokens[colAz], commaDecimalAllowed, out double az))
                continue;

            if (!double.IsFinite(md) || !double.IsFinite(inc) || !double.IsFinite(az) || md < 0.0)
                continue;

            double? tvd = null, n = null, e = null;
            int effTvd = headerMapped ? colTvd : (tokens.Length >= 6 ? 3 : -1);
            int effN = headerMapped ? colN : (tokens.Length >= 6 ? 4 : -1);
            int effE = headerMapped ? colE : (tokens.Length >= 6 ? 5 : -1);

            if (effTvd >= 0 && effTvd < tokens.Length && TryParseNum(tokens[effTvd], commaDecimalAllowed, out double tvdVal))
                tvd = tvdVal;
            if (effN >= 0 && effN < tokens.Length && TryParseNum(tokens[effN], commaDecimalAllowed, out double nVal))
                n = nVal;
            if (effE >= 0 && effE < tokens.Length && TryParseNum(tokens[effE], commaDecimalAllowed, out double eVal))
                e = eVal;

            rawRows.Add((md, Math.Clamp(inc, 0.0, 180.0), TrajectoryCalculator.NormalizeDeg(az), tvd, n, e));
        }

        if (rawRows.Count == 0)
            return [];

        rawRows.Sort((a, b) => a.Md.CompareTo(b.Md));

        bool hasExplicitCoords = rawRows.All(r => r.Tvd.HasValue && r.N.HasValue && r.E.HasValue);
        double vsAzRad = TrajectoryCalculator.NormalizeDeg(verticalSectionAzimuthDeg) * DegToRad;

        if (hasExplicitCoords)
        {
            var pts = new List<PlannedTrajectoryPoint>(rawRows.Count);
            for (int i = 0; i < rawRows.Count; i++)
            {
                var r = rawRows[i];
                double dls = 0.0;
                if (i > 0)
                {
                    var p = rawRows[i - 1];
                    double dMd = r.Md - p.Md;
                    if (dMd > 1e-6)
                    {
                        double i1 = p.Inc * DegToRad, i2 = r.Inc * DegToRad;
                        double a1 = p.Az * DegToRad, a2 = r.Az * DegToRad;
                        double cosDl = Math.Clamp(Math.Cos(i2 - i1) - Math.Sin(i1) * Math.Sin(i2) * (1.0 - Math.Cos(a2 - a1)), -1.0, 1.0);
                        dls = (Math.Acos(cosDl) * 180.0 / Math.PI) * (30.0 / dMd);
                    }
                }
                double vs = r.N!.Value * Math.Cos(vsAzRad) + r.E!.Value * Math.Sin(vsAzRad);
                pts.Add(new PlannedTrajectoryPoint(r.Md, r.Inc, r.Az, r.Tvd!.Value, r.N.Value, r.E.Value, vs, dls));
            }
            return pts;
        }

        // Compute missing TVD/North/East via Minimum Curvature.
        var syntheticStations = rawRows.Select(r => new TrajectoryStationRecord
        {
            MdM = r.Md,
            InclinationDeg = r.Inc,
            AzimuthTrueDeg = r.Az,
            IsApproved = true
        });
        var computed = TrajectoryCalculator.ComputeMinimumCurvature(syntheticStations, verticalSectionAzimuthDeg, tieIn);
        return computed
            .Select(c => new PlannedTrajectoryPoint(
                c.Station.MdM,
                c.Station.InclinationDeg,
                c.Station.AzimuthTrueDeg,
                c.TvdM,
                c.NorthM,
                c.EastM,
                c.VerticalSectionM,
                c.DoglegDegPer30M))
            .ToList();
    }

    public static string SerializeCsv(IReadOnlyList<PlannedTrajectoryPoint> points)
    {
        var sb = new StringBuilder(points.Count * 64 + 64);
        sb.AppendLine("MD,Inc,Az,TVD,North,East");
        foreach (var p in points)
        {
            sb.AppendFormat(Inv, "{0:F2},{1:F3},{2:F3},{3:F2},{4:F2},{5:F2}",
                p.MdM, p.InclinationDeg, p.AzimuthTrueDeg, p.TvdM, p.NorthM, p.EastM);
            sb.AppendLine();
        }
        return sb.ToString();
    }

    public static PlanDeviationResult? ComputeDeviation(
        IReadOnlyList<PlannedTrajectoryPoint> plan,
        double mdM,
        double incDeg,
        double azTrueDeg,
        double tvdM,
        double northM,
        double eastM,
        double verticalSectionAzimuthDeg)
    {
        if (plan is null || plan.Count == 0 || !double.IsFinite(mdM) ||
            !double.IsFinite(tvdM) || !double.IsFinite(northM) || !double.IsFinite(eastM))
            return null;

        // 1. Deviation at identical MD (linear interpolation along plan segment)
        bool hasSameMd = false;
        double planMd = mdM, dInc = double.NaN, dAz = double.NaN, dTvd = double.NaN, dN = double.NaN, dE = double.NaN, dVs = double.NaN, distSameMd = double.NaN;

        if (mdM >= plan[0].MdM - 1e-6 && mdM <= plan[^1].MdM + 1e-6)
        {
            int hi = 0;
            while (hi < plan.Count - 1 && plan[hi].MdM < mdM) hi++;
            int lo = Math.Max(0, hi - 1);
            var p0 = plan[lo];
            var p1 = plan[hi];
            double span = p1.MdM - p0.MdM;
            double t = span > 1e-6 ? Math.Clamp((mdM - p0.MdM) / span, 0.0, 1.0) : 0.0;

            double pInc = p0.InclinationDeg + t * (p1.InclinationDeg - p0.InclinationDeg);
            double pAz = TrajectoryCalculator.NormalizeDeg(p0.AzimuthTrueDeg + t * Wrap180(p1.AzimuthTrueDeg - p0.AzimuthTrueDeg));
            double pTvd = p0.TvdM + t * (p1.TvdM - p0.TvdM);
            double pN = p0.NorthM + t * (p1.NorthM - p0.NorthM);
            double pE = p0.EastM + t * (p1.EastM - p0.EastM);

            double vsRad = TrajectoryCalculator.NormalizeDeg(verticalSectionAzimuthDeg) * DegToRad;
            double actualVs = northM * Math.Cos(vsRad) + eastM * Math.Sin(vsRad);
            double planVs = pN * Math.Cos(vsRad) + pE * Math.Sin(vsRad);

            hasSameMd = true;
            dInc = double.IsFinite(incDeg) ? incDeg - pInc : double.NaN;
            dAz = double.IsFinite(azTrueDeg) ? Wrap180(azTrueDeg - pAz) : double.NaN;
            dTvd = tvdM - pTvd;
            dN = northM - pN;
            dE = eastM - pE;
            dVs = actualVs - planVs;
            distSameMd = Math.Sqrt(dTvd * dTvd + dN * dN + dE * dE);
        }

        // 2. Closest 3D point along the planned polyline
        double bestDistSq = double.PositiveInfinity;
        double bestMd = plan[0].MdM;
        double bestTvd = plan[0].TvdM, bestN = plan[0].NorthM, bestE = plan[0].EastM;
        double bestAzRad = plan[0].AzimuthTrueDeg * DegToRad;

        if (plan.Count == 1)
        {
            double dt = tvdM - plan[0].TvdM, dn = northM - plan[0].NorthM, de = eastM - plan[0].EastM;
            bestDistSq = dt * dt + dn * dn + de * de;
        }
        else
        {
            for (int i = 0; i < plan.Count - 1; i++)
            {
                var a = plan[i];
                var b = plan[i + 1];
                double vx = b.EastM - a.EastM;
                double vy = b.NorthM - a.NorthM;
                double vz = b.TvdM - a.TvdM;
                double lenSq = vx * vx + vy * vy + vz * vz;

                double wx = eastM - a.EastM;
                double wy = northM - a.NorthM;
                double wz = tvdM - a.TvdM;

                double s = lenSq > 1e-12 ? Math.Clamp((wx * vx + wy * vy + wz * vz) / lenSq, 0.0, 1.0) : 0.0;
                double cx = a.EastM + s * vx;
                double cy = a.NorthM + s * vy;
                double cz = a.TvdM + s * vz;

                double dx = eastM - cx, dy = northM - cy, dz = tvdM - cz;
                double d2 = dx * dx + dy * dy + dz * dz;
                if (d2 < bestDistSq)
                {
                    bestDistSq = d2;
                    bestMd = a.MdM + s * (b.MdM - a.MdM);
                    bestE = cx;
                    bestN = cy;
                    bestTvd = cz;
                    double segAz = TrajectoryCalculator.NormalizeDeg(a.AzimuthTrueDeg + s * Wrap180(b.AzimuthTrueDeg - a.AzimuthTrueDeg));
                    bestAzRad = segAz * DegToRad;
                }
            }
        }

        double closestDist = Math.Sqrt(bestDistSq);
        // UpDown > 0 means actual is ABOVE plan (smaller TVD); LeftRight > 0 means RIGHT of plan azimuth.
        double upDown = bestTvd - tvdM;
        double leftRight = (eastM - bestE) * Math.Cos(bestAzRad) - (northM - bestN) * Math.Sin(bestAzRad);

        return new PlanDeviationResult(
            hasSameMd,
            planMd,
            dInc,
            dAz,
            dTvd,
            dN,
            dE,
            dVs,
            distSameMd,
            true,
            bestMd,
            closestDist,
            upDown,
            leftRight);
    }

    private static double Wrap180(double deg)
    {
        double d = (deg + 180.0) % 360.0;
        if (d < 0.0) d += 360.0;
        return d - 180.0;
    }

    private static string[] SplitTokens(string line, out bool commaDecimalAllowed)
    {
        if (line.Contains(';'))
        {
            commaDecimalAllowed = true;
            return line.Split(';', StringSplitOptions.TrimEntries);
        }
        if (line.Contains('\t'))
        {
            commaDecimalAllowed = true;
            return line.Split('\t', StringSplitOptions.TrimEntries);
        }
        if (line.Contains(','))
        {
            commaDecimalAllowed = false;
            return line.Split(',', StringSplitOptions.TrimEntries);
        }
        commaDecimalAllowed = true;
        return line.Split([' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    private static bool TryParseNum(string token, bool commaDecimalAllowed, out double value)
    {
        string s = token.Trim().Trim('"');
        if (commaDecimalAllowed && s.Contains(',') && !s.Contains('.'))
            s = s.Replace(',', '.');
        return double.TryParse(s, NumberStyles.Float, Inv, out value);
    }

    private static bool TryMapHeader(
        string[] tokens,
        out int colMd,
        out int colInc,
        out int colAz,
        out int colTvd,
        out int colN,
        out int colE)
    {
        colMd = colInc = colAz = colTvd = colN = colE = -1;
        for (int i = 0; i < tokens.Length; i++)
        {
            string h = tokens[i].Trim().Trim('"').ToLowerInvariant();
            if (colMd < 0 && (h == "md" || h.StartsWith("md ") || h.StartsWith("md,") || h.StartsWith("md_") || h.Contains("глубин") || h.Contains("ствол")))
                colMd = i;
            else if (colInc < 0 && (h == "inc" || h == "incl" || h.StartsWith("inc") || h == "зу" || h.Contains("зенит") || h.Contains("угол")))
                colInc = i;
            else if (colAz < 0 && (h == "az" || h == "azi" || h.StartsWith("az") || h.StartsWith("аз")))
                colAz = i;
            else if (colTvd < 0 && (h == "tvd" || h.StartsWith("tvd") || h.Contains("вертик") || h.Contains("абс")))
                colTvd = i;
            else if (colN < 0 && (h == "n" || h == "ns" || h == "n/s" || h.StartsWith("north") || h.StartsWith("сев")))
                colN = i;
            else if (colE < 0 && (h == "e" || h == "ew" || h == "e/w" || h.StartsWith("east") || h.StartsWith("вост")))
                colE = i;
        }
        return colMd >= 0 && colInc >= 0 && colAz >= 0;
    }
}
