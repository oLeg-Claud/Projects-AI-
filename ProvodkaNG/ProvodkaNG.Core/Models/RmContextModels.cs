using System.Globalization;
using ProvodkaNG.Core.Native;

namespace ProvodkaNG.Core.Models;

/// <summary>
/// Configuration profile for context-aware RM(1,4) decoding analysis (RM_CONTEXT_DECODING_SPEC v0.1).
/// Strictly limited to OFF (default) and MONITOR modes — standard telemetry is never mutated.
/// </summary>
public sealed record RmContextConfig
{
    public DspRmContextMode Mode { get; init; } = DspRmContextMode.Off;
    public int TopK { get; init; } = DspConstants.RmCtxMaxCandidates;
    public int HistoryCapacity { get; init; } = 32;
    public bool UseTrend { get; init; } = false;
    public bool AllowSameFrameReprocess { get; init; } = false;
    public int ConfirmShiftFrames { get; init; } = 3;
    public int MaxConsecutiveProposals { get; init; } = 3;

    public double MinSignalB1 { get; init; } = 0.35;
    public double StrongB1 { get; init; } = 0.85;
    public double StrongMargin { get; init; } = 0.25;
    public double MediumB1 { get; init; } = 0.65;
    public double MediumMargin { get; init; } = 0.15;
    public double MaxDeltaFromLeader { get; init; } = 0.15;
    public double SigmaR { get; init; } = 0.05;
    public double SigmaZMinDeg { get; init; } = 0.20;
    public double SigmaZInitDeg { get; init; } = 0.50;
    public double WHist { get; init; } = 1.0;
    public double HistoryCap { get; init; } = 9.0;
    public double MinGap { get; init; } = 1.0;
    public double MaxResidual { get; init; } = 3.0;
    public double RefMaxAgeSec { get; init; } = 1800.0;
    public double RefMaxDeltaMdM { get; init; } = 60.0;
    public double MinTrendDmdM { get; init; } = 2.0;
    public double SigmaZGrowthDegPer30m { get; init; } = 1.5;
    public double SigmaZGrowthDegPerMin { get; init; } = 0.10;

    public static RmContextConfig CreateFromNativeDefault()
    {
        DspNativeMethods.EnsureResolverRegistered();
        DspNativeMethods.RmContextConfigDefault(out DspRmContextConfigNative native);
        return FromNative(in native);
    }

    public DspRmContextConfigNative ToNative() => new()
    {
        StructVersion = DspConstants.RmContextAbiVersion,
        Mode = Mode == DspRmContextMode.Monitor ? DspRmContextMode.Monitor : DspRmContextMode.Off,
        TopK = TopK,
        HistoryCapacity = HistoryCapacity,
        UseTrend = UseTrend ? 1 : 0,
        AllowSameFrameReprocess = AllowSameFrameReprocess ? 1 : 0,
        ConfirmShiftFrames = ConfirmShiftFrames,
        MaxConsecutiveProposals = MaxConsecutiveProposals,
        MinSignalB1 = MinSignalB1,
        StrongB1 = StrongB1,
        StrongMargin = StrongMargin,
        MediumB1 = MediumB1,
        MediumMargin = MediumMargin,
        MaxDeltaFromLeader = MaxDeltaFromLeader,
        SigmaR = SigmaR,
        SigmaZMinDeg = SigmaZMinDeg,
        SigmaZInitDeg = SigmaZInitDeg,
        WHist = WHist,
        HistoryCap = HistoryCap,
        MinGap = MinGap,
        MaxResidual = MaxResidual,
        RefMaxAgeSec = RefMaxAgeSec,
        RefMaxDeltaMdM = RefMaxDeltaMdM,
        MinTrendDmdM = MinTrendDmdM,
        SigmaZGrowthDegPer30m = SigmaZGrowthDegPer30m,
        SigmaZGrowthDegPerMin = SigmaZGrowthDegPerMin
    };

    public static RmContextConfig FromNative(in DspRmContextConfigNative n) => new()
    {
        Mode = n.Mode,
        TopK = n.TopK,
        HistoryCapacity = n.HistoryCapacity,
        UseTrend = n.UseTrend != 0,
        AllowSameFrameReprocess = n.AllowSameFrameReprocess != 0,
        ConfirmShiftFrames = n.ConfirmShiftFrames,
        MaxConsecutiveProposals = n.MaxConsecutiveProposals,
        MinSignalB1 = n.MinSignalB1,
        StrongB1 = n.StrongB1,
        StrongMargin = n.StrongMargin,
        MediumB1 = n.MediumB1,
        MediumMargin = n.MediumMargin,
        MaxDeltaFromLeader = n.MaxDeltaFromLeader,
        SigmaR = n.SigmaR,
        SigmaZMinDeg = n.SigmaZMinDeg,
        SigmaZInitDeg = n.SigmaZInitDeg,
        WHist = n.WHist,
        HistoryCap = n.HistoryCap,
        MinGap = n.MinGap,
        MaxResidual = n.MaxResidual,
        RefMaxAgeSec = n.RefMaxAgeSec,
        RefMaxDeltaMdM = n.RefMaxDeltaMdM,
        MinTrendDmdM = n.MinTrendDmdM,
        SigmaZGrowthDegPer30m = n.SigmaZGrowthDegPer30m,
        SigmaZGrowthDegPerMin = n.SigmaZGrowthDegPerMin
    };
}

