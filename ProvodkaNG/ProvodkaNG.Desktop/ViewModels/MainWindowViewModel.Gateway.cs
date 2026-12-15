using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ProvodkaNG.Core.Devices.DrillerPanel;
using ProvodkaNG.Core.Models;
using ProvodkaNG.Core.Protocols.Wits;
using ProvodkaNG.Core.Transport;
using ProvodkaNG.Core.Witsml;
using ProvodkaNG.Desktop.Services;

namespace ProvodkaNG.Desktop.ViewModels;

public sealed record WitsModeOption(WitsTransportMode Mode, string DisplayName);
public sealed record WitsLengthUnitOption(WitsLengthUnit Unit, string DisplayName);
public sealed record WitsPressureUnitOption(WitsPressureUnit Unit, string DisplayName);
public sealed record WitsForceUnitOption(WitsForceUnit Unit, string DisplayName);
public sealed record DrillerTransportOption(DrillerPanelTransportMode Mode, string DisplayName);
public sealed record DrillerProtocolOption(DrillerPanelProtocolKind Protocol, string DisplayName);

public sealed partial class WitsChannelRowViewModel : ObservableObject
{
    public string InternalKey { get; }
    public string Description { get; }
    public WitsUnitKind UnitKind { get; }

    [ObservableProperty] private string _witsCode;
    [ObservableProperty] private double _customScale;
    [ObservableProperty] private double _customOffset;
    [ObservableProperty] private bool _enabled;

    public WitsChannelRowViewModel(WitsChannelMapItem item)
    {
        InternalKey = item.InternalKey;
        Description = item.Description;
        UnitKind = item.UnitKind;
        _witsCode = item.WitsCode;
        _customScale = item.CustomScale;
        _customOffset = item.CustomOffset;
        _enabled = item.Enabled;
    }

    public WitsChannelMapItem ToModel(int decimals = 2) => new()
    {
        InternalKey = InternalKey,
        WitsCode = WitsCode.Trim(),
        Description = Description,
        UnitKind = UnitKind,
        CustomScale = CustomScale,
        CustomOffset = CustomOffset,
        Decimals = decimals,
        Enabled = Enabled
    };
}

public sealed partial class MainWindowViewModel
{
    private readonly WitsGatewayService _witsGateway = new();
    private readonly DrillerPanelDriver _drillerPanel = new();
    private string _witsMappingFilePath = string.Empty;

    public WitsGatewayService WitsGateway => _witsGateway;
    public DrillerPanelDriver DrillerPanel => _drillerPanel;

    public IReadOnlyList<WitsModeOption> WitsModeOptions { get; } =
    [
        new(WitsTransportMode.TcpServer, "TCP-сервер (несколько клиентов)"),
        new(WitsTransportMode.TcpClient, "TCP-клиент (реконнект + watchdog)"),
        new(WitsTransportMode.Serial, "COM-порт (RS-232 / RS-485)")
    ];

    public IReadOnlyList<WitsLengthUnitOption> WitsLengthUnitOptions { get; } =
    [
        new(WitsLengthUnit.Meters, "Метры (м)"),
        new(WitsLengthUnit.Feet, "Футы (ft)")
    ];

    public IReadOnlyList<WitsPressureUnitOption> WitsPressureUnitOptions { get; } =
    [
        new(WitsPressureUnit.MPa, "МПа"),
        new(WitsPressureUnit.Atm, "атм"),
        new(WitsPressureUnit.Psi, "psi")
    ];

    public IReadOnlyList<WitsForceUnitOption> WitsForceUnitOptions { get; } =
    [
        new(WitsForceUnit.Tonnes, "Тонны (т)"),
        new(WitsForceUnit.KiloNewtons, "кН")
    ];

    public IReadOnlyList<DrillerTransportOption> DrillerTransportOptions { get; } =
    [
        new(DrillerPanelTransportMode.Serial, "COM-порт (RS-232 / RS-485)"),
        new(DrillerPanelTransportMode.TcpConverter, "Прозрачный TCP-конвертер")
    ];

    public IReadOnlyList<DrillerProtocolOption> DrillerProtocolOptions { get; } =
    [
        new(DrillerPanelProtocolKind.Nash4Byte, "«Наш ПБ» (4 байта + 0xFD)"),
        new(DrillerPanelProtocolKind.ThirdParty6Byte, "«Сторонний ПБ» (6 байт + GET_DISP_POS)")
    ];

