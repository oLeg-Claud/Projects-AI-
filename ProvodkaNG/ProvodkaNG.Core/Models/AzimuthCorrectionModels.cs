using System.Globalization;
using ProvodkaNG.Core.Native;

namespace ProvodkaNG.Core.Models;

/// <summary>
/// Managed configuration for magnetic azimuth correction &amp; reliability (AZIMUTH_CORRECTION_SPEC v1.1).
/// Keeps numerical rounding tolerances explicitly separate from experimental physical thresholds.
/// </summary>
public sealed class AzimuthCorrectionConfig
{
    public uint StructVersion { get; set; } = DspConstants.AzimuthAbiVersion;
    public DspAzimuthMethodMode MethodMode { get; set; } = DspAzimuthMethodMode.Auto;
    public bool RequireStaticMode { get; set; }
    public bool RequireConfirmedWellParams { get; set; }
    public bool WellParamsConfirmed { get; set; }
    public int GridConvergenceSign { get; set; } = -1; // -1: Grid = True - Convergence (WITSML default)
    public bool UncertaintyCalibrated { get; set; }    // false until experimental validation (§4, §7)
    public int MinRelPct { get; set; } = 55;

    public double RefHopNt { get; set; } = 46500.0;
    public double RefDipDeg { get; set; } = 71.0;
    public double RefDecDeg { get; set; } = 0.0;
    public double MeridianConvergenceDeg { get; set; } = 0.0;
    public double RefGTotal { get; set; } = 1.0;

    public bool OperatorRefValid { get; set; }
    public DspAzimuthRefFrame OperatorRefFrame { get; set; } = DspAzimuthRefFrame.True;
    public double OperatorRefAzDeg { get; set; } = 0.0;
    public double OperatorRefUncertaintyDeg { get; set; } = 5.0;
    public double OperatorRefMdM { get; set; } = double.NaN;
    public long OperatorRefTimeUs { get; set; } = 0;

    public double SigmaHNt { get; set; } = 60.0;
    public double SigmaZuDeg { get; set; } = 0.10;
    public double SigmaOtkDeg { get; set; } = 0.30;
    public double SigmaHopNt { get; set; } = 100.0;
    public double SigmaDipDeg { get; set; } = 0.15;
    public double SigmaDecDeg { get; set; } = 0.20;
    public double SigmaConvDeg { get; set; } = 0.05;
    public double InputCorrFactor { get; set; } = 1.15;

    public double NumDenomEps { get; set; } = 1e-9;
    public double NumQEpsNt2 { get; set; } = 1e-3;

    public double MinInclinationDeg { get; set; } = 2.0;
    public double StdWarnInclinationDeg { get; set; } = 70.0;
    public double WorkingUncertaintyDeg { get; set; } = 2.0;
    public double HardUncertaintyDeg { get; set; } = 5.0;
    public double SwitchHysteresisDeg { get; set; } = 0.35;
    public int SwitchConfirmFrames { get; set; } = 2;
    public double NubtBranchResolveDeg { get; set; } = 1.5;
    public double NubtMaxRefDistanceDeg { get; set; } = 35.0;
    public double NubtBranchMarginSigma { get; set; } = 2.0;
    public double RefMaxAgeSec { get; set; } = 3600.0;
    public double RefMaxDeltaMdM { get; set; } = 150.0;
    public double RefUncertaintyGrowthDegPer30m { get; set; } = 3.0;
    public double GWarnTolG { get; set; } = 0.015;
    public double GHardTolG { get; set; } = 0.050;
    public double MaxDlsAzDegPer30m { get; set; } = 15.0;
    public double AxialHWarnNt { get; set; } = 1500.0;
    public double AxialDipWarnDeg { get; set; } = 2.0;

    public static AzimuthCorrectionConfig CreateFromNativeDefault()
    {
        DspNativeMethods.EnsureResolverRegistered();
        DspNativeMethods.AzimuthConfigDefault(out DspAzimuthConfigNative native);
        return FromNative(in native);
    }

