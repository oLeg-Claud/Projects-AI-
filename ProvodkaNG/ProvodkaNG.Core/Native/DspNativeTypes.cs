using System.Runtime.InteropServices;
using System.Text;

namespace ProvodkaNG.Core.Native;

/// <summary>
/// Constants mirroring dsp_core_api.h (TZ §3.2).
/// </summary>
public static class DspConstants
{
    public const int DlpolR = 13;
    public const int SyncChips = 128;
    public const int VecChips = 32;
    public const int SyncSamples = SyncChips * DlpolR; // 1664
    public const int VecSamples = VecChips * DlpolR;   // 416
    public const int MaxVectors = 128;
    public const int Rm14Codes = 16;
    public const int PathBufferSize = 260;
    public const uint AzimuthAbiVersion = 1u;
    public const uint RmContextAbiVersion = 1u;
    public const int RmCtxMaxCandidates = 4;
    public const int RmCtxZuWords = 4;
}

public enum DspSourceType : int
{
    LegacySerial = 0, // Legacy USO: 57600 8N1, 5-byte (24-bit) / 6-byte (32-bit uco32)
    NewAdc32 = 1      // New 32-bit ADC USO: 8 samples/half-period (256 samples/vector)
    // Source value 2 is reserved; do not reuse it.
}

public enum DspFrameFormat : int
{
    StdGk = 1,        // №1: ZTS + GK, no pauses (39 vectors)
    NdmGkRetr = 2,    // №2: GK + NDM + Repeater (104 vectors + 7 pauses)
    GkRetr = 11,      // №11: GK + Repeater (43 vectors + 4 pauses)
    Std = 12,         // №12: Short without GK (33 vectors)
    StdRetr = 13,     // №13: Without GK + Repeater (37 vectors + 4 pauses)
    Geomash256 = 28,     // ZBT-AMK: 4 x 64 bits, 59 slots
    Geomash256Retr = 29, // 63 slots including 4 pauses
    Geomash = 30,        // 2 x 64 bits, 33 slots
    GeomashRetr = 31     // 35 slots including 2 pauses
}

public enum DspToolfaceChannel : int
{
    Gravity = 0,  // OTK1..7
    Magnetic = 1, // AZ_OTK1..7
    Static = 2    // OTKu
}

public enum DspStatusCode : int
{
    Ok = 0,
    InvalidArg = -1,
    PortOpenError = -2,
    FileOpenError = -3,
    AlreadyRunning = -4,
    NotFound = -5,
    Overflow = -6
}

/// <summary>
/// Blittable 1:1 mirror of C struct DspConfig (sizeof = 624 bytes, align = 8 on x64).
/// Uses fixed byte buffers instead of ByValTStr to avoid marshaling thunk overhead
/// and guarantee identical binary layout across Windows and Linux.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct DspConfigNative
{
    public DspSourceType SourceType;
    public fixed byte PortOrPath[DspConstants.PathBufferSize];
    public int UsoBitMode;
    public int GainIndex;
    public double CarrierFreqHz;
    public double SampleRateHz;
    public int CorrectorEnabled;
    public DspFrameFormat FormatId;
    public int Ncod;
    public int SearchWindowIg;
    public int DcpThreshold;
    public int EnableStepTrack;
    public int ReservedPlaybackSpeed; // Reserved C ABI slot; leave at zero.
    public fixed byte FirFilePath[DspConstants.PathBufferSize];

    // Reference geophysical parameters for surface inclinometry
    public double RefHopNt;
    public double RefDipDeg;
    public double RefDecDeg;
    public double RefAzOpDeg;
    public double KgkZts;
    public int UseNubt;

    public string GetPortOrPath()
    {
        fixed (byte* ptr = PortOrPath)
        {
            return ReadNullTerminatedUtf8(ptr, DspConstants.PathBufferSize);
        }
    }

    public void SetPortOrPath(string? value)
    {
        fixed (byte* ptr = PortOrPath)
        {
            WriteNullTerminatedUtf8(ptr, DspConstants.PathBufferSize, value);
        }
    }

    public string GetFirFilePath()
    {
        fixed (byte* ptr = FirFilePath)
        {
            return ReadNullTerminatedUtf8(ptr, DspConstants.PathBufferSize);
        }
    }

    public void SetFirFilePath(string? value)
    {
        fixed (byte* ptr = FirFilePath)
        {
            WriteNullTerminatedUtf8(ptr, DspConstants.PathBufferSize, value);
        }
    }

    internal static string ReadNullTerminatedUtf8(byte* buffer, int maxLen)
    {
        int len = 0;
        while (len < maxLen && buffer[len] != 0)
            len++;
        return len == 0 ? string.Empty : Encoding.UTF8.GetString(buffer, len);
    }

    internal static void WriteNullTerminatedUtf8(byte* buffer, int maxLen, string? value)
    {
        var span = new Span<byte>(buffer, maxLen);
        span.Clear();
        if (string.IsNullOrEmpty(value))
            return;

        byte[] bytes = Encoding.UTF8.GetBytes(value);
        int copyLen = Math.Min(bytes.Length, maxLen - 1);
        bytes.AsSpan(0, copyLen).CopyTo(span);
        span[copyLen] = 0;
    }
}