public sealed record RmCandidate(
    int TemplateId,
    int Code5Bit,
    int ShiftVirt,
    int Rank,
    double NominalCorr,
    double RefinedCorr,
    double AbsRefinedCorr,
    double GapFromLeader)
{
    public DspRmCandidateNative ToNative() => new()
    {
        TemplateId = TemplateId,
        Code5Bit = Code5Bit,
        ShiftVirt = ShiftVirt,
        Rank = Rank,
        NominalCorr = NominalCorr,
        RefinedCorr = RefinedCorr,
        AbsRefinedCorr = AbsRefinedCorr,
        GapFromLeader = GapFromLeader
    };

    public static RmCandidate FromNative(in DspRmCandidateNative n) => new(
        n.TemplateId,
        n.Code5Bit,
        n.ShiftVirt,
        n.Rank,
        n.NominalCorr,
        n.RefinedCorr,
        n.AbsRefinedCorr,
        n.GapFromLeader);
}

public sealed record RmWordCandidates(
    int LogicalKod,
    bool Present,
    int StdCode5Bit,
    int SignalLeaderCode,
    int EffIg,
    double Energy,
    double B1,
    double B2,
    double StdRefinedCorr,
    IReadOnlyList<RmCandidate> Candidates)
{
    public DspRmWordCandidatesNative ToNative()
    {
        int count = Math.Min(Candidates?.Count ?? 0, DspConstants.RmCtxMaxCandidates);
        var native = new DspRmWordCandidatesNative
        {
            LogicalKod = LogicalKod,
            Present = Present ? 1 : 0,
            StdCode5Bit = StdCode5Bit,
            SignalLeaderCode = SignalLeaderCode,
            EffIg = EffIg,
            CandidateCount = count,
            Energy = Energy,
            B1 = B1,
            B2 = B2,
            StdRefinedCorr = StdRefinedCorr
        };
        for (int i = 0; i < count; i++)
        {
            native.SetCandidate(i, Candidates![i].ToNative());
        }
        return native;
    }

    public static RmWordCandidates FromNative(in DspRmWordCandidatesNative n)
    {
        int count = Math.Clamp(n.CandidateCount, 0, DspConstants.RmCtxMaxCandidates);
        var list = new RmCandidate[count];
        for (int i = 0; i < count; i++)
        {
            var c = n.GetCandidate(i);
            list[i] = RmCandidate.FromNative(in c);
        }
        return new RmWordCandidates(
            n.LogicalKod,
            n.Present != 0,
            n.StdCode5Bit,
            n.SignalLeaderCode,
            n.EffIg,
            n.Energy,
            n.B1,
            n.B2,
            n.StdRefinedCorr,
            list);
    }
}

public sealed record RmContextObservation
{
    public int FrameNumber { get; init; }
    public DspFrameFormat FormatId { get; init; } = DspFrameFormat.Std;
    public int SegmentId { get; init; }
    public bool IsStaticMode { get; init; }
    public int SyncCorrPct { get; init; } = 90;
    public bool HadDiscontinuity { get; init; }
    public bool MdValid { get; init; }
    public bool HasOverridePred { get; init; }
    public long TimestampUs { get; init; }
    public double MeasuredDepthM { get; init; } = double.NaN;
    public double OverrideZPredDeg { get; init; } = double.NaN;
    public double OverrideSigmaZDeg { get; init; } = double.NaN;
    public IReadOnlyList<RmWordCandidates> Words { get; init; } = Array.Empty<RmWordCandidates>();

    public DspRmContextObservationNative ToNative()
    {
        var native = new DspRmContextObservationNative
        {
            FrameNumber = FrameNumber,
            FormatId = FormatId,
            SegmentId = SegmentId,
            IsStaticMode = IsStaticMode ? 1 : 0,
            SyncCorrPct = SyncCorrPct,
            HadDiscontinuity = HadDiscontinuity ? 1 : 0,
            MdValid = MdValid ? 1 : 0,
            HasOverridePred = HasOverridePred ? 1 : 0,
            TimestampUs = TimestampUs,
            MeasuredDepthM = MeasuredDepthM,
            OverrideZPredDeg = OverrideZPredDeg,
            OverrideSigmaZDeg = OverrideSigmaZDeg
        };
        int count = Math.Min(Words?.Count ?? 0, DspConstants.RmCtxZuWords);
        for (int i = 0; i < count; i++)
        {
            native.SetWord(i, Words![i].ToNative());
        }
        return native;
    }
}