    public ObservableCollection<string> AvailableSerialPorts { get; } = new();
    public ObservableCollection<WitsChannelRowViewModel> WitsMappingRows { get; } = new();

    // ==================== WITS LEVEL 0 GATEWAY STATE ====================
    [ObservableProperty] private WitsModeOption _selectedWitsMode = null!;
    [ObservableProperty] private string _witsHost = "0.0.0.0";
    [ObservableProperty] private int _witsPort = 5000;
    [ObservableProperty] private string _witsSerialPort = "COM2";
    [ObservableProperty] private int _witsBaudRate = 9600;
    [ObservableProperty] private bool _witsPriorityOtkEnabled = true;
    [ObservableProperty] private WitsLengthUnitOption _selectedWitsLengthUnit = null!;
    [ObservableProperty] private WitsPressureUnitOption _selectedWitsPressureUnit = null!;
    [ObservableProperty] private WitsForceUnitOption _selectedWitsForceUnit = null!;

    [ObservableProperty] private bool _isWitsGatewayRunning;
    [ObservableProperty] private string _witsGatewayStatusText = "WITS шлюз остановлен";
    [ObservableProperty] private long _witsTxPackets;
    [ObservableProperty] private long _witsPriorityOtkTxPackets;
    [ObservableProperty] private long _witsRxPackets;
    [ObservableProperty] private string _witsClockText = "ГТИ UTC —   Δ ПК − ГТИ —";
    [ObservableProperty] private int _witsConnectedClients;
    [ObservableProperty] private string _witsToggleButtonText = "Запустить WITS";

    // ==================== DRILLER PANEL STATE ====================
    [ObservableProperty] private DrillerTransportOption _selectedDrillerTransport = null!;
    [ObservableProperty] private DrillerProtocolOption _selectedDrillerProtocol = null!;
    [ObservableProperty] private string _drillerSerialPort = "COM3";
    [ObservableProperty] private int _drillerBaudRate = 9600;
    [ObservableProperty] private string _drillerTcpHost = "127.0.0.1";
    [ObservableProperty] private int _drillerTcpPort = 4001;
    [ObservableProperty] private int _drillerInterFrameDelayMs = 15;

    [ObservableProperty] private bool _isDrillerPanelRunning;
    [ObservableProperty] private string _drillerPanelStatusText = "Пульт бурильщика отключён";
    [ObservableProperty] private long _drillerTxPackets;
    [ObservableProperty] private long _drillerRxResponses;
    [ObservableProperty] private double _drillerLastLatencyMs;
    [ObservableProperty] private string _drillerDisplayPositionText = "—";
    [ObservableProperty] private string _drillerToggleButtonText = "Подключить ПБ";

    public bool IsWitsSerialMode => SelectedWitsMode?.Mode == WitsTransportMode.Serial;
    public bool IsWitsTcpMode => SelectedWitsMode?.Mode != WitsTransportMode.Serial;
    public bool IsDrillerSerialMode => SelectedDrillerTransport?.Mode == DrillerPanelTransportMode.Serial;
    public bool IsDrillerTcpMode => SelectedDrillerTransport?.Mode == DrillerPanelTransportMode.TcpConverter;
    public bool IsDrillerNashProtocol => SelectedDrillerProtocol?.Protocol == DrillerPanelProtocolKind.Nash4Byte;