/// <summary>
/// Blittable mirror of DspToolfaceEvent (sizeof = 40 bytes, align = 8).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct DspToolfaceEventNative
{
    public long TimestampUs;
    public DspToolfaceChannel Channel;
    public int VectorIndex;
    public double AngleDeg;
    public int ReliabilityPct;
    public double LatencyMs;
}

/// <summary>
/// Blittable mirror of DspVectorEvent (sizeof = 92 bytes, align = 4).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct DspVectorEventNative
{
    public int FrameNumber;
    public int VectorIndex;
    public int TotalVectors;
    public byte Code5Bit;
    public int ReliabilityPct;
    public int PeakOffsetIg;
    public int PhasePolarity;
    public fixed int CodeScoresPct[DspConstants.Rm14Codes];
}

/// <summary>
/// Blittable mirror of DspFrameData (sizeof = 576 bytes, align = 8).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct DspFrameDataNative
{
    public int FrameNumber;
    public DspFrameFormat FormatId;
    public int IsStaticMode;
    public int ServiceMode;
    public int PhasePolarity;
    public int SyncCorrPct;
    public double StepH;
    public int LastPikDrift;
    public int QualStat;
    public int CrcValid;

    // ZTS Inclinometry & Toolface
    public double OtkGravDeg;
    public double OtkMagDeg;
    public double OtkStatDeg;
    public double ZuDeg;
    public double AzRawDeg;
    public double AzKorrDeg;
    public double AzTrueDeg;
    public double GkZts;
    public double GTotal;
    public double Gx;
    public double Gy;
    public double Gz;
    public int Hx;
    public int Hy;
    public int Hz;
    public double HTotal;
    public double DipCalcDeg;

    // ZTS Service
    public int RpmZts;
    public double TempZts;
    public double VoltZts;
    public int VibrZts;
    public int BatteryPct;
    public double KksSignalMv;

    // NDM (Near-Bit Module, Format 2)
    public double ZuNdmDeg;
    public double GkUpNdm;
    public double GkDnNdm;
    public double TempNdm;
    public int RpmNdm;
    public double WobNdm;
    public double TorqueNdm;
    public double PressNdm;
    public int TokNdm;
    public double PeakNdm;
    public double DuNdm;
    public double MahNdm;

    // Raw decoded vectors & reliabilities
    public int VectorCount;
    public fixed byte Vectors5Bit[DspConstants.MaxVectors];
    public fixed byte Reliabilities[DspConstants.MaxVectors];
}

/// <summary>
/// Blittable mirror of DspSignalBlock (sizeof = 24 bytes, align = 8 on x64).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct DspSignalBlockNative
{
    public double* RawSamples;
    public double* FilteredSamples;
    public int SampleCount;
    public int OverflowFlag;
}

/// <summary>
/// Native callback delegates matching DSPCORE_CALL (__stdcall on Win32, default ABI on x64).
/// </summary>
[UnmanagedFunctionPointer(CallingConvention.StdCall)]
public unsafe delegate void DspOnToolfaceNativeCallback(DspToolfaceEventNative* evt, nint userData);

[UnmanagedFunctionPointer(CallingConvention.StdCall)]
public unsafe delegate void DspOnVectorNativeCallback(DspVectorEventNative* evt, nint userData);

[UnmanagedFunctionPointer(CallingConvention.StdCall)]
public unsafe delegate void DspOnFrameNativeCallback(DspFrameDataNative* frame, nint userData);

