using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using ProvodkaNG.Core.Depth;
using ProvodkaNG.Core.Models;
using ProvodkaNG.Core.Witsml;

namespace ProvodkaNG.Core.Recording;

/// <summary>
/// Non-intrusive background JSONL field diagnostics logger (ROADMAP Stage 4/5 trial).
/// Records per-frame 16-code RM(1,4) correlation scores, raw/decoded inclinometry,
/// full AzimuthCorrectionResult, depths, and optional BitForecastResult alongside USO32 archives.
/// I/O failures are isolated and NEVER affect live reception, archives, or WITS/WITSML output.
/// </summary>
public sealed class FieldDiagnosticsRecorder : IDisposable
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private sealed record VectorScoreSnapshot(
        int Index,
        byte Code5Bit,
        int ReliabilityPct,
        int PeakOffsetIg,
        int[] CodeScoresPct);

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private readonly object _lock = new();
    private readonly Dictionary<int, List<VectorScoreSnapshot>> _frameVectors = new();
    private int _framesWritten;
    private bool _disposed;

    public string FilePath { get; }
    public int FramesWritten => Volatile.Read(ref _framesWritten);

    public FieldDiagnosticsRecorder(string directoryPath, int runNumber, DateTimeOffset? utcNow = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directoryPath);
        var stamp = (utcNow ?? DateTimeOffset.UtcNow).ToString("yyyyMMdd_HHmmss");
        FilePath = Path.Combine(directoryPath, $"field_diag_run{runNumber:D2}_{stamp}.jsonl");
    }

    public void ObserveVector(VectorReading vec)
    {
        if (_disposed || vec is null) return;
        lock (_lock)
        {
            if (_disposed) return;
            if (_frameVectors.Count > 4)
            {
                int minFrame = _frameVectors.Keys.Min();
                if (minFrame < vec.FrameNumber - 1)
                    _frameVectors.Remove(minFrame);
            }
            if (!_frameVectors.TryGetValue(vec.FrameNumber, out var list))
            {
                list = new List<VectorScoreSnapshot>(48);
                _frameVectors[vec.FrameNumber] = list;
            }
            list.Add(new VectorScoreSnapshot(
                vec.VectorIndex,
                vec.Code5Bit,
                vec.ReliabilityPct,
                vec.PeakOffsetIg,
                vec.CodeScoresPct is { Length: > 0 } ? (int[])vec.CodeScoresPct.Clone() : []));
        }
    }

    public void RecordFrame(
        FrameSnapshot frame,
        DateTimeOffset receivedUtc,
        SensorDepths depths,
        AzimuthCorrectionResult? azimuth,
        BitForecastResult? forecast,
        int gainIndex,
        double carrierFreqHz,
        int dcpThreshold,
        RmContextResult? rmContext = null)
    {
        if (_disposed || frame is null) return;
        lock (_lock)
        {
            if (_disposed) return;
            try
            {
                string? dir = Path.GetDirectoryName(FilePath);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);
                _frameVectors.Remove(frame.FrameNumber, out var vecScores);
                var payload = new
                {
                    schema = "provodka-field-diag-v1",
                    receivedUtc = receivedUtc.ToString("O"),
                    frameNumber = frame.FrameNumber,
                    formatId = (int)frame.FormatId,
                    isStaticMode = frame.IsStaticMode,
                    qualStat = frame.QualStat,
                    crcValid = frame.CrcValid,
                    syncCorrPct = frame.SyncCorrPct,
                    phasePolarity = frame.PhasePolarity,
                    stepH = frame.StepH,
                    lastPikDrift = frame.LastPikDrift,
                    gainIndex,
                    carrierFreqHz,
                    dcpThreshold,
                    depths = new
                    {
                        source = depths.Source.ToString(),
                        receivedUtc = depths.ReceivedUtc?.ToString("O"),
                        bitMdM = depths.BitMdM,
                        bottomHoleMdM = depths.BottomHoleMdM,
                        ztsMdM = depths.ZtsMdM
                    },
                    frame = new
                    {
                        zuDeg = frame.ZuDeg,
                        otkStatDeg = frame.OtkStatDeg,
                        otkGravDeg = frame.OtkGravDeg,
                        otkMagDeg = frame.OtkMagDeg,
                        gTotal = frame.GTotal,
                        hx = frame.Hx,
                        hy = frame.Hy,
                        hz = frame.Hz,
                        hTotal = frame.HTotal,
                        dipCalcDeg = frame.DipCalcDeg,
                        azRawDeg = frame.AzRawDeg,
                        azKorrDeg = frame.AzKorrDeg,
                        azTrueDeg = frame.AzTrueDeg,
                        vectors5Bit = frame.Vectors5Bit,
                        reliabilities = frame.Reliabilities
                    },
                    rmVectorScores = vecScores,
                    azimuth = azimuth is null ? null : new
                    {
                        status = azimuth.Status.ToString(),
                        method = azimuth.ActiveMethod.ToString(),
                        mode = azimuth.RequestedMode.ToString(),
                        reasonFlags = azimuth.ReasonFlags.ToString(),
                        rawMagDeg = azimuth.RawMagAzDeg,
                        corrMagDeg = azimuth.CorrMagAzDeg,
                        trueDeg = azimuth.TrueAzDeg,
                        gridDeg = azimuth.GridAzDeg,
                        uncertDeg = azimuth.UncertaintyDeg,
                        uncertCalibrated = azimuth.UncertaintyCalibrated,
                        stdSuitable = azimuth.StdSuitable,
                        stdMagDeg = azimuth.StdMagAzDeg,
                        stdUncertDeg = azimuth.StdUncertaintyDeg,
                        nubtSuitable = azimuth.NubtSuitable,
                        nubtQNt2 = azimuth.NubtQNt2,
                        nubtPosTrueDeg = azimuth.NubtBranchPosTrueDeg,
                        nubtNegTrueDeg = azimuth.NubtBranchNegTrueDeg,
                        nubtSign = azimuth.NubtSelectedSign,
                        refOrigin = azimuth.RefOriginUsed.ToString(),
                        refEffUncertDeg = azimuth.RefEffectiveUncertaintyDeg
                    },
                    forecast = forecast is null ? null : new
                    {
                        status = forecast.Status.ToString(),
                        appliedModel = forecast.AppliedModel.ToString(),
                        bitMdM = forecast.BitMdM,
                        lengthM = forecast.ForecastLengthM,
                        incDeg = forecast.InclinationDeg,
                        azTrueDeg = forecast.AzimuthTrueDeg,
                        tvdM = forecast.TvdM,
                        northM = forecast.NorthM,
                        eastM = forecast.EastM,
                        dlsDegPer30m = forecast.PredictedDlsDegPer30m,
                        planClosestDistM = forecast.PlanDeviation?.ClosestDistance3DM
                    },
                    rmContext = rmContext is null ? null : new
                    {
                        status = rmContext.Status.ToString(),
                        mode = rmContext.Mode.ToString(),
                        proposed = rmContext.Proposed,
                        applied = rmContext.Applied,
                        reasonFlags = rmContext.ReasonFlags.ToString(),
                        qualStat = rmContext.QualStat,
                        timingChangedLeader = rmContext.TimingChangedLeader,
                        validHypotheses = rmContext.ValidHypothesesCount,
                        excludedSharedBits = rmContext.ExcludedSharedBitsCount,
                        consecutiveProposals = rmContext.ConsecutiveProposals,
                        refFrameNumber = rmContext.RefFrameNumber,
                        historyCount = rmContext.HistoryCount,
                        stdZuDeg = rmContext.StdZuDeg,
                        signalZuDeg = rmContext.SignalZuDeg,
                        contextZuDeg = rmContext.ContextZuDeg,
                        zPredDeg = rmContext.ZPredDeg,
                        sigmaZDeg = rmContext.SigmaZDeg,
                        jStd = rmContext.JStd,
                        jBest = rmContext.JBest,
                        jSecond = rmContext.JSecond,
                        gap = rmContext.Gap,
                        residualZ = rmContext.ResidualZ,
                        effectiveWHist = rmContext.EffectiveWHist,
                        stdCodes = rmContext.StdCodes,
                        signalCodes = rmContext.SignalCodes,
                        contextCodes = rmContext.ContextCodes
                    }
                };

                string line = JsonSerializer.Serialize(payload, JsonOpts) + Environment.NewLine;
                using (var fs = new FileStream(FilePath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
                using (var sw = new StreamWriter(fs, Utf8NoBom))
                {
                    sw.Write(line);
                }
                Interlocked.Increment(ref _framesWritten);
            }
            catch
            {
                // Never propagate diagnostic logging errors into live telemetry pipeline.
            }
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            _frameVectors.Clear();
        }
    }
}