    public DspAzimuthConfigNative ToNative() => new()
    {
        StructVersion = StructVersion == 0u ? DspConstants.AzimuthAbiVersion : StructVersion,
        MethodMode = MethodMode,
        RequireStaticMode = RequireStaticMode ? 1 : 0,
        RequireConfirmedWellParams = RequireConfirmedWellParams ? 1 : 0,
        WellParamsConfirmed = WellParamsConfirmed ? 1 : 0,
        GridConvergenceSign = GridConvergenceSign >= 0 ? 1 : -1,
        UncertaintyCalibrated = UncertaintyCalibrated ? 1 : 0,
        MinRelPct = Math.Clamp(MinRelPct, 0, 100),
        RefHopNt = RefHopNt,
        RefDipDeg = RefDipDeg,
        RefDecDeg = RefDecDeg,
        MeridianConvergenceDeg = MeridianConvergenceDeg,
        RefGTotal = RefGTotal,
        OperatorRefValid = OperatorRefValid ? 1 : 0,
        OperatorRefFrame = OperatorRefFrame,
        OperatorRefAzDeg = OperatorRefAzDeg,
        OperatorRefUncertaintyDeg = OperatorRefUncertaintyDeg,
        OperatorRefMdM = OperatorRefMdM,
        OperatorRefTimeUs = OperatorRefTimeUs,
        SigmaHNt = SigmaHNt,
        SigmaZuDeg = SigmaZuDeg,
        SigmaOtkDeg = SigmaOtkDeg,
        SigmaHopNt = SigmaHopNt,
        SigmaDipDeg = SigmaDipDeg,
        SigmaDecDeg = SigmaDecDeg,
        SigmaConvDeg = SigmaConvDeg,
        InputCorrFactor = InputCorrFactor,
        NumDenomEps = NumDenomEps,
        NumQEpsNt2 = NumQEpsNt2,
        MinInclinationDeg = MinInclinationDeg,
        StdWarnInclinationDeg = StdWarnInclinationDeg,
        WorkingUncertaintyDeg = WorkingUncertaintyDeg,
        HardUncertaintyDeg = HardUncertaintyDeg,
        SwitchHysteresisDeg = SwitchHysteresisDeg,
        SwitchConfirmFrames = Math.Max(1, SwitchConfirmFrames),
        ReservedPad0 = 0,
        NubtBranchResolveDeg = NubtBranchResolveDeg,
        NubtMaxRefDistanceDeg = NubtMaxRefDistanceDeg,
        NubtBranchMarginSigma = NubtBranchMarginSigma,
        RefMaxAgeSec = RefMaxAgeSec,
        RefMaxDeltaMdM = RefMaxDeltaMdM,
        RefUncertaintyGrowthDegPer30m = RefUncertaintyGrowthDegPer30m,
        GWarnTolG = GWarnTolG,
        GHardTolG = GHardTolG,
        MaxDlsAzDegPer30m = MaxDlsAzDegPer30m,
        AxialHWarnNt = AxialHWarnNt,
        AxialDipWarnDeg = AxialDipWarnDeg
    };

