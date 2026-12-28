using CommunityToolkit.Mvvm.ComponentModel;
using ProvodkaNG.Core;
using ProvodkaNG.Core.Depth;
using ProvodkaNG.Core.Models;
using ProvodkaNG.Core.Native;
using ProvodkaNG.Desktop.Services;

namespace ProvodkaNG.Desktop.ViewModels;

public sealed record AzimuthMethodModeOption(DspAzimuthMethodMode Mode, string DisplayName);

public sealed partial class MainWindowViewModel
{
    private static readonly AzimuthMethodModeOption DefaultAzimuthMethodMode = new(DspAzimuthMethodMode.Auto, "Авто");

    public IReadOnlyList<AzimuthMethodModeOption> AzimuthMethodModeOptions { get; } =
    [
        DefaultAzimuthMethodMode,
        new(DspAzimuthMethodMode.ManualStandard, "Обычный (руч.)"),
        new(DspAzimuthMethodMode.ManualNubt, "НУБТ (руч.)")
    ];

    [ObservableProperty] private AzimuthMethodModeOption _selectedAzimuthMethodMode = DefaultAzimuthMethodMode;
    [ObservableProperty] private AzimuthCorrectionResult? _lastAzimuthResult;
    [ObservableProperty] private string _azimuthTrueDisplay = "—";
    [ObservableProperty] private string _azimuthMagDisplay = "—";
    [ObservableProperty] private string _azimuthRawDisplay = "—";
    [ObservableProperty] private string _azimuthGridDisplay = "—";
    [ObservableProperty] private string _azimuthStatusText = "Нет данных";
    [ObservableProperty] private string _azimuthMethodText = "—";
    [ObservableProperty] private string _azimuthUncertaintyText = "—";
    [ObservableProperty] private string _azimuthReasonSummary = string.Empty;
    [ObservableProperty] private string _azimuthNubtBranchesText = string.Empty;
    [ObservableProperty] private string _azimuthLastGoodText = string.Empty;
    [ObservableProperty] private bool _hasAzimuthBranches;
    [ObservableProperty] private bool _hasAzimuthLastGood;
    [ObservableProperty] private bool _hasAzimuthReasons;
    [ObservableProperty] private bool _isAzimuthAmbiguous;
    [ObservableProperty] private bool _isAzimuthUnavailable;
    [ObservableProperty] private bool _isAzimuthReduced;
    [ObservableProperty] private bool _isAzimuthValid;

    public string AzimuthStatusTooltip =>
        string.Join(
            Environment.NewLine,
            new[]
            {
                $"Статус: {AzimuthStatusText} | Метод: {AzimuthMethodText} | {AzimuthUncertaintyText}",
                string.IsNullOrEmpty(AzimuthReasonSummary) ? null : $"Причины: {AzimuthReasonSummary}",
                HasAzimuthBranches ? AzimuthNubtBranchesText : null,
                HasAzimuthLastGood ? AzimuthLastGoodText : null
            }.Where(s => !string.IsNullOrEmpty(s)));

    private void InitializeAzimuthCorrection()
    {
        // Default mode is initialized statically on _selectedAzimuthMethodMode.
    }

    internal bool AttachEngineForTest(DspSettings settings) => TryStartEngine(settings, out _);

    private void ApplySavedAzimuthSettings(AppSettingsDto s)
    {
        AzimuthMethodModeOption? azMode = AzimuthMethodModeOptions.FirstOrDefault(m => (int)m.Mode == s.AzimuthMethodMode);
        if (azMode is not null)
            SelectedAzimuthMethodMode = azMode;
    }

    partial void OnSelectedAzimuthMethodModeChanged(AzimuthMethodModeOption value)
    {
        if (value is null) return;
        ApplyAzimuthConfigIfRunning();
        SaveSettingsIfReady();
    }

    public AzimuthCorrectionConfig BuildAzimuthCorrectionConfig()
    {
        bool confirmed = _activeProject is not null;
        return new AzimuthCorrectionConfig
        {
            MethodMode = SelectedAzimuthMethodMode?.Mode ?? DspAzimuthMethodMode.Auto,
            RequireStaticMode = false,
            RequireConfirmedWellParams = false,
            WellParamsConfirmed = confirmed,
            GridConvergenceSign = -1,
            UncertaintyCalibrated = false,
            MinRelPct = DcpThreshold,
            RefHopNt = WellboreRefHopNt,
            RefDipDeg = WellboreRefDipDeg,
            RefDecDeg = WellboreRefDecDeg,
            MeridianConvergenceDeg = WellboreMeridianConvDeg,
            RefGTotal = _activeProject?.Wellbore.RefGravityG ?? 1.0,
            OperatorRefValid = confirmed && double.IsFinite(WellboreRefAzOpDeg),
            OperatorRefFrame = DspAzimuthRefFrame.True,
            OperatorRefAzDeg = WellboreRefAzOpDeg,
            OperatorRefUncertaintyDeg = 5.0,
            OperatorRefMdM = double.NaN,
            OperatorRefTimeUs = 0
        };
    }

