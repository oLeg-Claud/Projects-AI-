using ProvodkaNG.Core.Native;

namespace ProvodkaNG.Core.Devices.DrillerPanel;

public enum DrillerPanelTransportMode
{
    Disabled = 0,
    Serial = 1,
    TcpConverter = 2
}

public enum DrillerPanelProtocolKind
{
    /// <summary>«Наш ПБ» — 4-byte packets [Addr, Hi, Lo, Checksum] + 0xFD end-of-burst marker + inter-frame delay.</summary>
    Nash4Byte = 0,

    /// <summary>«Сторонний ПБ» — 6-byte packets with GET_DISP_POS polling and response status verification.</summary>
    ThirdParty6Byte = 1
}

public sealed class DrillerPanelConfig
{
    public DrillerPanelTransportMode TransportMode { get; set; } = DrillerPanelTransportMode.Disabled;
    public DrillerPanelProtocolKind Protocol { get; set; } = DrillerPanelProtocolKind.Nash4Byte;
    public string SerialPortName { get; set; } = "COM3";
    public int BaudRate { get; set; } = 9600;
    public string TcpHost { get; set; } = "127.0.0.1";
    public int TcpPort { get; set; } = 4001;

    /// <summary>Inter-frame pause (ms) after 0xFD burst marker in 4-byte protocol.</summary>
    public int InterFrameDelayMs { get; set; } = 15;

    /// <summary>GET_DISP_POS poll period (ms) in 6-byte protocol.</summary>
    public int PollDisplayPosIntervalMs { get; set; } = 2000;

    public int ReconnectDelayMs { get; set; } = 2500;
}

public sealed record DrillerPanelDispatchItem(
    bool IsToolfaceOnly,
    double ToolfaceDeg,
    DspToolfaceChannel ToolfaceChannel,
    int ReliabilityPct,
    double ZuDeg,
    double AzimuthDeg,
    double GkZts,
    bool IsStaticMode,
    long EnqueuedTicks);

public sealed record DrillerPanelStatus(
    bool IsRunning,
    bool IsConnected,
    long TxPackets,
    long TxToolfacePackets,
    long RxResponses,
    double LastDeliveryLatencyMs,
    string DisplayPositionText,
    bool? LastResponseOk,
    string StatusText);