    private void InitializeGatewaySubsystem()
    {
        SelectedWitsMode ??= WitsModeOptions[0];
        SelectedWitsLengthUnit ??= WitsLengthUnitOptions[0];
        SelectedWitsPressureUnit ??= WitsPressureUnitOptions[0];
        SelectedWitsForceUnit ??= WitsForceUnitOptions[0];
        SelectedDrillerTransport ??= DrillerTransportOptions[0];
        SelectedDrillerProtocol ??= DrillerProtocolOptions[0];

        string stateDir = !string.IsNullOrWhiteSpace(_stateFilePath)
            ? (Path.GetDirectoryName(_stateFilePath) ?? AppContext.BaseDirectory)
            : Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData) is { Length: > 0 } l ? l : AppContext.BaseDirectory,
                "ProvodkaNG");
        _witsMappingFilePath = Path.Combine(stateDir, "wits_mapping.json");

        var profile = _stateFilePath is not null
            ? WitsMappingProfile.LoadOrCreate(_witsMappingFilePath)
            : WitsMappingProfile.CreateDefault();
        profile.LengthUnit = SelectedWitsLengthUnit.Unit;
        profile.PressureUnit = SelectedWitsPressureUnit.Unit;
        profile.ForceUnit = SelectedWitsForceUnit.Unit;
        _depthDispatcher.WitsProvider.Profile = _witsGateway.Profile = profile;

        PopulateWitsMappingRows(profile);
        RefreshAvailableSerialPorts();

        _depthDispatcher.WitsProvider.PacketDecoded += OnWitsClockReceived;
        _witsGateway.PacketReceived += OnWitsInboundPacketReceived;
        _witsGateway.StatsChanged += OnWitsGatewayStatsChanged;
        _drillerPanel.StatusChanged += OnDrillerPanelStatusChanged;
    }

    private void ApplySavedGatewaySettings(AppSettingsDto s)
    {
        if (!string.IsNullOrWhiteSpace(s.WitsMode) &&
            Enum.TryParse<WitsTransportMode>(s.WitsMode, true, out var wm))
        {
            SelectedWitsMode = WitsModeOptions.FirstOrDefault(o => o.Mode == wm) ?? WitsModeOptions[0];
        }

        if (!string.IsNullOrWhiteSpace(s.WitsHost)) WitsHost = s.WitsHost;
        if (s.WitsPort > 0) WitsPort = s.WitsPort;
        if (!string.IsNullOrWhiteSpace(s.WitsSerialPort)) WitsSerialPort = s.WitsSerialPort;
        if (s.WitsBaudRate > 0) WitsBaudRate = s.WitsBaudRate;
        WitsPriorityOtkEnabled = s.WitsPriorityOtk;

        if (!string.IsNullOrWhiteSpace(s.WitsLengthUnit) && Enum.TryParse<WitsLengthUnit>(s.WitsLengthUnit, true, out var lu))
            SelectedWitsLengthUnit = WitsLengthUnitOptions.FirstOrDefault(o => o.Unit == lu) ?? WitsLengthUnitOptions[0];
        if (!string.IsNullOrWhiteSpace(s.WitsPressureUnit) && Enum.TryParse<WitsPressureUnit>(s.WitsPressureUnit, true, out var pu))
            SelectedWitsPressureUnit = WitsPressureUnitOptions.FirstOrDefault(o => o.Unit == pu) ?? WitsPressureUnitOptions[0];
        if (!string.IsNullOrWhiteSpace(s.WitsForceUnit) && Enum.TryParse<WitsForceUnit>(s.WitsForceUnit, true, out var fu))
            SelectedWitsForceUnit = WitsForceUnitOptions.FirstOrDefault(o => o.Unit == fu) ?? WitsForceUnitOptions[0];

        if (!string.IsNullOrWhiteSpace(s.DrillerPanelTransport) &&
            Enum.TryParse<DrillerPanelTransportMode>(s.DrillerPanelTransport, true, out var dt))
        {
            SelectedDrillerTransport = DrillerTransportOptions.FirstOrDefault(o => o.Mode == dt) ?? DrillerTransportOptions[0];
        }

        if (!string.IsNullOrWhiteSpace(s.DrillerPanelProtocol) &&
            Enum.TryParse<DrillerPanelProtocolKind>(s.DrillerPanelProtocol, true, out var dp))
        {
            SelectedDrillerProtocol = DrillerProtocolOptions.FirstOrDefault(o => o.Protocol == dp) ?? DrillerProtocolOptions[0];
        }

        if (!string.IsNullOrWhiteSpace(s.DrillerPanelSerialPort)) DrillerSerialPort = s.DrillerPanelSerialPort;
        if (s.DrillerPanelBaudRate > 0) DrillerBaudRate = s.DrillerPanelBaudRate;
        if (!string.IsNullOrWhiteSpace(s.DrillerPanelTcpHost)) DrillerTcpHost = s.DrillerPanelTcpHost;
        if (s.DrillerPanelTcpPort > 0) DrillerTcpPort = s.DrillerPanelTcpPort;
        if (s.DrillerPanelInterFrameMs >= 0) DrillerInterFrameDelayMs = s.DrillerPanelInterFrameMs;
    }

    private void PopulateGatewaySettings(AppSettingsDto dto)
    {
        dto.WitsMode = (SelectedWitsMode?.Mode ?? WitsTransportMode.TcpServer).ToString();
        dto.WitsHost = WitsHost;
        dto.WitsPort = WitsPort;
        dto.WitsSerialPort = WitsSerialPort;
        dto.WitsBaudRate = WitsBaudRate;
        dto.WitsPriorityOtk = WitsPriorityOtkEnabled;
        dto.WitsLengthUnit = (SelectedWitsLengthUnit?.Unit ?? WitsLengthUnit.Meters).ToString();
        dto.WitsPressureUnit = (SelectedWitsPressureUnit?.Unit ?? WitsPressureUnit.MPa).ToString();
        dto.WitsForceUnit = (SelectedWitsForceUnit?.Unit ?? WitsForceUnit.Tonnes).ToString();

        dto.DrillerPanelTransport = (SelectedDrillerTransport?.Mode ?? DrillerPanelTransportMode.Serial).ToString();
        dto.DrillerPanelProtocol = (SelectedDrillerProtocol?.Protocol ?? DrillerPanelProtocolKind.Nash4Byte).ToString();
        dto.DrillerPanelSerialPort = DrillerSerialPort;
        dto.DrillerPanelBaudRate = DrillerBaudRate;
        dto.DrillerPanelTcpHost = DrillerTcpHost;
        dto.DrillerPanelTcpPort = DrillerTcpPort;
        dto.DrillerPanelInterFrameMs = DrillerInterFrameDelayMs;
    }

    partial void OnSelectedWitsModeChanged(WitsModeOption value)
    {
        OnPropertyChanged(nameof(IsWitsSerialMode));
        OnPropertyChanged(nameof(IsWitsTcpMode));
        SaveSettingsIfReady();
    }

    partial void OnSelectedDrillerTransportChanged(DrillerTransportOption value)
    {
        OnPropertyChanged(nameof(IsDrillerSerialMode));
        OnPropertyChanged(nameof(IsDrillerTcpMode));
        SaveSettingsIfReady();
    }

    partial void OnSelectedDrillerProtocolChanged(DrillerProtocolOption value)
    {
        OnPropertyChanged(nameof(IsDrillerNashProtocol));
        SaveSettingsIfReady();
    }

    partial void OnSelectedWitsLengthUnitChanged(WitsLengthUnitOption value) => SyncWitsProfileUnits();
    partial void OnSelectedWitsPressureUnitChanged(WitsPressureUnitOption value) => SyncWitsProfileUnits();
    partial void OnSelectedWitsForceUnitChanged(WitsForceUnitOption value) => SyncWitsProfileUnits();

    private void SyncWitsProfileUnits()
    {
        var p = _witsGateway.Profile;
        if (SelectedWitsLengthUnit is not null) p.LengthUnit = SelectedWitsLengthUnit.Unit;
        if (SelectedWitsPressureUnit is not null) p.PressureUnit = SelectedWitsPressureUnit.Unit;
        if (SelectedWitsForceUnit is not null) p.ForceUnit = SelectedWitsForceUnit.Unit;
        SaveSettingsIfReady();
    }

    // ==================== ZERO-LATENCY DIRECT DSP HOOKS ====================

    /// <summary>
    /// Called DIRECTLY on the native DspCore callback thread BEFORE UI Dispatcher.Post.
    /// Guarantees &lt; 1 ms toolface forwarding to Driller Panel and priority WITS Level 0 queue.
    /// </summary>
    private void PublishToolfaceZeroLatency(ToolfaceReading reading)
    {
        _drillerPanel.PublishToolfaceZeroLatency(reading);
        _witsGateway.EnqueuePriorityToolface(reading, _depthDispatcher.CurrentDepths);
    }

    private void PublishFrameToRigGateway(FrameSnapshot frame)
    {
        _drillerPanel.PublishFrameSummary(frame);
        _witsGateway.EnqueueTelemetryFrame(frame, _depthDispatcher.CurrentDepths);
    }

    private void PublishStaticSurveyToWits(TrajectoryStationRecord station)
    {
        _witsGateway.EnqueueStaticSurvey(station);
    }

    // ==================== GATEWAY EVENT HANDLERS ====================

    private void OnWitsInboundPacketReceived(object? sender, WitsInboundPacket packet)
    {
        _depthDispatcher.WitsProvider.FeedDecodedPacket(packet);
    }

    private void OnWitsClockReceived(object? sender, WitsInboundPacket packet)
    {
        _archive?.ObserveWits(packet, _depthDispatcher.ActiveSourceKind);
        if (!packet.RawItems.ContainsKey("0105") && !packet.RawItems.ContainsKey("0106")
            && packet.BitMdM is null && packet.BottomHoleMdM is null) return;
        _dispatchToUi(() => WitsClockText = packet.PcMinusGti is { } delta
            ? $"ГТИ UTC {packet.GtiTimestampUtc:dd.MM.yyyy HH:mm:ss}   Δ ПК − ГТИ {delta.TotalSeconds:+0.000;-0.000;0.000} с"
            : "ГТИ UTC —   используется время приёма ПК");
    }

    private void OnWitsGatewayStatsChanged(object? sender, WitsGatewayStats stats)
    {
        _dispatchToUi(() =>
        {
            IsWitsGatewayRunning = stats.IsRunning;
            WitsGatewayStatusText = stats.StatusText;
            WitsTxPackets = stats.TxPackets;
            WitsPriorityOtkTxPackets = stats.TxPriorityOtkPackets;
            WitsRxPackets = stats.RxPackets;
            WitsConnectedClients = stats.ConnectedClients;
            WitsToggleButtonText = stats.IsRunning ? "Остановить WITS" : "Запустить WITS";
        });
    }

    private void OnDrillerPanelStatusChanged(object? sender, DrillerPanelStatus status)
    {
        _dispatchToUi(() =>
        {
            IsDrillerPanelRunning = status.IsRunning;
            DrillerPanelStatusText = status.StatusText;
            DrillerTxPackets = status.TxPackets;
            DrillerRxResponses = status.RxResponses;
            DrillerLastLatencyMs = status.LastDeliveryLatencyMs;
            DrillerDisplayPositionText = status.DisplayPositionText;
            DrillerToggleButtonText = status.IsRunning ? "Отключить ПБ" : "Подключить ПБ";
        });
    }

    // ==================== COMMANDS ====================

    [RelayCommand]
    private async Task ToggleWitsGatewayAsync()
    {
        if (IsWitsGatewayRunning)
        {
            await _witsGateway.StopAsync();
            AppendEventLog("WITS", "Шлюз WITS Level 0 остановлен.");
            return;
        }

        ApplyWitsMappingRowsToProfile(saveToDisk: false);
        var cfg = new WitsGatewayConfig
        {
            Mode = SelectedWitsMode?.Mode ?? WitsTransportMode.TcpServer,
            Host = WitsHost,
            Port = Math.Clamp(WitsPort, 1, 65535),
            SerialPortName = WitsSerialPort,
            SerialBaudRate = WitsBaudRate > 0 ? WitsBaudRate : 9600,
            PriorityToolfaceEnabled = WitsPriorityOtkEnabled
        };

        await _witsGateway.StartAsync(cfg);
        AppendEventLog("WITS", $"Запущен шлюз WITS Level 0 ({SelectedWitsMode?.DisplayName}).");
        SaveSettingsIfReady();
    }

    [RelayCommand]
    private async Task ToggleDrillerPanelAsync()
    {
        if (IsDrillerPanelRunning)
        {
            await _drillerPanel.StopAsync();
            AppendEventLog("ПУЛЬТ ПБ", "Драйвер Пульта Бурильщика остановлен.");
            return;
        }

        var cfg = new DrillerPanelConfig
        {
            TransportMode = SelectedDrillerTransport?.Mode ?? DrillerPanelTransportMode.Serial,
            Protocol = SelectedDrillerProtocol?.Protocol ?? DrillerPanelProtocolKind.Nash4Byte,
            SerialPortName = DrillerSerialPort,
            BaudRate = DrillerBaudRate > 0 ? DrillerBaudRate : 9600,
            TcpHost = DrillerTcpHost,
            TcpPort = Math.Clamp(DrillerTcpPort, 1, 65535),
            InterFrameDelayMs = Math.Clamp(DrillerInterFrameDelayMs, 0, 500)
        };

        await _drillerPanel.StartAsync(cfg);
        AppendEventLog("ПУЛЬТ ПБ", $"Запущен Пульт Бурильщика: {SelectedDrillerProtocol?.DisplayName} ({SelectedDrillerTransport?.DisplayName}).");
        SaveSettingsIfReady();
    }

    [RelayCommand]
    private void SaveWitsMappingProfile()
    {
        ApplyWitsMappingRowsToProfile(saveToDisk: true);
        AppendEventLog("WITS", $"Таблица кодов WITS сохранена ({Path.GetFileName(_witsMappingFilePath)}).");
        StatusBanner = $"Карта WITS сохранена: {_witsMappingFilePath}";
    }

    [RelayCommand]
    private void ResetWitsMappingProfile()
    {
        var def = WitsMappingProfile.CreateDefault();
        def.LengthUnit = SelectedWitsLengthUnit?.Unit ?? WitsLengthUnit.Meters;
        def.PressureUnit = SelectedWitsPressureUnit?.Unit ?? WitsPressureUnit.MPa;
        def.ForceUnit = SelectedWitsForceUnit?.Unit ?? WitsForceUnit.Tonnes;
        _depthDispatcher.WitsProvider.Profile = _witsGateway.Profile = def;
        PopulateWitsMappingRows(def);
        if (!string.IsNullOrWhiteSpace(_witsMappingFilePath) && _stateFilePath is not null)
            def.Save(_witsMappingFilePath);

        AppendEventLog("WITS", "Карта кодов WITS сброшена к стандартной WitsCodesMWD.");
    }

    [RelayCommand]
    private void RefreshAvailableSerialPorts()
    {
        AvailableSerialPorts.Clear();
        foreach (string port in NativeSerialTransport.ListAvailablePorts())
            AvailableSerialPorts.Add(port);
    }

    [RelayCommand]
    private void SendTestWitsServiceEvent()
    {
        if (!IsWitsGatewayRunning)
        {
            StatusBanner = "Сначала запустите шлюз WITS Level 0.";
            return;
        }
        _witsGateway.EnqueueServiceEvent(BitMdM > 0 ? BitMdM : null, "PROVODKA NG TEST EVENT");
        AppendEventLog("WITS", "Отправлено тестовое сервисное событие Record 09.");
    }

    private void PopulateWitsMappingRows(WitsMappingProfile profile)
    {
        WitsMappingRows.Clear();
        foreach (var ch in profile.Channels)
            WitsMappingRows.Add(new WitsChannelRowViewModel(ch));
    }

    private void ApplyWitsMappingRowsToProfile(bool saveToDisk)
    {
        var current = _witsGateway.Profile;
        var decimalsByKey = current.Channels.ToDictionary(c => c.InternalKey, c => c.Decimals, StringComparer.OrdinalIgnoreCase);

        var updated = new WitsMappingProfile
        {
            LengthUnit = SelectedWitsLengthUnit?.Unit ?? WitsLengthUnit.Meters,
            PressureUnit = SelectedWitsPressureUnit?.Unit ?? WitsPressureUnit.MPa,
            ForceUnit = SelectedWitsForceUnit?.Unit ?? WitsForceUnit.Tonnes,
            Channels = WitsMappingRows
                .Select(r => r.ToModel(decimalsByKey.TryGetValue(r.InternalKey, out int dec) ? dec : 2))
                .ToList()
        };

        _depthDispatcher.WitsProvider.Profile = _witsGateway.Profile = updated;
        if (saveToDisk && !string.IsNullOrWhiteSpace(_witsMappingFilePath))
            updated.Save(_witsMappingFilePath);
    }

    private void DisposeGatewaySubsystem()
    {
        _depthDispatcher.WitsProvider.PacketDecoded -= OnWitsClockReceived;
        _witsGateway.PacketReceived -= OnWitsInboundPacketReceived;
        _witsGateway.StatsChanged -= OnWitsGatewayStatsChanged;
        _drillerPanel.StatusChanged -= OnDrillerPanelStatusChanged;
        _witsGateway.Dispose();
        _drillerPanel.Dispose();
    }
}