    public static AzimuthCorrectionConfig FromNative(in DspAzimuthConfigNative n) => new()
    {
        StructVersion = n.StructVersion,
        MethodMode = n.MethodMode,
        RequireStaticMode = n.RequireStaticMode != 0,
        RequireConfirmedWellParams = n.RequireConfirmedWellParams != 0,
        WellParamsConfirmed = n.WellParamsConfirmed != 0,
        GridConvergenceSign = n.GridConvergenceSign >= 0 ? 1 : -1,
        UncertaintyCalibrated = n.UncertaintyCalibrated != 0,
        MinRelPct = n.MinRelPct,
        RefHopNt = n.RefHopNt,
        RefDipDeg = n.RefDipDeg,
        RefDecDeg = n.RefDecDeg,
        MeridianConvergenceDeg = n.MeridianConvergenceDeg,
        RefGTotal = n.RefGTotal,
        OperatorRefValid = n.OperatorRefValid != 0,
        OperatorRefFrame = n.OperatorRefFrame,
        OperatorRefAzDeg = n.OperatorRefAzDeg,
        OperatorRefUncertaintyDeg = n.OperatorRefUncertaintyDeg,
        OperatorRefMdM = n.OperatorRefMdM,
        OperatorRefTimeUs = n.OperatorRefTimeUs,
        SigmaHNt = n.SigmaHNt,
        SigmaZuDeg = n.SigmaZuDeg,
        SigmaOtkDeg = n.SigmaOtkDeg,
        SigmaHopNt = n.SigmaHopNt,
        SigmaDipDeg = n.SigmaDipDeg,
        SigmaDecDeg = n.SigmaDecDeg,
        SigmaConvDeg = n.SigmaConvDeg,
        InputCorrFactor = n.InputCorrFactor,
        NumDenomEps = n.NumDenomEps,
        NumQEpsNt2 = n.NumQEpsNt2,
        MinInclinationDeg = n.MinInclinationDeg,
        StdWarnInclinationDeg = n.StdWarnInclinationDeg,
        WorkingUncertaintyDeg = n.WorkingUncertaintyDeg,
        HardUncertaintyDeg = n.HardUncertaintyDeg,
        SwitchHysteresisDeg = n.SwitchHysteresisDeg,
        SwitchConfirmFrames = n.SwitchConfirmFrames,
        NubtBranchResolveDeg = n.NubtBranchResolveDeg,
        NubtMaxRefDistanceDeg = n.NubtMaxRefDistanceDeg,
        NubtBranchMarginSigma = n.NubtBranchMarginSigma,
        RefMaxAgeSec = n.RefMaxAgeSec,
        RefMaxDeltaMdM = n.RefMaxDeltaMdM,
        RefUncertaintyGrowthDegPer30m = n.RefUncertaintyGrowthDegPer30m,
        GWarnTolG = n.GWarnTolG,
        GHardTolG = n.GHardTolG,
        MaxDlsAzDegPer30m = n.MaxDlsAzDegPer30m,
        AxialHWarnNt = n.AxialHWarnNt,
        AxialDipWarnDeg = n.AxialDipWarnDeg
    };
}

/// <summary>
/// Single telemetry frame observation passed to standalone AzimuthCorrectionEvaluator.
/// </summary>
public sealed record AzimuthObservation(
    int FrameNumber,
    DspFrameFormat FormatId,
    bool IsStaticMode,
    int QualStat,
    int CrcValid,
    bool FieldsComplete,
    int MinInclRelPct,
    int SyncCorrPct,
    bool HadDiscontinuity,
    bool HSaturated,
    double ZuDeg,
    double OtkStatDeg,
    double GTotal,
    double HxNt,
    double HyNt,
    double HzNt,
    double MeasuredDepthM = double.NaN,
    long TimestampUs = 0,
    bool HxDoubled = false,
    bool HyDoubled = false,
    bool HzDoubled = false)
{
    public DspAzimuthObservationNative ToNative() => new()
    {
        FrameNumber = FrameNumber,
        FormatId = FormatId,
        IsStaticMode = IsStaticMode ? 1 : 0,
        QualStat = QualStat,
        CrcValid = CrcValid,
        FieldsComplete = FieldsComplete ? 1 : 0,
        MinInclRelPct = MinInclRelPct,
        SyncCorrPct = SyncCorrPct,
        HadDiscontinuity = HadDiscontinuity ? 1 : 0,
        HSaturated = HSaturated ? 1 : 0,
        HxDoubled = HxDoubled ? 1 : 0,
        HyDoubled = HyDoubled ? 1 : 0,
        HzDoubled = HzDoubled ? 1 : 0,
        ReservedPad0 = 0,
        ZuDeg = ZuDeg,
        OtkStatDeg = OtkStatDeg,
        GTotal = GTotal,
        HxNt = HxNt,
        HyNt = HyNt,
        HzNt = HzNt,
        MeasuredDepthM = MeasuredDepthM,
        TimestampUs = TimestampUs
    };
}

