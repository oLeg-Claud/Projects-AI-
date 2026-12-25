using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using ProvodkaNG.Core.Witsml;

namespace ProvodkaNG.Desktop.ViewModels;

/// <summary>
/// Validated output payload returned by CreateVisitDialog once all required
/// WITSML 1.4.1.1 well.xml and wellbore.xml fields are filled.
/// </summary>
public sealed record CreateVisitDialogResult(
    string RootDirectory,
    string FolderName,
    string FullProjectDirectory,
    WellPassport Well,
    WellborePassport Wellbore,
    IReadOnlyList<string> UpdatedWorkDirs);

/// <summary>
/// ViewModel for the modal "Создать заезд WITSML 1.4.1.1" dialog (modeled after example/CreateVisitVM).
/// Enforces validation of all required well.xml and wellbore.xml fields before the dialog can complete/close.
/// </summary>
public sealed partial class CreateVisitDialogViewModel : ObservableObject
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private bool _customFolderNameEdited;
    private bool _updatingAutoFolderName;

    public CreateVisitDialogViewModel(
        IEnumerable<string>? recentWorkDirs = null,
        double defaultRefHopNt = 46500.0,
        double defaultRefDipDeg = 71.0,
        double defaultRefDecDeg = 0.0,
        double defaultMeridianConvDeg = 0.0,
        double defaultRefAzOpDeg = 0.0,
        double defaultPlannedMdM = 3000.0,
        string? startupNotice = null)
    {
        StartupNotice = startupNotice ?? string.Empty;
        if (recentWorkDirs is not null)
        {
            foreach (string dir in recentWorkDirs)
            {
                if (!string.IsNullOrWhiteSpace(dir) &&
                    !WorkDirs.Contains(dir.Trim(), StringComparer.OrdinalIgnoreCase))
                {
                    WorkDirs.Add(dir.Trim());
                }
            }
        }

        if (WorkDirs.Count == 0)
        {
            string docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            string fallback = !string.IsNullOrWhiteSpace(docs)
                ? Path.Combine(docs, "ProvodkaNG")
                : Path.Combine(AppContext.BaseDirectory, "Projects");
            WorkDirs.Add(fallback);
        }

        RootDir = WorkDirs[0];
        SelectedWorkDir = WorkDirs[0];
        RefHopNtText = defaultRefHopNt.ToString("0.##", Inv);
        RefDipDegText = defaultRefDipDeg.ToString("0.###", Inv);
        RefDecDegText = defaultRefDecDeg.ToString("0.###", Inv);
        MeridianConvDegText = defaultMeridianConvDeg.ToString("0.###", Inv);
        RefAzOpDegText = defaultRefAzOpDeg.ToString("0.##", Inv);
        PlannedMdText = (defaultPlannedMdM > 0 ? defaultPlannedMdM : 3000.0).ToString("0.##", Inv);

        UpdateAutoFolderName();
        Revalidate();
    }

    public ObservableCollection<string> WorkDirs { get; } = new();

    public IReadOnlyList<string> WellboreStatusOptions { get; } =
    [
        "active",
        "drilling",
        "planned",
        "completed",
        "suspended",
        "abandoned"
    ];

    public IReadOnlyList<string> WellboreTypeOptions { get; } =
    [
        "initial",
        "sidetrack",
        "bypass",
        "redrill"
    ];

    // ==================== Placement (example/CreateVisitVD style) ====================
    [ObservableProperty] private string _rootDir = string.Empty;
    [ObservableProperty] private string? _selectedWorkDir;
    [ObservableProperty] private string _visitFolderName = string.Empty;
    [ObservableProperty] private string _fullPath = string.Empty;
    [ObservableProperty] private bool _isTargetOccupied;
    [ObservableProperty] private string _warningMessage = string.Empty;
    [ObservableProperty] private bool _confirmOverwrite;

    // ==================== well.xml fields ====================
    [ObservableProperty] private string _field = string.Empty;
    [ObservableProperty] private string _pad = string.Empty;
    [ObservableProperty] private string _wellName = string.Empty;
    [ObservableProperty] private string _country = "RU";
    [ObservableProperty] private string _timeZone = string.Empty;
    [ObservableProperty] private string _operatorName = string.Empty;
    [ObservableProperty] private string _region = string.Empty;
    [ObservableProperty] private string _altitudeText = "0";

    // ==================== wellbore.xml fields ====================
    [ObservableProperty] private string _wellboreName = string.Empty;
    [ObservableProperty] private string _wellboreStatus = "active";
    [ObservableProperty] private string _wellboreType = "initial";
    [ObservableProperty] private string _plannedMdText = "3000";
    [ObservableProperty] private string _refHopNtText = "46500";
    [ObservableProperty] private string _refDipDegText = "71";
    [ObservableProperty] private string _refDecDegText = "0";
    [ObservableProperty] private string _meridianConvDegText = "0";
    [ObservableProperty] private string _refAzOpDegText = "0";

    // ==================== Per-field validation messages ====================
    [ObservableProperty] private string _rootDirError = string.Empty;
    [ObservableProperty] private string _visitFolderNameError = string.Empty;
    [ObservableProperty] private string _fieldError = string.Empty;
    [ObservableProperty] private string _padError = string.Empty;
    [ObservableProperty] private string _wellNameError = string.Empty;
    [ObservableProperty] private string _countryError = string.Empty;
    [ObservableProperty] private string _timeZoneError = string.Empty;
    [ObservableProperty] private string _altitudeError = string.Empty;
    [ObservableProperty] private string _wellboreNameError = string.Empty;
    [ObservableProperty] private string _plannedMdError = string.Empty;
    [ObservableProperty] private string _refHopNtError = string.Empty;
    [ObservableProperty] private string _refDipDegError = string.Empty;
    [ObservableProperty] private string _refDecDegError = string.Empty;
    [ObservableProperty] private string _meridianConvDegError = string.Empty;
    [ObservableProperty] private string _refAzOpDegError = string.Empty;

    [ObservableProperty] private bool _areRequiredFieldsValid;
    [ObservableProperty] private bool _canCreate;
    [ObservableProperty] private string _validationSummary = string.Empty;
    [ObservableProperty] private string _closeBlockedMessage = string.Empty;
    [ObservableProperty] private string _startupNotice = string.Empty;

    public void AddWorkDir(string folder)
    {
        if (string.IsNullOrWhiteSpace(folder)) return;
        string trimmed = folder.Trim();
        int idx = -1;
        for (int i = 0; i < WorkDirs.Count; i++)
        {
            if (string.Equals(WorkDirs[i], trimmed, StringComparison.OrdinalIgnoreCase))
            {
                idx = i;
                break;
            }
        }

        if (idx > 0)
            WorkDirs.Move(idx, 0);
        else if (idx < 0)
            WorkDirs.Insert(0, trimmed);

        RootDir = trimmed;
        SelectedWorkDir = trimmed;
        Revalidate();
    }

    public void RemoveSelectedWorkDir()
    {
        if (string.IsNullOrWhiteSpace(RootDir)) return;
        string current = RootDir.Trim();
        for (int i = WorkDirs.Count - 1; i >= 0; i--)
        {
            if (string.Equals(WorkDirs[i], current, StringComparison.OrdinalIgnoreCase))
                WorkDirs.RemoveAt(i);
        }

        RootDir = WorkDirs.Count > 0 ? WorkDirs[0] : string.Empty;
        SelectedWorkDir = WorkDirs.Count > 0 ? WorkDirs[0] : null;
        Revalidate();
    }

    public void NotifyCloseBlocked()
    {
        Revalidate();
        CloseBlockedMessage = AreRequiredFieldsValid
            ? string.Empty
            : "Нельзя закрыть окно: заполните все обязательные поля well.xml и wellbore.xml (отмечены *).";
    }

    public bool TryBuildResult(out CreateVisitDialogResult? result)
    {
        Revalidate();
        if (!CanCreate)
        {
            CloseBlockedMessage = !AreRequiredFieldsValid
                ? "Заполните все обязательные поля well.xml и wellbore.xml перед созданием заезда."
                : "Целевая папка уже существует и не пуста — подтвердите перезапись или измените имя папки.";
            result = null;
            return false;
        }

        TryParseDouble(AltitudeText, out double altitude);
        TryParseDouble(PlannedMdText, out double plannedMd);
        TryParseDouble(RefHopNtText, out double refHop);
        TryParseDouble(RefDipDegText, out double refDip);
        TryParseDouble(RefDecDegText, out double refDec);
        TryParseDouble(MeridianConvDegText, out double merConv);
        TryParseDouble(RefAzOpDegText, out double refAzOp);

        AddWorkDir(RootDir);

        var well = new WellPassport
        {
            Field = Field.Trim(),
            Pad = Pad.Trim(),
            Name = WellName.Trim(),
            Country = Country.Trim(),
            TimeZone = TimeZone.Trim(),
            OperatorName = OperatorName.Trim(),
            Region = Region.Trim(),
            AltitudeM = altitude
        };

        var wellbore = new WellborePassport
        {
            Name = WellboreName.Trim(),
            Status = string.IsNullOrWhiteSpace(WellboreStatus) ? "active" : WellboreStatus.Trim(),
            WellboreType = string.IsNullOrWhiteSpace(WellboreType) ? "initial" : WellboreType.Trim(),
            PlannedMdM = plannedMd,
            RefHopNt = refHop,
            RefDipDeg = refDip,
            RefDecDeg = refDec,
            MeridianConvergenceDeg = merConv,
            RefAzOpDeg = refAzOp
        };

        string rootClean = RootDir.Trim();
        string folderClean = VisitFolderName.Trim();
        string fullDir = Path.Combine(rootClean, folderClean);

        result = new CreateVisitDialogResult(
            rootClean,
            folderClean,
            fullDir,
            well,
            wellbore,
            WorkDirs.ToList());
        return true;
    }

    public void Revalidate()
    {
        var missing = new List<string>();

        RootDirError = ValidateRootDir(RootDir);
        if (!string.IsNullOrEmpty(RootDirError)) missing.Add("папка размещения");

        VisitFolderNameError = ValidateFolderName(VisitFolderName);
        if (!string.IsNullOrEmpty(VisitFolderNameError)) missing.Add("имя папки заезда");

        // well.xml required fields
        FieldError = string.IsNullOrWhiteSpace(Field) ? "Обязательное поле well.xml (<field>)" : string.Empty;
        if (!string.IsNullOrEmpty(FieldError)) missing.Add("Месторождение");

        PadError = string.IsNullOrWhiteSpace(Pad) ? "Обязательное поле well.xml (куст)" : string.Empty;
        if (!string.IsNullOrEmpty(PadError)) missing.Add("Куст");

        WellNameError = string.IsNullOrWhiteSpace(WellName) ? "Обязательное поле well.xml (<name>)" : string.Empty;
        if (!string.IsNullOrEmpty(WellNameError)) missing.Add("Скважина");

        CountryError = string.IsNullOrWhiteSpace(Country) ? "Обязательное поле well.xml (<country>)" : string.Empty;
        if (!string.IsNullOrEmpty(CountryError)) missing.Add("Страна");

        TimeZoneError = WitsmlXmlSerializer.IsValidTimeZone(TimeZone)
            ? string.Empty
            : "Укажите стандартный часовой пояс скважины (Z или ±HH:MM, например +05:00)";
        if (!string.IsNullOrEmpty(TimeZoneError)) missing.Add("Часовой пояс скважины");

        AltitudeError = string.IsNullOrWhiteSpace(AltitudeText) || TryParseDouble(AltitudeText, out _)
            ? string.Empty
            : "Введите корректное число (м)";
        if (!string.IsNullOrEmpty(AltitudeError)) missing.Add("Альтитуда");

        // wellbore.xml required fields
        WellboreNameError = string.IsNullOrWhiteSpace(WellboreName) ? "Обязательное поле wellbore.xml (<name>)" : string.Empty;
        if (!string.IsNullOrEmpty(WellboreNameError)) missing.Add("Ствол");

        PlannedMdError = !TryParseDouble(PlannedMdText, out double md) || md <= 0 || md > 25000
            ? "Укажите проектный забой > 0 м"
            : string.Empty;
        if (!string.IsNullOrEmpty(PlannedMdError)) missing.Add("Проектный забой");

        RefHopNtError = !TryParseDouble(RefHopNtText, out double hop) || hop < 1000 || hop > 100000
            ? "Допустимый диапазон H_оп: 1000..100000 нТл"
            : string.Empty;
        if (!string.IsNullOrEmpty(RefHopNtError)) missing.Add("H_оп");

        RefDipDegError = !TryParseDouble(RefDipDegText, out double dip) || dip < -90 || dip > 90
            ? "Допустимый диапазон Dip: -90..90°"
            : string.Empty;
        if (!string.IsNullOrEmpty(RefDipDegError)) missing.Add("Dip");

        RefDecDegError = !TryParseDouble(RefDecDegText, out double dec) || dec < -180 || dec > 180
            ? "Допустимый диапазон Dec: -180..180°"
            : string.Empty;
        if (!string.IsNullOrEmpty(RefDecDegError)) missing.Add("Склонение");

        MeridianConvDegError = !TryParseDouble(MeridianConvDegText, out double conv) || conv < -45 || conv > 45
            ? "Допустимый диапазон: -45..45°"
            : string.Empty;
        if (!string.IsNullOrEmpty(MeridianConvDegError)) missing.Add("Сближение меридианов");

        RefAzOpDegError = !TryParseDouble(RefAzOpDegText, out double az) || az < 0 || az > 360
            ? "Допустимый диапазон: 0..360°"
            : string.Empty;
        if (!string.IsNullOrEmpty(RefAzOpDegError)) missing.Add("Аз. профиля");

        // Update preview path & occupied directory check
        if (string.IsNullOrEmpty(RootDirError) && string.IsNullOrEmpty(VisitFolderNameError))
        {
            string full = Path.Combine(RootDir.Trim(), VisitFolderName.Trim());
            FullPath = full;
            bool occupied = false;
            try
            {
                occupied = Directory.Exists(full) &&
                    (Directory.GetFiles(full).Length > 0 || Directory.GetDirectories(full).Length > 0);
            }
            catch
            {
                occupied = false;
            }

            IsTargetOccupied = occupied;
            WarningMessage = occupied
                ? "Внимание: целевая папка уже существует и содержит файлы. Подтвердите перезапись или измените имя папки."
                : string.Empty;
        }
        else
        {
            FullPath = string.IsNullOrWhiteSpace(RootDir) ? "—" : Path.Combine(RootDir.Trim(), VisitFolderName.Trim());
            IsTargetOccupied = false;
            WarningMessage = string.Empty;
        }

        if (!IsTargetOccupied)
            ConfirmOverwrite = false;

        AreRequiredFieldsValid = missing.Count == 0
            && !string.IsNullOrWhiteSpace(WellboreStatus)
            && !string.IsNullOrWhiteSpace(WellboreType);

        CanCreate = AreRequiredFieldsValid && (!IsTargetOccupied || ConfirmOverwrite);

        ValidationSummary = AreRequiredFieldsValid
            ? "Все обязательные поля well.xml и wellbore.xml заполнены корректно."
            : "Не заполнены или некорректны обязательные поля: " + string.Join(", ", missing);

        if (AreRequiredFieldsValid)
            CloseBlockedMessage = string.Empty;
    }

    private void UpdateAutoFolderName()
    {
        if (_customFolderNameEdited) return;
        _updatingAutoFolderName = true;
        try
        {
            VisitFolderName = WitsmlProjectStore.BuildProjectFolderName(Field, Pad, WellName, WellboreName);
        }
        finally
        {
            _updatingAutoFolderName = false;
        }
    }

    private static string ValidateRootDir(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return "Укажите корневую папку размещения заезда";

        string trimmed = path.Trim();
        if (trimmed.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
            return "Путь содержит недопустимые символы";

        if (!Path.IsPathRooted(trimmed))
            return "Укажите полный путь к папке";

        return string.Empty;
    }

    private static string ValidateFolderName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return "Укажите имя папки заезда";

        string trimmed = name.Trim();
        if (trimmed is "." or ".." || trimmed.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            return "Имя папки содержит недопустимые символы";

        return string.Empty;
    }

    private static bool TryParseDouble(string? text, out double value)
    {
        value = 0.0;
        if (string.IsNullOrWhiteSpace(text)) return false;
        string norm = text.Trim().Replace(',', '.');
        return double.TryParse(norm, NumberStyles.Float, Inv, out value) && double.IsFinite(value);
    }

    partial void OnRootDirChanged(string value) => Revalidate();

    partial void OnSelectedWorkDirChanged(string? value)
    {
        if (!string.IsNullOrWhiteSpace(value) && !string.Equals(RootDir, value, StringComparison.Ordinal))
            RootDir = value;
    }

    partial void OnVisitFolderNameChanged(string value)
    {
        if (!_updatingAutoFolderName)
            _customFolderNameEdited = true;
        Revalidate();
    }

    partial void OnFieldChanged(string value) { UpdateAutoFolderName(); Revalidate(); }
    partial void OnPadChanged(string value) { UpdateAutoFolderName(); Revalidate(); }
    partial void OnWellNameChanged(string value) { UpdateAutoFolderName(); Revalidate(); }
    partial void OnCountryChanged(string value) => Revalidate();
    partial void OnTimeZoneChanged(string value) => Revalidate();
    partial void OnAltitudeTextChanged(string value) => Revalidate();
    partial void OnWellboreNameChanged(string value) { UpdateAutoFolderName(); Revalidate(); }
    partial void OnWellboreStatusChanged(string value) => Revalidate();
    partial void OnWellboreTypeChanged(string value) => Revalidate();
    partial void OnPlannedMdTextChanged(string value) => Revalidate();
    partial void OnRefHopNtTextChanged(string value) => Revalidate();
    partial void OnRefDipDegTextChanged(string value) => Revalidate();
    partial void OnRefDecDegTextChanged(string value) => Revalidate();
    partial void OnMeridianConvDegTextChanged(string value) => Revalidate();
    partial void OnRefAzOpDegTextChanged(string value) => Revalidate();
    partial void OnConfirmOverwriteChanged(bool value) => Revalidate();
}
