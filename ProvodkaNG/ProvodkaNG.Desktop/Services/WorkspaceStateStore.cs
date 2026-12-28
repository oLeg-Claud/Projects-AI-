using System.Text.Json;
using System.Text.Json.Serialization;

namespace ProvodkaNG.Desktop.Services;

public sealed class WorkspaceStateDto
{
    public int Version { get; set; } = 2;
    public WindowPlacementDto? Window { get; set; }
    public AppSettingsDto? Settings { get; set; }
    public string? ActiveLayoutPreset { get; set; }
    public List<string>? CurrentMeasurementColumnIds { get; set; }
    public DockNodeDto? DockLayout { get; set; }
    public List<DockFloatingWindowDto>? FloatingWindows { get; set; }
    public Dictionary<string, DockLayoutPresetDto>? LayoutPresets { get; set; }
}

public sealed class DockLayoutPresetDto
{
    // A named plan is independent of temporary panel closures in the session snapshot.
    public bool HasFullPlan { get; set; }
    public List<string>? CurrentMeasurementColumnIds { get; set; }
    public DockNodeDto? DockLayout { get; set; }
    public List<DockFloatingWindowDto>? FloatingWindows { get; set; }
}

public sealed class WindowPlacementDto
{
    public int? Left { get; set; }
    public int? Top { get; set; }
    public double Width { get; set; } = 1500;
    public double Height { get; set; } = 920;
    public bool IsMaximized { get; set; }
}

public sealed class AppSettingsDto
{
    public bool IsDarkTheme { get; set; } = true;
    public bool AutoCheckUpdates { get; set; } = true;
    public string? ThemeMode { get; set; }
    public string? DockTheme { get; set; }
    public int FormatId { get; set; } = 1;
    public int GainIndex { get; set; } = 0;
    public double CarrierFreqHz { get; set; } = 5.0;
    public int Ncod { get; set; } = 0;
    public bool FrameMaxSearch { get; set; }
    public int DcpThreshold { get; set; } = 55;
    public int AzimuthMethodMode { get; set; } = 0;
    public int BitForecastModelMode { get; set; } = 0;
    public int RmContextMode { get; set; } = 0;
    public bool FieldDiagnosticsEnabled { get; set; } = true;
    public bool CorrectorEnabled { get; set; } = true;
    public bool EnableStepTrack { get; set; } = true;
    public int RateModeIndex { get; set; } = 0;
    public int AdcFilterCode { get; set; } = 3;
    public int McuLpfModeCode { get; set; } = 0;
    public int InputMuxCode { get; set; } = 0x89;

    // Oscilloscope display preferences
    public string? OscSweepMode { get; set; }
    public string? OscDisplayUnit { get; set; }
    public string? OscCoupling { get; set; }
    public bool OscShowRaw { get; set; } = true;
    public bool OscShowFiltered { get; set; } = true;
    public bool OscShowGrid { get; set; } = true;
    public bool OscDivideByPga { get; set; } = true;
    public int OscWindowLength { get; set; } = 1024;
    public double OscManualRangeVolts { get; set; } = 0.0;

    // Spectrum & Spectrogram display preferences
    public string? SpecDisplayMode { get; set; }
    public string? SpecSignalSource { get; set; }
    public string? SpecPalette { get; set; }
    public int SpecFftSize { get; set; } = 512;
    public double SpecMaxFreqHz { get; set; } = 65.0;
    public double SpecFloorDb { get; set; } = -80.0;
    public int SpecHistoryRows { get; set; } = 240;
    public bool SpecShowGrid { get; set; } = true;
    public bool SpecPeakHold { get; set; } = false;

    // Toolface (Отклонитель) display preferences
    public string? ToolfaceChannelFilter { get; set; }
    public string? ToolfaceAngleFormat { get; set; }
    public int ToolfaceHistoryLength { get; set; } = 6;
    public bool ToolfaceHistoryMatchChannel { get; set; } = false;
    public bool ToolfaceTargetEnabled { get; set; } = false;
    public double ToolfaceTargetDeg { get; set; } = 0.0;
    public double ToolfaceToleranceDeg { get; set; } = 15.0;
    public bool ToolfaceShowCrosshairs { get; set; } = true;
    public bool ToolfaceShowMetrics { get; set; } = true;
    public bool ToolfaceIgnoreLowRel { get; set; } = false;

    // WITSML Project, Depth Dispatcher, and Outbox preferences
    public string? LastProjectPath { get; set; }
    public int ActiveRunNumber { get; set; } = 1;
    public string? DepthSource { get; set; }
    public double DepthStepDz { get; set; } = 1.0;
    public string? DepthRemoteHost { get; set; }
    public int DepthRemotePort { get; set; } = 5000;
    public string? WitsmlServerUrl { get; set; }
    public bool LogChartIsDepthMode { get; set; } = true;
    public List<string>? RecentProjectDirs { get; set; }

