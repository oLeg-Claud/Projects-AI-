namespace ProvodkaNG.Core.Witsml;

public enum BitForecastModelMode
{
    Auto = 0,
    HoldDirection = 1,
    HoldCurvature = 2
}

public enum BitForecastStatus
{
    Valid = 0,
    InterpolatedOnSurvey = 1,
    DisabledOffBottom = 2,
    Unavailable = 3
}

public sealed record BitForecastPathPoint(
    double MdM,
    double InclinationDeg,
    double AzimuthTrueDeg,
    double TvdM,
    double NorthM,
    double EastM,
    double VerticalSectionM);

/// <summary>
/// Isolated bit direction &amp; position forecast (ROADMAP §7).
/// NEVER included in confirmed stations or WITSML survey exports.
/// </summary>
public sealed record BitForecastResult(
    BitForecastStatus Status,
    BitForecastModelMode RequestedModel,
    BitForecastModelMode AppliedModel,
    string Reason,
    double RefStationMdM,
    double RefStationIncDeg,
    double RefStationAzDeg,
    DateTimeOffset? RefStationTimestampUtc,
    double BitMdM,
    double ForecastLengthM,
    double InclinationDeg,
    double AzimuthTrueDeg,
    double TvdM,
    double NorthM,
    double EastM,
    double VerticalSectionM,
    double PredictedDlsDegPer30m,
    double IncUncertaintyDeg,
    double AzUncertaintyDeg,
    double PositionUncertaintyM,
    bool UncertaintyCalibrated,
    IReadOnlyList<BitForecastPathPoint> PathPoints,
    PlanDeviationResult? PlanDeviation)
{
    public bool IsForecastActive => Status == BitForecastStatus.Valid;
    public bool HasPosition => Status is BitForecastStatus.Valid or BitForecastStatus.InterpolatedOnSurvey;
}

/// <summary>
/// 3D direction-vector bit forecast calculator supporting Hold Direction,
/// Hold Curvature (Rodrigues rotation around estimated curvature axis), and Auto fallback,
/// with automatic tripping-out guard (interpolates along surveyed wellbore when above last station).
/// </summary>
public static class BitForecastCalculator
{
    private const double DegToRad = Math.PI / 180.0;
    private const double RadToDeg = 180.0 / Math.PI;
    private const double MinCurvatureIntervalM = 4.0;
    private const double MaxCurvatureExtrapolationDlsDegPer30m = 15.0;