/// <summary>
/// Authoritative output snapshot of magnetic azimuth correction &amp; reliability evaluation.
/// Separate coordinate frames and last_good are preserved without cross-substitution.
/// </summary>
public sealed record AzimuthCorrectionResult(
    DspAzimuthStatus Status,
    DspAzimuthMethod ActiveMethod,
    DspAzimuthMethodMode RequestedMode,
    int ConfigVersion,
    DspAzimuthReasonFlags ReasonFlags,
    int FrameNumber,
    bool UncertaintyCalibrated,
    long TimestampUs,
    double MeasuredDepthM,
    double RawMagAzDeg,
    double CorrMagAzDeg,
    double TrueAzDeg,
    double GridAzDeg,
    double UncertaintyDeg,
    bool StdAvailable,
    bool StdSuitable,
    double StdMagAzDeg,
    double StdUncertaintyDeg,
    double StdDenomAbs,
    DspAzimuthReasonFlags StdReasonFlags,
    bool NubtAvailable,
    bool NubtSuitable,
    int NubtSelectedSign,
    bool NubtHzSignDetermined,
    double NubtQNt2,
    double NubtBranchPosMagDeg,
    double NubtBranchNegMagDeg,
    double NubtBranchPosTrueDeg,
    double NubtBranchNegTrueDeg,
    double NubtBranchPosGridDeg,
    double NubtBranchNegGridDeg,
    double NubtBranchPosUncertDeg,
    double NubtBranchNegUncertDeg,
    double NubtBranchSeparationDeg,
    double NubtUncertaintyDeg,
    DspAzimuthReasonFlags NubtReasonFlags,
    DspAzimuthRefOrigin RefOriginUsed,
    DspAzimuthRefFrame RefFrameUsed,
    double RefAzUsedMagDeg,
    double RefEffectiveUncertaintyDeg,
    double RefDeltaMdM,
    double RefAgeSec,
    double RefDistPosDeg,
    double RefDistNegDeg,
    bool HasLastGood,
    DspAzimuthMethod LastGoodMethod,
    DspAzimuthStatus LastGoodStatus,
    int LastGoodFrameNumber,
    long LastGoodTimestampUs,
    double LastGoodMdM,
    double LastGoodMagAzDeg,
    double LastGoodTrueAzDeg,
    double LastGoodGridAzDeg,
    double LastGoodUncertaintyDeg,
    DspAzimuthMethod PendingSwitchMethod,
    int PendingSwitchCount)
{
    public bool HasValidCorrection =>
        Status is DspAzimuthStatus.Valid or DspAzimuthStatus.Reduced &&
        double.IsFinite(CorrMagAzDeg);

    public bool IsAmbiguous => Status == DspAzimuthStatus.Ambiguous;
    public bool IsUnavailable => Status == DspAzimuthStatus.Unavailable;
    public bool IsValid => Status == DspAzimuthStatus.Valid;
    public bool IsReduced => Status == DspAzimuthStatus.Reduced;

    public bool HasBothNubtBranches =>
        NubtAvailable &&
        double.IsFinite(NubtBranchPosTrueDeg) &&
        double.IsFinite(NubtBranchNegTrueDeg);

    public static AzimuthCorrectionResult FromNative(in DspAzimuthResultNative n) => new(
        n.Status,
        n.ActiveMethod,
        n.RequestedMode,
        n.ConfigVersion,
        n.ReasonFlags,
        n.FrameNumber,
        n.UncertaintyCalibrated != 0,
        n.TimestampUs,
        n.MeasuredDepthM,
        n.RawMagAzDeg,
        n.CorrMagAzDeg,
        n.TrueAzDeg,
        n.GridAzDeg,
        n.UncertaintyDeg,
        n.StdAvailable != 0,
        n.StdSuitable != 0,
        n.StdMagAzDeg,
        n.StdUncertaintyDeg,
        n.StdDenomAbs,
        n.StdReasonFlags,
        n.NubtAvailable != 0,
        n.NubtSuitable != 0,
        n.NubtSelectedSign,
        n.NubtHzSignDetermined != 0,
        n.NubtQNt2,
        n.NubtBranchPosMagDeg,
        n.NubtBranchNegMagDeg,
        n.NubtBranchPosTrueDeg,
        n.NubtBranchNegTrueDeg,
        n.NubtBranchPosGridDeg,
        n.NubtBranchNegGridDeg,
        n.NubtBranchPosUncertDeg,
        n.NubtBranchNegUncertDeg,
        n.NubtBranchSeparationDeg,
        n.NubtUncertaintyDeg,
        n.NubtReasonFlags,
        n.RefOriginUsed,
        n.RefFrameUsed,
        n.RefAzUsedMagDeg,
        n.RefEffectiveUncertaintyDeg,
        n.RefDeltaMdM,
        n.RefAgeSec,
        n.RefDistPosDeg,
        n.RefDistNegDeg,
        n.HasLastGood != 0,
        n.LastGoodMethod,
        n.LastGoodStatus,
        n.LastGoodFrameNumber,
        n.LastGoodTimestampUs,
        n.LastGoodMdM,
        n.LastGoodMagAzDeg,
        n.LastGoodTrueAzDeg,
        n.LastGoodGridAzDeg,
        n.LastGoodUncertaintyDeg,
        n.PendingSwitchMethod,
        n.PendingSwitchCount);
}