[UnmanagedFunctionPointer(CallingConvention.StdCall)]
public unsafe delegate void DspOnSignalNativeCallback(DspSignalBlockNative* block, nint userData);

/// <summary>
/// Mirror of C struct DspCallbacks (sizeof = 40 bytes on x64).
/// Uses raw function pointers from Marshal.GetFunctionPointerForDelegate with pinned delegates.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct DspCallbacksNative
{
    public nint OnToolface;
    public nint OnVector;
    public nint OnFrame;
    public nint OnSignal;
    public nint UserData;
}

/// <summary>
/// Blittable 1:1 mirror of C struct DspUsoV2Options (sizeof = 56 bytes, align = 8).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct DspUsoV2OptionsNative
{
    public int AdaptiveRate;
    public int DrCode;
    public int Decimation;
    public int AdcFilter;
    public int ChopEnabled;
    public int VbiasEnabled;
    public int Inpmux;
    public int McuLpfMode;
    public double McuLpfCutoffHz;
    public double McuHpfCutoffHz;
    public int BatchSize;
    public int AutoRecover;
}

/// <summary>
/// Blittable 1:1 mirror of C struct DspUsoRuntimeInfo (sizeof = 96 bytes, align = 8).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct DspUsoRuntimeInfoNative
{
    public int ProtocolVersion;
    public int UsoId;
    public int FwMajor;
    public int FwMinor;
    public int FwPatch;
    public int AdcId;
    public int DrCode;
    public int Decimation;
    public int AdcFilter;
    public int ChopEnabled;
    public int Inpmux;
    public int AdcStatus;
    public int HwFault;
    public int ActiveGainIndex;
    public double ActiveSampleRateHz;
    public double HwSampleRateHz;
    public uint AdcClockHz;
    public uint CrcErrors;
    public uint DroppedSamples;
    public uint MissedDrdy;
    public uint TxOverflows;
    public uint RxPackets;
}

public enum DspSpSearchState : int
{
    Search = 0,
    Candidate = 1,
    Verifying = 2,
    Tracking = 3,
    Recovery = 4
}

public enum DspSpBranch : int
{
    None = 0,
    Fast = 1,
    Accum = 2,
    Pair = 3,
    FrameMax = 4
}

public enum DspSpRejectReason : int
{
    None = 0,
    VerifyFailed = 1,
    ManualCancel = 2,
    Outlier = 3,
    SignalLost = 4,
    GapReset = 5,
    BadCodes = 6
}

/// <summary>
/// Blittable 1:1 mirror of C struct DspSpSearchStatus (sizeof = 104 bytes, align = 8).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct DspSpSearchStatusNative
{
    public DspSpSearchState State;
    public DspSpBranch ActiveBranch;
    public int UsableFrames;
    public int SpanFrames;
    public int Polarity;
    public int VerifyHits;
    public int VerifyMisses;
    public int PeriodFrozen;
    public double NominalPeriodSec;
    public double EstimatedPeriodSec;
    public double DriftPpm;
    public double DeltaTMaxSec;
    public double ProfileZScore;
    public double ProfileCosine;
    public double CompetitorRatio;
    public double AccumMeanPeak;
    public DspSpRejectReason LastRejectReason;
    public int ChannelPhaseDegX10;
}

public enum DspAzimuthMethodMode : int
{
    Auto = 0,
    ManualStandard = 1,
    ManualNubt = 2
}

public enum DspAzimuthMethod : int
{
    None = 0,
    Standard = 1,
    Nubt = 2
}

public enum DspAzimuthStatus : int
{
    Unavailable = 0,
    Ambiguous = 1,
    Reduced = 2,
    Valid = 3
}

public enum DspAzimuthRefFrame : int
{
    Magnetic = 0,
    True = 1,
    Grid = 2
}

public enum DspAzimuthRefOrigin : int
{
    None = 0,
    Operator = 1,
    PrevConfirmed = 2
}