    public static BitForecastResult Compute(
        IReadOnlyList<ComputedTrajectoryPoint> computedStations,
        double currentBitMdM,
        BitForecastModelMode requestedModel = BitForecastModelMode.Auto,
        double verticalSectionAzimuthDeg = 0.0,
        double maxForecastLengthM = 60.0,
        IReadOnlyList<PlannedTrajectoryPoint>? plannedTrajectory = null)
    {
        if (computedStations is null || computedStations.Count == 0)
            return Unavailable(requestedModel, currentBitMdM, "Нет подтверждённых станций инклинометрии.");

        var approved = computedStations
            .Where(p => p.Station.IsApproved &&
                        double.IsFinite(p.Station.MdM) &&
                        double.IsFinite(p.Station.InclinationDeg) &&
                        (double.IsFinite(p.Station.AzimuthTrueDeg) || p.Station.InclinationDeg < 0.5))
            .OrderBy(p => p.Station.MdM)
            .ThenBy(p => p.Station.TimestampUtc)
            .ToList();

        if (approved.Count == 0)
            return Unavailable(requestedModel, currentBitMdM, "Нет подтверждённых станций с валидными углами.");

        if (!double.IsFinite(currentBitMdM) || currentBitMdM <= 0.0)
            return Unavailable(requestedModel, currentBitMdM, "Текущая глубина долота (MD) не задана.");

        var first = approved[0];
        var last = approved[^1];
        double vsRad = TrajectoryCalculator.NormalizeDeg(verticalSectionAzimuthDeg) * DegToRad;

        // ROADMAP §7.4: Disable forward projection when tripping out above the last reference station.
        if (currentBitMdM < last.Station.MdM - 0.05)
        {
            if (currentBitMdM < first.Station.MdM - 0.05)
            {
                return new BitForecastResult(
                    BitForecastStatus.DisabledOffBottom,
                    requestedModel,
                    BitForecastModelMode.HoldDirection,
                    $"Долото ({currentBitMdM:F1} м) поднято выше первой станции ({first.Station.MdM:F1} м) — прогноз отключён.",
                    last.Station.MdM, last.Station.InclinationDeg, last.Station.AzimuthTrueDeg, last.Station.TimestampUtc,
                    currentBitMdM, 0.0, double.NaN, double.NaN, double.NaN, double.NaN, double.NaN, double.NaN,
                    0.0, double.NaN, double.NaN, double.NaN, false, [], null);
            }

            var interp = InterpolateAlongSurvey(approved, currentBitMdM, vsRad);
            var interpDev = plannedTrajectory is { Count: > 0 }
                ? PlannedTrajectoryParser.ComputeDeviation(
                    plannedTrajectory, interp.MdM, interp.InclinationDeg, interp.AzimuthTrueDeg,
                    interp.TvdM, interp.NorthM, interp.EastM, verticalSectionAzimuthDeg)
                : null;

            return new BitForecastResult(
                BitForecastStatus.InterpolatedOnSurvey,
                requestedModel,
                BitForecastModelMode.HoldDirection,
                $"Подъём выше опорной станции ({last.Station.MdM:F1} м): показана интерполяция по пройденному стволу.",
                last.Station.MdM, last.Station.InclinationDeg, last.Station.AzimuthTrueDeg, last.Station.TimestampUtc,
                currentBitMdM, 0.0,
                interp.InclinationDeg, interp.AzimuthTrueDeg,
                interp.TvdM, interp.NorthM, interp.EastM, interp.VerticalSectionM,
                0.0, 0.15, 1.0, 0.1, false, [interp], interpDev);
        }

        double forecastLen = Math.Max(0.0, currentBitMdM - last.Station.MdM);
        if (forecastLen > maxForecastLengthM)
        {
            return Unavailable(
                requestedModel,
                currentBitMdM,
                $"Длина прогноза ({forecastLen:F1} м) превышает допустимый предел {maxForecastLengthM:F0} м — нужен свежий замер.",
                last);
        }

        // Determine whether curvature continuation is geometrically justified.
        bool canUseCurvature = TryEstimateCurvatureAxis(
            approved,
            out Vec3 omegaAxis,
            out double omegaRateRadPerM,
            out double estDlsDegPer30m,
            out string curvatureFallbackReason);

        BitForecastModelMode appliedModel;
        string reason;
        if (requestedModel == BitForecastModelMode.HoldDirection)
        {
            appliedModel = BitForecastModelMode.HoldDirection;
            reason = "Выбрано продолжение последнего направления.";
            omegaRateRadPerM = 0.0;
            estDlsDegPer30m = 0.0;
        }
        else if (requestedModel == BitForecastModelMode.HoldCurvature)
        {
            if (canUseCurvature)
            {
                appliedModel = BitForecastModelMode.HoldCurvature;
                reason = $"Продолжение кривизны ({estDlsDegPer30m:F2}°/30м по последним станциям).";
            }
            else
            {
                appliedModel = BitForecastModelMode.HoldDirection;
                reason = $"Откат к направлению: {curvatureFallbackReason}";
                omegaRateRadPerM = 0.0;
                estDlsDegPer30m = 0.0;
            }
        }
        else // Auto
        {
            if (canUseCurvature)
            {
                appliedModel = BitForecastModelMode.HoldCurvature;
                reason = $"Авто: устойчивая кривизна ({estDlsDegPer30m:F2}°/30м).";
            }
            else
            {
                appliedModel = BitForecastModelMode.HoldDirection;
                reason = $"Авто (направление): {curvatureFallbackReason}";
                omegaRateRadPerM = 0.0;
                estDlsDegPer30m = 0.0;
            }
        }

        // Integrate forward along 3D unit direction vector in small steps (<= 1.0 m)
        Vec3 uPrev = DirVec(last.Station.InclinationDeg, last.Station.AzimuthTrueDeg);
        double tvd = last.TvdM;
        double north = last.NorthM;
        double east = last.EastM;
        double md = last.Station.MdM;

        int steps = forecastLen > 1e-6 ? Math.Max(1, (int)Math.Ceiling(forecastLen / 1.0)) : 0;
        double stepMd = steps > 0 ? forecastLen / steps : 0.0;

        var path = new List<BitForecastPathPoint>(steps + 1)
        {
            new(md, last.Station.InclinationDeg, TrajectoryCalculator.NormalizeDeg(last.Station.AzimuthTrueDeg),
                tvd, north, east, north * Math.Cos(vsRad) + east * Math.Sin(vsRad))
        };

        for (int s = 1; s <= steps; s++)
        {
            double dTheta = omegaRateRadPerM * stepMd;
            Vec3 uNext = appliedModel == BitForecastModelMode.HoldCurvature && Math.Abs(dTheta) > 1e-12
                ? RotateRodrigues(uPrev, omegaAxis, dTheta)
                : uPrev;

            double dl = Math.Acos(Math.Clamp(Vec3.Dot(uPrev, uNext), -1.0, 1.0));
            double rf = dl > 1e-7 ? (2.0 / dl) * Math.Tan(dl / 2.0) : 1.0;
            double halfRf = 0.5 * stepMd * rf;

            north += halfRf * (uPrev.N + uNext.N);
            east += halfRf * (uPrev.E + uNext.E);
            tvd += halfRf * (uPrev.D + uNext.D);
            md = last.Station.MdM + s * stepMd;

            (double incDeg, double azDeg) = VecToAngles(uNext, last.Station.AzimuthTrueDeg);
            double vs = north * Math.Cos(vsRad) + east * Math.Sin(vsRad);
            path.Add(new BitForecastPathPoint(md, incDeg, azDeg, tvd, north, east, vs));

            uPrev = uNext;
        }

        var tip = path[^1];
        // Pre-trial engineering uncertainty estimates (explicitly marked uncalibrated)
        double incUncert = Math.Sqrt(0.15 * 0.15 + Math.Pow(forecastLen * 0.035, 2));
        double azUncert = Math.Sqrt(1.0 * 1.0 + Math.Pow(forecastLen * 0.09, 2));
        double posUncert = Math.Sqrt(0.10 * 0.10 + Math.Pow(forecastLen * Math.Sin(Math.Max(incUncert, azUncert) * DegToRad), 2));

        var planDev = plannedTrajectory is { Count: > 0 }
            ? PlannedTrajectoryParser.ComputeDeviation(
                plannedTrajectory, tip.MdM, tip.InclinationDeg, tip.AzimuthTrueDeg,
                tip.TvdM, tip.NorthM, tip.EastM, verticalSectionAzimuthDeg)
            : null;

        return new BitForecastResult(
            BitForecastStatus.Valid,
            requestedModel,
            appliedModel,
            reason,
            last.Station.MdM,
            last.Station.InclinationDeg,
            TrajectoryCalculator.NormalizeDeg(last.Station.AzimuthTrueDeg),
            last.Station.TimestampUtc,
            currentBitMdM,
            forecastLen,
            tip.InclinationDeg,
            tip.AzimuthTrueDeg,
            tip.TvdM,
            tip.NorthM,
            tip.EastM,
            tip.VerticalSectionM,
            estDlsDegPer30m,
            incUncert,
            azUncert,
            posUncert,
            UncertaintyCalibrated: false,
            path,
            planDev);
    }

