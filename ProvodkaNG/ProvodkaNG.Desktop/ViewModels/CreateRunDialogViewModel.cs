using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using ProvodkaNG.Core.Witsml;

namespace ProvodkaNG.Desktop.ViewModels;

/// <summary>
/// Validated output payload returned by CreateRunDialog for bharun.xml.
/// </summary>
public sealed record CreateRunDialogResult(BhaRunPassport BhaRun);

/// <summary>
/// ViewModel for the modal "Новый рейс (bharun.xml)" dialog.
/// Validates all required BHA run and sensor-offset fields while always allowing the user to cancel.
/// </summary>
public sealed partial class CreateRunDialogViewModel : ObservableObject
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public CreateRunDialogViewModel(
        string projectSummaryTitle,
        string projectRootDirectory,
        int nextRunNumber,
        string defaultBhaDescription,
        double defaultBitDiameterMm,
        double defaultStartMdM,
        SensorOffsets defaultOffsets)
    {
        ProjectSummaryTitle = projectSummaryTitle;
        NextRunNumber = Math.Max(1, nextRunNumber);
        RunFolderPath = Path.Combine(projectRootDirectory, WitsmlProjectStore.FormatRunFolderName(NextRunNumber));

        RunName = $"Рейс {NextRunNumber:D2}";
        ReasonTrip = "Бурение";
        BhaDescription = defaultBhaDescription ?? string.Empty;
        BitDiameterMmText = (defaultBitDiameterMm > 0 ? defaultBitDiameterMm : 215.9).ToString("0.##", Inv);
        StartMdText = Math.Max(0.0, defaultStartMdM).ToString("0.##", Inv);
        MkonecZtsText = Math.Max(0.0, defaultOffsets.MkonecZtsM).ToString("0.###", Inv);
        MkonecGkZtsText = Math.Max(0.0, defaultOffsets.MkonecGkZtsM).ToString("0.###", Inv);
        MkonecNdmText = Math.Max(0.0, defaultOffsets.MkonecNdmM).ToString("0.###", Inv);

        Revalidate();
    }

    public string ProjectSummaryTitle { get; }
    public int NextRunNumber { get; }
    public string RunFolderPath { get; }

    public IReadOnlyList<string> ReasonTripPresets { get; } =
    [
        "Бурение",
        "Проработка",
        "Смена КНБК",
        "Смена долота",
        "Замена ЗТС / батареи",
        "Контрольный замер"
    ];

    [ObservableProperty] private string _runName = string.Empty;
    [ObservableProperty] private string _reasonTrip = "Бурение";
    [ObservableProperty] private string? _selectedReasonPreset;
    [ObservableProperty] private string _bhaDescription = string.Empty;
    [ObservableProperty] private string _bitDiameterMmText = "215.9";
    [ObservableProperty] private string _startMdText = "0";
    [ObservableProperty] private string _mkonecZtsText = "12.5";
    [ObservableProperty] private string _mkonecGkZtsText = "14.0";
    [ObservableProperty] private string _mkonecNdmText = "2.0";

    // Do not suggest a previous run's value. Even zero must be deliberately entered.
    [ObservableProperty] private string _toolfaceOffsetText = string.Empty;
    [ObservableProperty] private bool _toolfaceOffsetConfirmed;
    [ObservableProperty] private string _toolfaceOffsetError = string.Empty;

    // Validation messages
    [ObservableProperty] private string _runNameError = string.Empty;
    [ObservableProperty] private string _reasonTripError = string.Empty;
    [ObservableProperty] private string _bhaDescriptionError = string.Empty;
    [ObservableProperty] private string _bitDiameterError = string.Empty;
    [ObservableProperty] private string _startMdError = string.Empty;
    [ObservableProperty] private string _mkonecZtsError = string.Empty;
    [ObservableProperty] private string _mkonecGkZtsError = string.Empty;
    [ObservableProperty] private string _mkonecNdmError = string.Empty;

    [ObservableProperty] private bool _canCreate;
    [ObservableProperty] private string _validationSummary = string.Empty;

    public bool TryBuildResult(out CreateRunDialogResult? result)
    {
        Revalidate();
        if (!CanCreate)
        {
            result = null;
            return false;
        }

        TryParseDouble(BitDiameterMmText, out double bitDiam);
        TryParseDouble(StartMdText, out double startMd);
        TryParseDouble(ToolfaceOffsetText, out double toolfaceOffset);
        TryParseDouble(MkonecZtsText, out double mkZts);
        TryParseDouble(MkonecGkZtsText, out double mkGk);
        TryParseDouble(MkonecNdmText, out double mkNdm);

        var bha = new BhaRunPassport
        {
            RunNumber = NextRunNumber,
            Name = RunName.Trim(),
            ReasonTrip = ReasonTrip.Trim(),
            BhaDescription = BhaDescription.Trim(),
            BitDiameterMm = bitDiam,
            ToolfaceOffsetDeg = toolfaceOffset,
            StartMdM = startMd,
            EndMdM = startMd,
            StartTimeUtc = DateTimeOffset.UtcNow,
            Offsets = new SensorOffsets
            {
                MkonecZtsM = mkZts,
                MkonecGkZtsM = mkGk,
                MkonecNdmM = mkNdm
            }
        };

        result = new CreateRunDialogResult(bha);
        return true;
    }

    public void Revalidate()
    {
        var missing = new List<string>();

        RunNameError = string.IsNullOrWhiteSpace(RunName) ? "Обязательное поле bharun.xml (<name>)" : string.Empty;
        if (!string.IsNullOrEmpty(RunNameError)) missing.Add("Название рейса");

        ReasonTripError = string.IsNullOrWhiteSpace(ReasonTrip) ? "Обязательное поле bharun.xml (<reasonTrip>)" : string.Empty;
        if (!string.IsNullOrEmpty(ReasonTripError)) missing.Add("Причина спуска");

        BhaDescriptionError = string.IsNullOrWhiteSpace(BhaDescription) ? "Обязательное поле bharun.xml (<tubular>)" : string.Empty;
        if (!string.IsNullOrEmpty(BhaDescriptionError)) missing.Add("Компоновка КНБК");

        BitDiameterError = !TryParseDouble(BitDiameterMmText, out double diam) || diam <= 0 || diam > 1000
            ? "Укажите диаметр долота > 0 мм"
            : string.Empty;
        if (!string.IsNullOrEmpty(BitDiameterError)) missing.Add("Диаметр долота");

        StartMdError = !TryParseDouble(StartMdText, out double md) || md < 0 || md > 25000
            ? "Укажите начальную глубину >= 0 м"
            : string.Empty;
        if (!string.IsNullOrEmpty(StartMdError)) missing.Add("Начальная глубина");

        MkonecZtsError = !TryParseDouble(MkonecZtsText, out double zts) || zts < 0 || zts > 200
            ? "Укажите смещение ЗТС >= 0 м"
            : string.Empty;
        if (!string.IsNullOrEmpty(MkonecZtsError)) missing.Add("mkonec_zts");

        MkonecGkZtsError = !TryParseDouble(MkonecGkZtsText, out double gk) || gk < 0 || gk > 200
            ? "Укажите смещение ГК >= 0 м"
            : string.Empty;
        if (!string.IsNullOrEmpty(MkonecGkZtsError)) missing.Add("mkonec_gkzts");

        MkonecNdmError = !TryParseDouble(MkonecNdmText, out double ndm) || ndm < 0 || ndm > 200
            ? "Укажите смещение НДМ >= 0 м"
            : string.Empty;
        if (!string.IsNullOrEmpty(MkonecNdmError)) missing.Add("mkonec_ndm");

        ToolfaceOffsetError = !TryParseDouble(ToolfaceOffsetText, out _)
            ? "Введите фактический сдвиг со знаком в градусах (в том числе 0)."
            : string.Empty;
        if (!string.IsNullOrEmpty(ToolfaceOffsetError)) missing.Add("Сдвиг метки отклонителя");
        else if (!ToolfaceOffsetConfirmed) missing.Add("Подтверждение сдвига метки");

        CanCreate = missing.Count == 0;
        ValidationSummary = CanCreate
            ? "Все обязательные поля bharun.xml заполнены корректно."
            : "Не заполнены или некорректны обязательные поля: " + string.Join(", ", missing);
    }

    private static bool TryParseDouble(string? text, out double value)
    {
        value = 0.0;
        if (string.IsNullOrWhiteSpace(text)) return false;
        string norm = text.Trim().Replace('−', '-').Replace(',', '.');
        return double.TryParse(norm, NumberStyles.Float, Inv, out value) && double.IsFinite(value);
    }

    partial void OnSelectedReasonPresetChanged(string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
            ReasonTrip = value;
    }

    partial void OnToolfaceOffsetTextChanged(string value)
    {
        ToolfaceOffsetConfirmed = false;
        Revalidate();
    }

    partial void OnToolfaceOffsetConfirmedChanged(bool value) => Revalidate();
    partial void OnRunNameChanged(string value) => Revalidate();
    partial void OnReasonTripChanged(string value) => Revalidate();
    partial void OnBhaDescriptionChanged(string value) => Revalidate();
    partial void OnBitDiameterMmTextChanged(string value) => Revalidate();
    partial void OnStartMdTextChanged(string value) => Revalidate();
    partial void OnMkonecZtsTextChanged(string value) => Revalidate();
    partial void OnMkonecGkZtsTextChanged(string value) => Revalidate();
    partial void OnMkonecNdmTextChanged(string value) => Revalidate();
}