[Flags]
public enum DspAzimuthReasonFlags : ulong
{
    None = 0UL,
    UnsupportedFormat = 1UL << 0,
    IncompleteFrame = 1UL << 1,
    LowReceptionRel = 1UL << 2,
    SignalDiscontinuity = 1UL << 3,
    NonStaticMode = 1UL << 4,
    BadQualStat = 1UL << 5,
    SensorRangeSat = 1UL << 6,
    GModulusWarn = 1UL << 7,
    RefParamsUnconfirmed = 1UL << 8,
    RefParamsInvalid = 1UL << 9,
    MagAxialAnomalyWarn = 1UL << 10,
    MagTransverseExcess = 1UL << 11,
    NearVertical = 1UL << 12,
    StdNear90Denom = 1UL << 13,
    StdUncertaintyHigh = 1UL << 14,
    NubtQNegative = 1UL << 15,
    NubtQLowSensitivity = 1UL << 16,
    NubtUncertaintyHigh = 1UL << 17,
    NubtNoRef = 1UL << 18,
    NubtRefStale = 1UL << 19,
    NubtRefTooFar = 1UL << 20,
    NubtBranchAmbiguous = 1UL << 21,
    NubtHzSignCoincident = 1UL << 22,
    SwitchConfirming = 1UL << 23,
    SequenceJumpWarn = 1UL << 24,
    UncertaintyUncalibrated = 1UL << 25
}

/// <summary>
/// Blittable 1:1 mirror of C struct DspAzimuthConfig (sizeof = 328 bytes, align = 8).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct DspAzimuthConfigNative
{
    public uint StructVersion;
    public DspAzimuthMethodMode MethodMode;
    public int RequireStaticMode;
    public int RequireConfirmedWellParams;
    public int WellParamsConfirmed;
    public int GridConvergenceSign;
    public int UncertaintyCalibrated;
    public int MinRelPct;

    public double RefHopNt;
    public double RefDipDeg;
    public double RefDecDeg;
    public double MeridianConvergenceDeg;
    public double RefGTotal;

    public int OperatorRefValid;
    public DspAzimuthRefFrame OperatorRefFrame;
    public double OperatorRefAzDeg;
    public double OperatorRefUncertaintyDeg;
    public double OperatorRefMdM;
    public long OperatorRefTimeUs;

    public double SigmaHNt;
    public double SigmaZuDeg;
    public double SigmaOtkDeg;
    public double SigmaHopNt;
    public double SigmaDipDeg;
    public double SigmaDecDeg;
    public double SigmaConvDeg;
    public double InputCorrFactor;

    public double NumDenomEps;
    public double NumQEpsNt2;

    public double MinInclinationDeg;
    public double StdWarnInclinationDeg;
    public double WorkingUncertaintyDeg;
    public double HardUncertaintyDeg;
    public double SwitchHysteresisDeg;
    public int SwitchConfirmFrames;
    public int ReservedPad0;
    public double NubtBranchResolveDeg;
    public double NubtMaxRefDistanceDeg;
    public double NubtBranchMarginSigma;
    public double RefMaxAgeSec;
    public double RefMaxDeltaMdM;
    public double RefUncertaintyGrowthDegPer30m;
    public double GWarnTolG;
    public double GHardTolG;
    public double MaxDlsAzDegPer30m;
    public double AxialHWarnNt;
    public double AxialDipWarnDeg;
}

/// <summary>
/// Blittable 1:1 mirror of C struct DspAzimuthObservation (sizeof = 120 bytes, align = 8).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct DspAzimuthObservationNative
{
    public int FrameNumber;
    public DspFrameFormat FormatId;
    public int IsStaticMode;
    public int QualStat;
    public int CrcValid;
    public int FieldsComplete;
    public int MinInclRelPct;
    public int SyncCorrPct;
    public int HadDiscontinuity;
    public int HSaturated;
    public int HxDoubled;
    public int HyDoubled;
    public int HzDoubled;
    public int ReservedPad0;
    public double ZuDeg;
    public double OtkStatDeg;
    public double GTotal;
    public double HxNt;
    public double HyNt;
    public double HzNt;
    public double MeasuredDepthM;
    public long TimestampUs;
}