    private static bool TryEstimateCurvatureAxis(
        IReadOnlyList<ComputedTrajectoryPoint> approved,
        out Vec3 axis,
        out double rateRadPerM,
        out double dlsDegPer30m,
        out string fallbackReason)
    {
        axis = default;
        rateRadPerM = 0.0;
        dlsDegPer30m = 0.0;
        fallbackReason = string.Empty;

        if (approved.Count < 2)
        {
            fallbackReason = "менее 2 подтверждённых станций.";
            return false;
        }

        var p2 = approved[^1];
        var p1 = approved[^2];
        double dMd = p2.Station.MdM - p1.Station.MdM;
        if (dMd < MinCurvatureIntervalM)
        {
            fallbackReason = $"короткий последний интервал ({dMd:F1} м < {MinCurvatureIntervalM:F0} м).";
            return false;
        }

        if (p2.Station.InclinationDeg < 3.0)
        {
            fallbackReason = "около вертикали (ЗУ < 3°).";
            return false;
        }

        Vec3 u1 = DirVec(p1.Station.InclinationDeg, p1.Station.AzimuthTrueDeg);
        Vec3 u2 = DirVec(p2.Station.InclinationDeg, p2.Station.AzimuthTrueDeg);
        double dl = Math.Acos(Math.Clamp(Vec3.Dot(u1, u2), -1.0, 1.0));
        double dls = (dl * RadToDeg) * (30.0 / dMd);

        if (dl < 1e-5 || dls < 0.05)
        {
            fallbackReason = "прямолинейный участок (кривизна близка к нулю).";
            return false;
        }

        if (dls > MaxCurvatureExtrapolationDlsDegPer30m)
        {
            fallbackReason = $"резкий излом ({dls:F1}°/30м > {MaxCurvatureExtrapolationDlsDegPer30m:F0}°/30м).";
            return false;
        }

        Vec3 cross = Vec3.Cross(u1, u2);
        double norm = cross.Length;
        if (norm < 1e-9)
        {
            fallbackReason = "вырожденная ось кривизны.";
            return false;
        }
        axis = cross / norm;

        // If 3+ stations exist, check consistency with the previous interval to reject sudden dogleg reversals.
        if (approved.Count >= 3)
        {
            var p0 = approved[^3];
            double prevMd = p1.Station.MdM - p0.Station.MdM;
            if (prevMd >= MinCurvatureIntervalM)
            {
                Vec3 u0 = DirVec(p0.Station.InclinationDeg, p0.Station.AzimuthTrueDeg);
                Vec3 prevCross = Vec3.Cross(u0, u1);
                double prevDl = Math.Acos(Math.Clamp(Vec3.Dot(u0, u1), -1.0, 1.0));
                double prevDls = (prevDl * RadToDeg) * (30.0 / prevMd);
                if (prevCross.Length > 1e-9 && prevDls >= 0.15)
                {
                    Vec3 prevAxis = prevCross / prevCross.Length;
                    double alignment = Vec3.Dot(axis, prevAxis);
                    if (alignment < 0.35) // > ~70 deg turn of curvature plane (e.g. slide -> rotary or reverse)
                    {
                        fallbackReason = "смена направления искривления между последними интервалами.";
                        return false;
                    }
                }
            }
        }

        rateRadPerM = dl / dMd;
        dlsDegPer30m = dls;
        return true;
    }

