using System.Text;
using System.Text.Json;

namespace ProvodkaNG.Core.Protocols.Wits;

public enum WitsTransportMode
{
    Disabled = 0,
    TcpServer = 1,
    TcpClient = 2,
    Serial = 3
}

public enum WitsUnitKind
{
    None = 0,
    Length = 1,   // internal: m  -> m or ft
    Pressure = 2, // internal: MPa -> MPa, atm, or psi
    Force = 3     // internal: t (metric ton-force) -> t or kN
}

public enum WitsLengthUnit { Meters = 0, Feet = 1 }
public enum WitsPressureUnit { MPa = 0, Atm = 1, Psi = 2 }
public enum WitsForceUnit { Tonnes = 0, KiloNewtons = 1 }

/// <summary>
/// Single mapping entry between an internal telemetry parameter key and a 4-digit WITS Level 0 code
/// (Record 01 drilling, Record 07 inclinometry/OTK, Record 08 MWD/LWD logging, Record 09 service events).
/// </summary>
public sealed class WitsChannelMapItem
{
    public string InternalKey { get; set; } = string.Empty;
    public string WitsCode { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public WitsUnitKind UnitKind { get; set; } = WitsUnitKind.None;
    public double CustomScale { get; set; } = 1.0;
    public double CustomOffset { get; set; } = 0.0;
    public int Decimals { get; set; } = 2;
    public bool Enabled { get; set; } = true;
}

/// <summary>
/// Editable JSON-backed WITS Level 0 channel mapping &amp; unit conversion profile (based on legacy WitsCodesMWD).
/// </summary>
public sealed class WitsMappingProfile
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public int MappingVersion { get; set; }
    public WitsLengthUnit LengthUnit { get; set; } = WitsLengthUnit.Meters;
    public WitsPressureUnit PressureUnit { get; set; } = WitsPressureUnit.MPa;
    public WitsForceUnit ForceUnit { get; set; } = WitsForceUnit.Tonnes;
    public List<WitsChannelMapItem> Channels { get; set; } = new();