    // Phase 3: Rig Gateway (WITS Level 0 + Driller Panel)
    public string? WitsMode { get; set; }
    public string? WitsHost { get; set; }
    public int WitsPort { get; set; } = 5000;
    public string? WitsSerialPort { get; set; }
    public int WitsBaudRate { get; set; } = 9600;
    public bool WitsPriorityOtk { get; set; } = true;
    public string? WitsLengthUnit { get; set; }
    public string? WitsPressureUnit { get; set; }
    public string? WitsForceUnit { get; set; }

    public string? DrillerPanelTransport { get; set; }
    public string? DrillerPanelProtocol { get; set; }
    public string? DrillerPanelSerialPort { get; set; }
    public int DrillerPanelBaudRate { get; set; } = 9600;
    public string? DrillerPanelTcpHost { get; set; }
    public int DrillerPanelTcpPort { get; set; } = 4001;
    public int DrillerPanelInterFrameMs { get; set; } = 15;
}

public sealed class DockNodeDto
{
    public string Kind { get; set; } = string.Empty; // "Proportional", "ToolDock", "DocumentDock", "Panel"
    public string Id { get; set; } = string.Empty;
    public double Proportion { get; set; } = double.NaN;
    public string? Orientation { get; set; } // "Horizontal" / "Vertical"
    public string? Alignment { get; set; }   // "Left" / "Right" / "Top" / "Bottom" / "Unset"
    public string? ActiveId { get; set; }
    public List<DockNodeDto>? Children { get; set; }
    public List<string>? LeftPinnedIds { get; set; }
    public List<string>? RightPinnedIds { get; set; }
    public List<string>? TopPinnedIds { get; set; }
    public List<string>? BottomPinnedIds { get; set; }
    public List<string>? ClosedPanelIds { get; set; }
    public Dictionary<string, string>? ClosedPinnedEdges { get; set; }
    public Dictionary<string, DockPinnedBoundsDto>? PinnedBounds { get; set; }
    public Dictionary<string, DockLastAnchorDto>? LastDockedAnchors { get; set; }
}

public sealed class DockLastAnchorDto
{
    public string ToolDockId { get; set; } = string.Empty;
    public string? Alignment { get; set; }
    public double Proportion { get; set; } = double.NaN;
    public int IndexInToolDock { get; set; }
    public List<string>? TabOrderIds { get; set; }
    public bool IsDocumentDock { get; set; }
    public List<DockSlotAnchorDto>? Ancestors { get; set; }
}

public sealed class DockSlotAnchorDto
{
    public string ContainerId { get; set; } = string.Empty;
    public string? ContainerOrientation { get; set; }
    public string ChildId { get; set; } = string.Empty;
    public double ChildProportion { get; set; } = double.NaN;
    public string? ChildOrientation { get; set; }
    public int LogicalIndex { get; set; }
    public string? PreviousSiblingId { get; set; }
    public string? NextSiblingId { get; set; }
    public Dictionary<string, double>? SiblingProportionsById { get; set; }
}

public sealed class DockPinnedBoundsDto
{
    public double X { get; set; }
    public double Y { get; set; }
    public double Width { get; set; }
    public double Height { get; set; }
}

public sealed class DockFloatingWindowDto
{
    public string? Id { get; set; }
    public string? Title { get; set; }
    public double X { get; set; }
    public double Y { get; set; }
    public double Width { get; set; } = 420;
    public double Height { get; set; } = 360;
    public bool Topmost { get; set; }
    public DockNodeDto? Content { get; set; }
}

/// <summary>
/// Atomic JSON persistence for MainWindow placement, Dock Manager layout, and user DSP/USO settings.
/// Stored under %LocalAppData%/ProvodkaNG/workspace_state.json (or XDG equivalent on Linux/macOS).
/// </summary>
public static class WorkspaceStateStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public static string DefaultFilePath
    {
        get
        {
            string root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrWhiteSpace(root))
                root = AppContext.BaseDirectory;
            return Path.Combine(root, "ProvodkaNG", "workspace_state.json");
        }
    }

    public static WorkspaceStateDto? Load(string? filePath = null)
    {
        string path = string.IsNullOrWhiteSpace(filePath) ? DefaultFilePath : filePath;
        try
        {
            if (!File.Exists(path))
                return null;

            string json = File.ReadAllText(path);
            if (string.IsNullOrWhiteSpace(json))
                return null;

            return JsonSerializer.Deserialize<WorkspaceStateDto>(json, JsonOptions);
        }
        catch
        {
            return null;
        }
    }

    public static void Save(WorkspaceStateDto state, string? filePath = null)
    {
        ArgumentNullException.ThrowIfNull(state);
        string path = string.IsNullOrWhiteSpace(filePath) ? DefaultFilePath : filePath;
        try
        {
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrWhiteSpace(dir))
                Directory.CreateDirectory(dir);

            string json = JsonSerializer.Serialize(state, JsonOptions);
            string tmpPath = path + ".tmp";
            File.WriteAllText(tmpPath, json);
            File.Move(tmpPath, path, overwrite: true);
        }
        catch
        {
            // Never crash application shutdown on disk/permission errors.
        }
    }
}