    private static BitForecastPathPoint InterpolateAlongSurvey(
        IReadOnlyList<ComputedTrajectoryPoint> approved,
        double targetMd,
        double vsRad)
    {
        int hi = 0;
        while (hi < approved.Count - 1 && approved[hi].Station.MdM < targetMd) hi++;
        int lo = Math.Max(0, hi - 1);
        var p0 = approved[lo];
        var p1 = approved[hi];
        double span = p1.Station.MdM - p0.Station.MdM;
        double t = span > 1e-6 ? Math.Clamp((targetMd - p0.Station.MdM) / span, 0.0, 1.0) : 0.0;

        Vec3 u0 = DirVec(p0.Station.InclinationDeg, p0.Station.AzimuthTrueDeg);
        Vec3 u1 = DirVec(p1.Station.InclinationDeg, p1.Station.AzimuthTrueDeg);
        double dl = Math.Acos(Math.Clamp(Vec3.Dot(u0, u1), -1.0, 1.0));
        Vec3 uMid;
        if (dl > 1e-6)
        {
            double s0 = Math.Sin((1.0 - t) * dl) / Math.Sin(dl);
            double s1 = Math.Sin(t * dl) / Math.Sin(dl);
            uMid = (u0 * s0 + u1 * s1).Normalized();
        }
        else
        {
            uMid = (u0 * (1.0 - t) + u1 * t).Normalized();
        }

        double dMd = targetMd - p0.Station.MdM;
        double dlPart = Math.Acos(Math.Clamp(Vec3.Dot(u0, uMid), -1.0, 1.0));
        double rf = dlPart > 1e-7 ? (2.0 / dlPart) * Math.Tan(dlPart / 2.0) : 1.0;
        double halfRf = 0.5 * dMd * rf;

        double north = p0.NorthM + halfRf * (u0.N + uMid.N);
        double east = p0.EastM + halfRf * (u0.E + uMid.E);
        double tvd = p0.TvdM + halfRf * (u0.D + uMid.D);
        (double incDeg, double azDeg) = VecToAngles(uMid, p0.Station.AzimuthTrueDeg);
        double vs = north * Math.Cos(vsRad) + east * Math.Sin(vsRad);
        return new BitForecastPathPoint(targetMd, incDeg, azDeg, tvd, north, east, vs);
    }