    public static WitsMappingProfile CreateDefault() => new()
    {
        MappingVersion = 2,
        LengthUnit = WitsLengthUnit.Meters,
        PressureUnit = WitsPressureUnit.MPa,
        ForceUnit = WitsForceUnit.Tonnes,
        Channels =
        [
            // Record 01 — Drilling / Rig Surface (mostly inbound from GTI station)
            new() { InternalKey = "BottomHoleMd", WitsCode = "0110", Description = "Глубина забоя (MD)", UnitKind = WitsUnitKind.Length, Decimals = 2 },
            new() { InternalKey = "BitMd",        WitsCode = "0108", Description = "Положение долота (MD)", UnitKind = WitsUnitKind.Length, Decimals = 2 },
            new() { InternalKey = "SurfaceWob",   WitsCode = "0117", Description = "Нагрузка на долото (WOB)", UnitKind = WitsUnitKind.Force, Decimals = 2 },
            new() { InternalKey = "SurfaceTrq",   WitsCode = "0118", Description = "Крутящий момент", UnitKind = WitsUnitKind.None, Decimals = 2 },
            new() { InternalKey = "SurfaceRpm",   WitsCode = "0120", Description = "Обороты ротора", UnitKind = WitsUnitKind.None, Decimals = 0 },
            new() { InternalKey = "SurfacePress", WitsCode = "0121", Description = "Давление на стояке", UnitKind = WitsUnitKind.Pressure, Decimals = 2 },

            // Record 07 — Directional / Inclinometry & Priority Toolface
            new() { InternalKey = "SurveyMd",     WitsCode = "0708", Description = "Глубина замера ЗТС (MD)", UnitKind = WitsUnitKind.Length, Decimals = 2 },
            new() { InternalKey = "ZuZts",        WitsCode = "0713", Description = "Зенитный угол ЗТС (ЗУ)", UnitKind = WitsUnitKind.None, Decimals = 2 },
            new() { InternalKey = "AzTrueZts",    WitsCode = "0714", Description = "Азимут истинный ЗТС", UnitKind = WitsUnitKind.None, Decimals = 2 },
            new() { InternalKey = "AzMagZts",     WitsCode = "0715", Description = "Азимут магнитный ЗТС", UnitKind = WitsUnitKind.None, Decimals = 2 },
            new() { InternalKey = "OtkGrav",      WitsCode = "0716", Description = "Отклонитель гравитационный (GTF)", UnitKind = WitsUnitKind.None, Decimals = 1 },
            new() { InternalKey = "OtkMag",       WitsCode = "0717", Description = "Отклонитель магнитный (MTF)", UnitKind = WitsUnitKind.None, Decimals = 1 },
            new() { InternalKey = "GTotal",       WitsCode = "0718", Description = "Суммарное ускорение G_total", UnitKind = WitsUnitKind.None, Decimals = 4 },
            new() { InternalKey = "HTotal",       WitsCode = "0719", Description = "Напряжённость поля H_total", UnitKind = WitsUnitKind.None, Decimals = 1 },
            new() { InternalKey = "DipCalc",      WitsCode = "0720", Description = "Угол наклонения Dip", UnitKind = WitsUnitKind.None, Decimals = 2 },

            // Record 08 — MWD / LWD Formation & Downhole Sensors (ZTS + NDM)
            new() { InternalKey = "GkMd",         WitsCode = "0808", Description = "Глубина датчика ГК (MD)", UnitKind = WitsUnitKind.Length, Decimals = 2 },
            new() { InternalKey = "GkZts",        WitsCode = "0810", Description = "Гамма-каротаж ЗТС", UnitKind = WitsUnitKind.None, Decimals = 2 },
            new() { InternalKey = "TempZts",      WitsCode = "0811", Description = "Температура ЗТС", UnitKind = WitsUnitKind.None, Decimals = 1 },
            new() { InternalKey = "VibrZts",      WitsCode = "0812", Description = "Вибрация ЗТС", UnitKind = WitsUnitKind.None, Decimals = 0 },
            new() { InternalKey = "VoltZts",      WitsCode = "0813", Description = "Напряжение питания ЗТС", UnitKind = WitsUnitKind.None, Decimals = 2 },
            new() { InternalKey = "BatteryPct",   WitsCode = "0814", Description = "Заряд батареи ЗТС (%)", UnitKind = WitsUnitKind.None, Decimals = 0 },
            new() { InternalKey = "RpmZts",       WitsCode = "0815", Description = "Обороты забойного двигателя / ЗТС", UnitKind = WitsUnitKind.None, Decimals = 0 },
            new() { InternalKey = "ZuNdm",        WitsCode = "0820", Description = "Зенитный угол НДМ", UnitKind = WitsUnitKind.None, Decimals = 2 },
            new() { InternalKey = "GkUpNdm",      WitsCode = "0821", Description = "ГК верхний НДМ", UnitKind = WitsUnitKind.None, Decimals = 2 },
            new() { InternalKey = "GkDnNdm",      WitsCode = "0822", Description = "ГК нижний НДМ", UnitKind = WitsUnitKind.None, Decimals = 2 },
            new() { InternalKey = "WobNdm",       WitsCode = "0823", Description = "Нагрузка на долото НДМ (WOB)", UnitKind = WitsUnitKind.Force, Decimals = 2 },
            new() { InternalKey = "TorqueNdm",    WitsCode = "0824", Description = "Момент НДМ", UnitKind = WitsUnitKind.None, Decimals = 2 },
            new() { InternalKey = "PressNdm",     WitsCode = "0825", Description = "Давление НДМ", UnitKind = WitsUnitKind.Pressure, Decimals = 2 },

            // Record 09 — Service Events / Messages
            new() { InternalKey = "EventMd",      WitsCode = "0908", Description = "Глубина события (MD)", UnitKind = WitsUnitKind.Length, Decimals = 2 },
            new() { InternalKey = "EventText",    WitsCode = "0910", Description = "Сервисное сообщение", UnitKind = WitsUnitKind.None, Decimals = 0 }
        ]
    };

    public WitsChannelMapItem? FindByInternalKey(string key) =>
        Channels.FirstOrDefault(c => c.Enabled && string.Equals(c.InternalKey, key, StringComparison.OrdinalIgnoreCase));

    public WitsChannelMapItem? FindByWitsCode(string code) =>
        Channels.FirstOrDefault(c => c.Enabled && string.Equals(c.WitsCode, code, StringComparison.Ordinal));

    public double ConvertOutgoing(double internalValue, WitsChannelMapItem map)
    {
        double factor = GetUnitFactorFromInternal(map.UnitKind);
        return (internalValue * factor) * map.CustomScale + map.CustomOffset;
    }

    public double ConvertIncoming(double externalValue, WitsChannelMapItem map)
    {
        double scale = Math.Abs(map.CustomScale) > 1e-12 ? map.CustomScale : 1.0;
        double unscaled = (externalValue - map.CustomOffset) / scale;
        double factor = GetUnitFactorFromInternal(map.UnitKind);
        return Math.Abs(factor) > 1e-12 ? unscaled / factor : unscaled;
    }