/// <summary>
/// Human-readable Russian formatting helpers for azimuth correction status, method,
/// uncertainty (explicitly marking pre-trial estimates), NUBT branches, and reason codes.
/// </summary>
public static class AzimuthCorrectionFormatter
{
    public static string FormatStatus(DspAzimuthStatus status) => status switch
    {
        DspAzimuthStatus.Valid => "Достоверен",
        DspAzimuthStatus.Reduced => "Сниж. дост.",
        DspAzimuthStatus.Ambiguous => "Неоднозначен",
        _ => "Недоступен"
    };

    public static string FormatMethod(DspAzimuthMethod method) => method switch
    {
        DspAzimuthMethod.Standard => "Обычный",
        DspAzimuthMethod.Nubt => "НУБТ",
        _ => "—"
    };

    public static string FormatMode(DspAzimuthMethodMode mode) => mode switch
    {
        DspAzimuthMethodMode.ManualStandard => "Обычный (руч.)",
        DspAzimuthMethodMode.ManualNubt => "НУБТ (руч.)",
        _ => "Авто"
    };

    public static string FormatAngle(double angleDeg) =>
        double.IsFinite(angleDeg)
            ? string.Create(CultureInfo.InvariantCulture, $"{angleDeg:F1}°")
            : "—";

    public static string FormatUncertainty(double uncertaintyDeg, bool calibrated)
    {
        if (!double.IsFinite(uncertaintyDeg))
            return "—";
        string val = string.Create(CultureInfo.InvariantCulture, $"±{uncertaintyDeg:F1}°");
        return calibrated ? val : $"{val} (оценка)";
    }

    public static string FormatNubtBranches(AzimuthCorrectionResult res)
    {
        if (!res.HasBothNubtBranches)
            return string.Empty;
        return string.Create(
            CultureInfo.InvariantCulture,
            $"Ветви НУБТ (ист.): +Hz {res.NubtBranchPosTrueDeg:F1}° | -Hz {res.NubtBranchNegTrueDeg:F1}° (Δ={res.NubtBranchSeparationDeg:F1}°)");
    }

    public static string FormatLastGood(AzimuthCorrectionResult res)
    {
        if (!res.HasLastGood || !double.IsFinite(res.LastGoodTrueAzDeg))
            return string.Empty;

        string mdPart = double.IsFinite(res.LastGoodMdM)
            ? string.Create(CultureInfo.InvariantCulture, $", MD {res.LastGoodMdM:F1} м")
            : string.Empty;
        string timePart = res.LastGoodTimestampUs > 0
            ? $", {DateTimeOffset.FromUnixTimeMilliseconds(res.LastGoodTimestampUs / 1000).ToLocalTime():HH:mm:ss}"
            : string.Empty;
        return string.Create(
            CultureInfo.InvariantCulture,
            $"Пред. дост.: {res.LastGoodTrueAzDeg:F1}° ({FormatMethod(res.LastGoodMethod)}{mdPart}{timePart})");
    }