/// <summary>
/// Blittable 1:1 mirror of C struct DspAzimuthResult (sizeof = 368 bytes, align = 8).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct DspAzimuthResultNative
{
    public DspAzimuthStatus Status;
    public DspAzimuthMethod ActiveMethod;
    public DspAzimuthMethodMode RequestedMode;
    public int ConfigVersion;
    public DspAzimuthReasonFlags ReasonFlags;
    public int FrameNumber;
    public int UncertaintyCalibrated;
    public long TimestampUs;
    public double MeasuredDepthM;

    public double RawMagAzDeg;
    public double CorrMagAzDeg;
    public double TrueAzDeg;
    public double GridAzDeg;
    public double UncertaintyDeg;

    public int StdAvailable;
    public int StdSuitable;
    public double StdMagAzDeg;
    public double StdUncertaintyDeg;
    public double StdDenomAbs;
    public DspAzimuthReasonFlags StdReasonFlags;

    public int NubtAvailable;
    public int NubtSuitable;
    public int NubtSelectedSign;
    public int NubtHzSignDetermined;
    public double NubtQNt2;
    public double NubtBranchPosMagDeg;
    public double NubtBranchNegMagDeg;
    public double NubtBranchPosTrueDeg;
    public double NubtBranchNegTrueDeg;
    public double NubtBranchPosGridDeg;
    public double NubtBranchNegGridDeg;
    public double NubtBranchPosUncertDeg;
    public double NubtBranchNegUncertDeg;
    public double NubtBranchSeparationDeg;
    public double NubtUncertaintyDeg;
    public DspAzimuthReasonFlags NubtReasonFlags;

    public DspAzimuthRefOrigin RefOriginUsed;
    public DspAzimuthRefFrame RefFrameUsed;
    public double RefAzUsedMagDeg;
    public double RefEffectiveUncertaintyDeg;
    public double RefDeltaMdM;
    public double RefAgeSec;
    public double RefDistPosDeg;
    public double RefDistNegDeg;

    public int HasLastGood;
    public DspAzimuthMethod LastGoodMethod;
    public DspAzimuthStatus LastGoodStatus;
    public int LastGoodFrameNumber;
    public long LastGoodTimestampUs;
    public double LastGoodMdM;
    public double LastGoodMagAzDeg;
    public double LastGoodTrueAzDeg;
    public double LastGoodGridAzDeg;
    public double LastGoodUncertaintyDeg;

    public DspAzimuthMethod PendingSwitchMethod;
    public int PendingSwitchCount;
}

public enum DspRmContextMode : int
{
    Off = 0,
    Monitor = 1
}

public enum DspRmContextStatus : int
{
    Direct = 0,
    Recovered = 1,
    Ambiguous = 2,
    Rejected = 3,
    Predicted = 4
}

[Flags]
public enum DspRmContextReasonFlags : ulong
{
    None              = 0UL,
    UnsupportedFormat = 1UL << 0,
    NoHistory         = 1UL << 1,
    NoMd              = 1UL << 2,
    NoCandidates      = 1UL << 3,
    BadQualStat       = 1UL << 4,
    SharedBits        = 1UL << 5,
    WeakSignal        = 1UL << 6,
    TimingOnly        = 1UL << 7,
    HistoryConflict   = 1UL << 8,
    StaleReference    = 1UL << 9,
    LowGap            = 1UL << 10,
    Discontinuity     = 1UL << 11,
    NoCompetitor      = 1UL << 12,
    ConsecutiveLimit  = 1UL << 13,
    ShiftReinit       = 1UL << 14,
    ZuSentinel        = 1UL << 15,
    HighResidual      = 1UL << 16,
    IncompleteWords   = 1UL << 17,
    StdIneligible     = 1UL << 18
}

/// <summary>
/// Blittable 1:1 mirror of C struct DspRmContextConfig (sizeof = 176 bytes, align = 8).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct DspRmContextConfigNative
{
    public uint StructVersion;
    public DspRmContextMode Mode;
    public int TopK;
    public int HistoryCapacity;
    public int UseTrend;
    public int AllowSameFrameReprocess;
    public int ConfirmShiftFrames;
    public int MaxConsecutiveProposals;

    public double MinSignalB1;
    public double StrongB1;
    public double StrongMargin;
    public double MediumB1;
    public double MediumMargin;
    public double MaxDeltaFromLeader;
    public double SigmaR;
    public double SigmaZMinDeg;
    public double SigmaZInitDeg;
    public double WHist;
    public double HistoryCap;
    public double MinGap;
    public double MaxResidual;
    public double RefMaxAgeSec;
    public double RefMaxDeltaMdM;
    public double MinTrendDmdM;
    public double SigmaZGrowthDegPer30m;
    public double SigmaZGrowthDegPerMin;
}

/// <summary>
/// Blittable 1:1 mirror of C struct DspRmCandidate (sizeof = 48 bytes, align = 8).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct DspRmCandidateNative
{
    public int TemplateId;
    public int Code5Bit;
    public int ShiftVirt;
    public int Rank;
    public double NominalCorr;
    public double RefinedCorr;
    public double AbsRefinedCorr;
    public double GapFromLeader;
}