    public double GetUnitFactorFromInternal(WitsUnitKind kind) => kind switch
    {
        WitsUnitKind.Length => LengthUnit == WitsLengthUnit.Feet ? 3.280839895013123 : 1.0,
        WitsUnitKind.Pressure => PressureUnit switch
        {
            WitsPressureUnit.Atm => 9.869232667160128,
            WitsPressureUnit.Psi => 145.03773773,
            _ => 1.0
        },
        WitsUnitKind.Force => ForceUnit == WitsForceUnit.KiloNewtons ? 9.80665 : 1.0,
        _ => 1.0
    };

    public static WitsMappingProfile LoadOrCreate(string filePath)
    {
        try
        {
            if (File.Exists(filePath))
            {
                string json = File.ReadAllText(filePath, Encoding.UTF8);
                var loaded = JsonSerializer.Deserialize<WitsMappingProfile>(json, JsonOptions);
                if (loaded is not null && loaded.Channels.Count > 0)
                {
                    if (loaded.MappingVersion < 2)
                    {
                        var hole = loaded.Channels.FirstOrDefault(c => c.InternalKey == "BottomHoleMd");
                        var bit = loaded.Channels.FirstOrDefault(c => c.InternalKey == "BitMd");
                        if (hole?.WitsCode == "0108" && bit?.WitsCode == "0110")
                        {
                            hole.WitsCode = "0110";
                            bit.WitsCode = "0108";
                            try { loaded.Save(filePath); }
                            catch (IOException) { /* Read-only profile still works in memory. */ }
                            catch (UnauthorizedAccessException) { }
                        }
                    }
                    return loaded;
                }
            }
        }
        catch
        {
            // Fall back to default profile if file is corrupted
        }

        var def = CreateDefault();
        def.Save(filePath);
        return def;
    }

    public void Save(string filePath)
    {
        string? dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        MappingVersion = Math.Max(2, MappingVersion);
        string tmp = filePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(this, JsonOptions), new UTF8Encoding(false));
        File.Move(tmp, filePath, overwrite: true);
    }
}

public sealed record WitsInboundPacket(
    DateTimeOffset ReceivedUtc,
    string RawFrame,
    IReadOnlyDictionary<string, string> RawItems,
    double? BottomHoleMdM,
    double? BitMdM,
    DateTimeOffset? GtiTimestampUtc = null)
{
    public Guid ClockId { get; init; }
    public int ClockSegment { get; init; }
    public TimeSpan? PcMinusGti => ReceivedUtc - GtiTimestampUtc;
    public DateTimeOffset DepthTimeUtc { get; init; } = ReceivedUtc;
}

// One instance per connection. The smallest recent difference includes the
// clock offset and irreducible transport delay, filtering out late arrivals.
public sealed class WitsClock
{
    private readonly Queue<TimeSpan> _recent = new();
    private readonly Guid _id = Guid.NewGuid();
    private int _segment;
    private DateTimeOffset? _lastGti;

    public WitsInboundPacket Align(WitsInboundPacket packet)
    {
        packet = packet with { ClockId = _id, ClockSegment = _segment };
        if (packet.GtiTimestampUtc is not { } gti) return packet;
        var delta = packet.ReceivedUtc - gti;
        if (gti < _lastGti || (_recent.Count > 0 && (delta - _recent.Last()).Duration() > TimeSpan.FromSeconds(5)))
        {
            _recent.Clear();
            packet = packet with { ClockSegment = ++_segment };
        }
        _lastGti = gti;
        _recent.Enqueue(delta);
        if (_recent.Count > 32) _recent.Dequeue();
        return packet with { DepthTimeUtc = gti + _recent.Min() };
    }
}

public sealed class WitsGatewayConfig
{
    public WitsTransportMode Mode { get; set; } = WitsTransportMode.TcpServer;
    public string Host { get; set; } = "127.0.0.1";
    public int Port { get; set; } = 5000;
    public string SerialPortName { get; set; } = "COM2";
    public int SerialBaudRate { get; set; } = 9600;
    public int WatchdogTimeoutSec { get; set; } = 30;
    public int ReconnectDelayMs { get; set; } = 3000;
    public bool PriorityToolfaceEnabled { get; set; } = true;
}

public sealed record WitsGatewayStats(
    bool IsRunning,
    bool IsConnected,
    int ConnectedClients,
    long TxPackets,
    long TxPriorityOtkPackets,
    long RxPackets,
    string StatusText);