    public static string FormatReasons(DspAzimuthReasonFlags flags)
    {
        var items = new List<string>(6);
        if (flags.HasFlag(DspAzimuthReasonFlags.UnsupportedFormat)) items.Add("нет инклинометрии ЗТС в формате");
        if (flags.HasFlag(DspAzimuthReasonFlags.IncompleteFrame)) items.Add("неполные поля кадра");
        if (flags.HasFlag(DspAzimuthReasonFlags.LowReceptionRel)) items.Add("низкая достоверность приёма/CRC");
        if (flags.HasFlag(DspAzimuthReasonFlags.SignalDiscontinuity)) items.Add("разрыв/переполнение/переход PGA");
        if (flags.HasFlag(DspAzimuthReasonFlags.BadQualStat)) items.Add("ошибка статики ЗТС (QUAL_STAT=1)");
        if (flags.HasFlag(DspAzimuthReasonFlags.NonStaticMode)) items.Add("не статический режим (бурение)");
        if (flags.HasFlag(DspAzimuthReasonFlags.SensorRangeSat)) items.Add("выход за диапазон G/H");
        if (flags.HasFlag(DspAzimuthReasonFlags.GModulusWarn)) items.Add("отклонение |G| от нормы");
        if (flags.HasFlag(DspAzimuthReasonFlags.RefParamsInvalid)) items.Add("некорректные опорные параметры");
        if (flags.HasFlag(DspAzimuthReasonFlags.RefParamsUnconfirmed)) items.Add("опорные параметры по умолчанию");
        if (flags.HasFlag(DspAzimuthReasonFlags.NearVertical)) items.Add("около вертикали (азимут вырожден)");
        if (flags.HasFlag(DspAzimuthReasonFlags.StdNear90Denom)) items.Add("обычный метод вырожден около 90°");
        if (flags.HasFlag(DspAzimuthReasonFlags.StdUncertaintyHigh)) items.Add("высокая неопределённость обычного метода");
        if (flags.HasFlag(DspAzimuthReasonFlags.NubtQNegative)) items.Add("НУБТ Q < 0 (модель непригодна)");
        if (flags.HasFlag(DspAzimuthReasonFlags.MagTransverseExcess)) items.Add("поперечная магнитная аномалия");
        if (flags.HasFlag(DspAzimuthReasonFlags.NubtQLowSensitivity)) items.Add("высокая чувствительность НУБТ (малое Q)");
        if (flags.HasFlag(DspAzimuthReasonFlags.NubtUncertaintyHigh)) items.Add("высокая неопределённость НУБТ");
        if (flags.HasFlag(DspAzimuthReasonFlags.NubtNoRef)) items.Add("нет опоры для выбора ветви НУБТ");
        if (flags.HasFlag(DspAzimuthReasonFlags.NubtRefStale)) items.Add("опора НУБТ устарела по времени/MD");
        if (flags.HasFlag(DspAzimuthReasonFlags.NubtRefTooFar)) items.Add("обе ветви НУБТ далеки от опоры");
        if (flags.HasFlag(DspAzimuthReasonFlags.NubtBranchAmbiguous)) items.Add("две ветви НУБТ без уверенного выбора");
        if (flags.HasFlag(DspAzimuthReasonFlags.NubtHzSignCoincident)) items.Add("ветви НУБТ совпали (знак Hz не определён)");
        if (flags.HasFlag(DspAzimuthReasonFlags.SwitchConfirming)) items.Add("подтверждение переключения метода");
        if (flags.HasFlag(DspAzimuthReasonFlags.SequenceJumpWarn)) items.Add("резкий скачок азимута");
        if (flags.HasFlag(DspAzimuthReasonFlags.MagAxialAnomalyWarn)) items.Add("осевая помеха (компенсируется)");
        return items.Count == 0 ? string.Empty : string.Join("; ", items);
    }
}