/// <summary>
/// Blittable 1:1 mirror of C struct DspRmWordCandidates (sizeof = 248 bytes, align = 8).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct DspRmWordCandidatesNative
{
    public int LogicalKod;
    public int Present;
    public int StdCode5Bit;
    public int SignalLeaderCode;
    public int EffIg;
    public int CandidateCount;
    public double Energy;
    public double B1;
    public double B2;
    public double StdRefinedCorr;
    public DspRmCandidateNative Cand0;
    public DspRmCandidateNative Cand1;
    public DspRmCandidateNative Cand2;
    public DspRmCandidateNative Cand3;

    public readonly DspRmCandidateNative GetCandidate(int index) => index switch
    {
        0 => Cand0,
        1 => Cand1,
        2 => Cand2,
        3 => Cand3,
        _ => throw new ArgumentOutOfRangeException(nameof(index))
    };

    public void SetCandidate(int index, in DspRmCandidateNative value)
    {
        switch (index)
        {
            case 0: Cand0 = value; break;
            case 1: Cand1 = value; break;
            case 2: Cand2 = value; break;
            case 3: Cand3 = value; break;
            default: throw new ArgumentOutOfRangeException(nameof(index));
        }
    }
}

/// <summary>
/// Blittable 1:1 mirror of C struct DspRmContextObservation (sizeof = 1056 bytes, align = 8).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct DspRmContextObservationNative
{
    public int FrameNumber;
    public DspFrameFormat FormatId;
    public int SegmentId;
    public int IsStaticMode;
    public int SyncCorrPct;
    public int HadDiscontinuity;
    public int MdValid;
    public int HasOverridePred;
    public long TimestampUs;
    public double MeasuredDepthM;
    public double OverrideZPredDeg;
    public double OverrideSigmaZDeg;
    public DspRmWordCandidatesNative Word0;
    public DspRmWordCandidatesNative Word1;
    public DspRmWordCandidatesNative Word2;
    public DspRmWordCandidatesNative Word3;

    public void SetWord(int index, in DspRmWordCandidatesNative value)
    {
        switch (index)
        {
            case 0: Word0 = value; break;
            case 1: Word1 = value; break;
            case 2: Word2 = value; break;
            case 3: Word3 = value; break;
            default: throw new ArgumentOutOfRangeException(nameof(index));
        }
    }
}

/// <summary>
/// Blittable 1:1 mirror of C struct DspRmContextResult (sizeof = 1216 bytes, align = 8).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct DspRmContextResultNative
{
    public DspRmContextStatus Status;
    public DspRmContextMode Mode;
    public int Proposed;
    public int Applied;
    public int FrameNumber;
    public DspFrameFormat FormatId;
    public int SegmentId;
    public int ConfigVersion;
    public DspRmContextReasonFlags ReasonFlags;
    public long TimestampUs;
    public double MeasuredDepthM;
    public int MdValid;
    public int QualStat;
    public int TimingChangedLeader;
    public int ValidHypothesesCount;
    public int ExcludedSharedBitsCount;
    public int ConsecutiveProposals;
    public int RefFrameNumber;
    public int HistoryCount;
    public double StdZuDeg;
    public double SignalZuDeg;
    public double ContextZuDeg;
    public double ZPredDeg;
    public double SigmaZDeg;
    public double RefMdM;
    public double RefAgeSec;
    public double JStd;
    public double JBest;
    public double JSecond;
    public double Gap;
    public double JRmBest;
    public double JHistBest;
    public double ResidualZ;
    public double EffectiveWHist;
    public fixed byte StdCodes[4];
    public fixed byte SignalCodes[4];
    public fixed byte ContextCodes[4];
    public fixed byte ReservedPad[4];
    public DspRmWordCandidatesNative Word0;
    public DspRmWordCandidatesNative Word1;
    public DspRmWordCandidatesNative Word2;
    public DspRmWordCandidatesNative Word3;

    public readonly DspRmWordCandidatesNative GetWord(int index) => index switch
    {
        0 => Word0,
        1 => Word1,
        2 => Word2,
        3 => Word3,
        _ => throw new ArgumentOutOfRangeException(nameof(index))
    };
}