    private static void PushAzimuthContextToEngine(IDspEngineClient engine, SensorDepths depths, DateTimeOffset utcNow)
    {
        double md = depths.ReceivedUtc.HasValue ? depths.ZtsMdM : double.NaN;
        long tsUs = utcNow.ToUnixTimeMilliseconds() * 1000L;
        engine.SetAzimuthContext(md, tsUs);
    }

    private void ApplyAzimuthConfigIfRunning()
    {
        IDspEngineClient? eng = _engine;
        if (eng is null)
            return;
        try
        {
            eng.SetAzimuthConfig(BuildAzimuthCorrectionConfig());
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void ApplyAzimuthPresentation(FrameSnapshot frame, AzimuthCorrectionResult? res)
    {
        LastAzimuthResult = res;
        if (res is not null)
        {
            AzimuthStatusText = AzimuthCorrectionFormatter.FormatStatus(res.Status);
            AzimuthMethodText = AzimuthCorrectionFormatter.FormatMethod(res.ActiveMethod);
            AzimuthUncertaintyText = AzimuthCorrectionFormatter.FormatUncertainty(res.UncertaintyDeg, res.UncertaintyCalibrated);
            AzimuthRawDisplay = AzimuthCorrectionFormatter.FormatAngle(res.RawMagAzDeg);

            if (res.HasValidCorrection)
            {
                AzimuthTrueDisplay = AzimuthCorrectionFormatter.FormatAngle(res.TrueAzDeg);
                AzimuthMagDisplay = AzimuthCorrectionFormatter.FormatAngle(res.CorrMagAzDeg);
                AzimuthGridDisplay = AzimuthCorrectionFormatter.FormatAngle(res.GridAzDeg);
                AzimuthDeg = double.IsFinite(res.TrueAzDeg) ? res.TrueAzDeg : double.NaN;
            }
            else
            {
                // Strictly forbid silent cross-substitution with raw or stale azimuth (§5).
                AzimuthTrueDisplay = "—";
                AzimuthMagDisplay = "—";
                AzimuthGridDisplay = "—";
                AzimuthDeg = double.NaN;
            }

            AzimuthReasonSummary = AzimuthCorrectionFormatter.FormatReasons(res.ReasonFlags);
            HasAzimuthReasons = !string.IsNullOrEmpty(AzimuthReasonSummary);
            AzimuthNubtBranchesText = res.IsAmbiguous && res.HasBothNubtBranches
                ? AzimuthCorrectionFormatter.FormatNubtBranches(res)
                : string.Empty;
            HasAzimuthBranches = !string.IsNullOrEmpty(AzimuthNubtBranchesText);
            AzimuthLastGoodText = !res.HasValidCorrection && res.HasLastGood
                ? AzimuthCorrectionFormatter.FormatLastGood(res)
                : string.Empty;
            HasAzimuthLastGood = !string.IsNullOrEmpty(AzimuthLastGoodText);
            IsAzimuthValid = res.IsValid;
            IsAzimuthReduced = res.IsReduced;
            IsAzimuthAmbiguous = res.IsAmbiguous;
            IsAzimuthUnavailable = res.IsUnavailable;
        }
        else
        {
            // Fallback for mock engines without native azimuth evaluator (unit test stubs).
            AzimuthTrueDisplay = frame.AzTrueDeg > -9000.0 ? AzimuthCorrectionFormatter.FormatAngle(frame.AzTrueDeg) : "—";
            AzimuthMagDisplay = frame.AzKorrDeg > -9000.0 ? AzimuthCorrectionFormatter.FormatAngle(frame.AzKorrDeg) : "—";
            AzimuthRawDisplay = frame.AzRawDeg > -9000.0 ? AzimuthCorrectionFormatter.FormatAngle(frame.AzRawDeg) : "—";
            AzimuthGridDisplay = "—";
            AzimuthStatusText = frame.AzTrueDeg > -9000.0 ? "Нет оценки" : "Недоступен";
            AzimuthMethodText = "—";
            AzimuthUncertaintyText = "—";
            AzimuthReasonSummary = string.Empty;
            AzimuthNubtBranchesText = string.Empty;
            AzimuthLastGoodText = string.Empty;
            HasAzimuthReasons = false;
            HasAzimuthBranches = false;
            HasAzimuthLastGood = false;
            IsAzimuthValid = false;
            IsAzimuthReduced = false;
            IsAzimuthAmbiguous = false;
            IsAzimuthUnavailable = frame.AzTrueDeg <= -9000.0;
            AzimuthDeg = frame.AzTrueDeg > -9000.0
                ? frame.AzTrueDeg
                : frame.AzKorrDeg > -9000.0
                    ? frame.AzKorrDeg
                    : frame.AzRawDeg;
        }

        OnPropertyChanged(nameof(AzimuthStatusTooltip));
    }
}