    private static BitForecastResult Unavailable(
        BitForecastModelMode requestedModel,
        double bitMdM,
        string reason,
        ComputedTrajectoryPoint? refStation = null) =>
        new(
            BitForecastStatus.Unavailable,
            requestedModel,
            BitForecastModelMode.HoldDirection,
            reason,
            refStation?.Station.MdM ?? double.NaN,
            refStation?.Station.InclinationDeg ?? double.NaN,
            refStation is not null ? TrajectoryCalculator.NormalizeDeg(refStation.Station.AzimuthTrueDeg) : double.NaN,
            refStation?.Station.TimestampUtc,
            bitMdM,
            double.NaN,
            double.NaN,
            double.NaN,
            double.NaN,
            double.NaN,
            double.NaN,
            double.NaN,
            0.0,
            double.NaN,
            double.NaN,
            double.NaN,
            false,
            [],
            null);

    private readonly record struct Vec3(double N, double E, double D)
    {
        public double Length => Math.Sqrt(N * N + E * E + D * D);
        public Vec3 Normalized()
        {
            double l = Length;
            return l > 1e-12 ? new(N / l, E / l, D / l) : new(0, 0, 1);
        }
        public static double Dot(Vec3 a, Vec3 b) => a.N * b.N + a.E * b.E + a.D * b.D;
        public static Vec3 Cross(Vec3 a, Vec3 b) => new(
            a.E * b.D - a.D * b.E,
            a.D * b.N - a.N * b.D,
            a.N * b.E - a.E * b.N);
        public static Vec3 operator +(Vec3 a, Vec3 b) => new(a.N + b.N, a.E + b.E, a.D + b.D);
        public static Vec3 operator *(Vec3 a, double s) => new(a.N * s, a.E * s, a.D * s);
        public static Vec3 operator /(Vec3 a, double s) => new(a.N / s, a.E / s, a.D / s);
    }

    private static Vec3 DirVec(double incDeg, double azDeg)
    {
        double i = Math.Clamp(incDeg, 0.0, 180.0) * DegToRad;
        double a = TrajectoryCalculator.NormalizeDeg(double.IsFinite(azDeg) ? azDeg : 0.0) * DegToRad;
        return new(Math.Sin(i) * Math.Cos(a), Math.Sin(i) * Math.Sin(a), Math.Cos(i));
    }

    private static Vec3 RotateRodrigues(Vec3 v, Vec3 k, double theta)
    {
        double c = Math.Cos(theta);
        double s = Math.Sin(theta);
        double kv = Vec3.Dot(k, v);
        Vec3 kxV = Vec3.Cross(k, v);
        return (v * c + kxV * s + k * (kv * (1.0 - c))).Normalized();
    }

    private static (double IncDeg, double AzDeg) VecToAngles(Vec3 u, double fallbackAzDeg)
    {
        Vec3 n = u.Normalized();
        double inc = Math.Acos(Math.Clamp(n.D, -1.0, 1.0)) * RadToDeg;
        double horiz = Math.Sqrt(n.N * n.N + n.E * n.E);
        double az = horiz > 1e-6
            ? TrajectoryCalculator.NormalizeDeg(Math.Atan2(n.E, n.N) * RadToDeg)
            : TrajectoryCalculator.NormalizeDeg(double.IsFinite(fallbackAzDeg) ? fallbackAzDeg : 0.0);
        return (inc, az);
    }
}