public sealed record RmContextResult(
    DspRmContextStatus Status,
    DspRmContextMode Mode,
    bool Proposed,
    bool Applied,
    int FrameNumber,
    DspFrameFormat FormatId,
    int SegmentId,
    int ConfigVersion,
    DspRmContextReasonFlags ReasonFlags,
    long TimestampUs,
    double MeasuredDepthM,
    bool MdValid,
    int QualStat,
    bool TimingChangedLeader,
    int ValidHypothesesCount,
    int ExcludedSharedBitsCount,
    int ConsecutiveProposals,
    int RefFrameNumber,
    int HistoryCount,
    double StdZuDeg,
    double SignalZuDeg,
    double ContextZuDeg,
    double ZPredDeg,
    double SigmaZDeg,
    double RefMdM,
    double RefAgeSec,
    double JStd,
    double JBest,
    double JSecond,
    double Gap,
    double JRmBest,
    double JHistBest,
    double ResidualZ,
    double EffectiveWHist,
    byte[] StdCodes,
    byte[] SignalCodes,
    byte[] ContextCodes,
    IReadOnlyList<RmWordCandidates> Words)
{
    public bool HasHistoryConflict => (ReasonFlags & DspRmContextReasonFlags.HistoryConflict) != 0;

    public static unsafe RmContextResult FromNative(in DspRmContextResultNative n)
    {
        byte[] stdCodes = new byte[4];
        byte[] sigCodes = new byte[4];
        byte[] ctxCodes = new byte[4];
        for (int i = 0; i < 4; i++)
        {
            stdCodes[i] = n.StdCodes[i];
            sigCodes[i] = n.SignalCodes[i];
            ctxCodes[i] = n.ContextCodes[i];
        }

        var words = new RmWordCandidates[DspConstants.RmCtxZuWords];
        for (int i = 0; i < DspConstants.RmCtxZuWords; i++)
        {
            var w = n.GetWord(i);
            words[i] = RmWordCandidates.FromNative(in w);
        }

        return new RmContextResult(
            n.Status,
            n.Mode,
            n.Proposed != 0,
            n.Applied != 0,
            n.FrameNumber,
            n.FormatId,
            n.SegmentId,
            n.ConfigVersion,
            n.ReasonFlags,
            n.TimestampUs,
            n.MeasuredDepthM,
            n.MdValid != 0,
            n.QualStat,
            n.TimingChangedLeader != 0,
            n.ValidHypothesesCount,
            n.ExcludedSharedBitsCount,
            n.ConsecutiveProposals,
            n.RefFrameNumber,
            n.HistoryCount,
            n.StdZuDeg,
            n.SignalZuDeg,
            n.ContextZuDeg,
            n.ZPredDeg,
            n.SigmaZDeg,
            n.RefMdM,
            n.RefAgeSec,
            n.JStd,
            n.JBest,
            n.JSecond,
            n.Gap,
            n.JRmBest,
            n.JHistBest,
            n.ResidualZ,
            n.EffectiveWHist,
            stdCodes,
            sigCodes,
            ctxCodes,
            words);
    }
}

public static class RmContextFormatter
{
    public static string FormatMode(DspRmContextMode mode) => mode switch
    {
        DspRmContextMode.Monitor => "Монитор (MONITOR)",
        _ => "Выкл (OFF)"
    };

    public static string FormatStatus(DspRmContextStatus status) => status switch
    {
        DspRmContextStatus.Direct => "Прямой",
        DspRmContextStatus.Recovered => "Предложение",
        DspRmContextStatus.Ambiguous => "Неоднозначно",
        DspRmContextStatus.Rejected => "Отклонён",
        DspRmContextStatus.Predicted => "Прогноз",
        _ => status.ToString()
    };

    public static string FormatSummary(RmContextResult? r)
    {
        if (r is null)
            return "RM-анализ: нет кадров";

        string stdTxt = double.IsFinite(r.StdZuDeg) ? r.StdZuDeg.ToString("F2", CultureInfo.InvariantCulture) + "°" : "—";
        string ctxTxt = double.IsFinite(r.ContextZuDeg) ? r.ContextZuDeg.ToString("F2", CultureInfo.InvariantCulture) + "°" : "—";
        string gapTxt = double.IsFinite(r.Gap) ? $" · gap={r.Gap.ToString("F2", CultureInfo.InvariantCulture)}" : string.Empty;
        string propTxt = r.Proposed ? $" · предл. {ctxTxt} (без подмены)" : string.Empty;
        return $"RM-монитор (к.{r.FrameNumber}): {FormatStatus(r.Status)} · штатн. {stdTxt}{propTxt}{gapTxt} · опора={r.HistoryCount}";
    }
}
