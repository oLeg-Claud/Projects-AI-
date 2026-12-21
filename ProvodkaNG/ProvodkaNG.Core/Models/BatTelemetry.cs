namespace ProvodkaNG.Core.Models;

public enum BatStatus { Valid, Timeout, CrcError, Missing }

public readonly record struct BatReading(double Value, BatStatus Status)
{
    public BatReading WithStatus(BatStatus status) =>
        new(status == BatStatus.Valid ? Value : double.NaN, status);
}

/// <summary>ZBT-AMK read_BAT_data: error sentinels are not measurements.</summary>
public static class BatTelemetry
{
    public static BatReading Battery(double raw) => Decode(raw, 255, 254);
    public static BatReading Vibration(double raw) => Decode(raw, 63, 62);

    private static BatReading Decode(double raw, int timeout, int crc) => raw switch
    {
        var x when x == timeout => new(double.NaN, BatStatus.Timeout),
        var x when x == crc => new(double.NaN, BatStatus.CrcError),
        var x when !double.IsFinite(x) || x < 0 => new(double.NaN, BatStatus.Missing),
        _ => new(raw, BatStatus.Valid)
    };

    public static string StatusText(BatStatus status) => status switch
    {
        BatStatus.Timeout => "Таймаут BAT",
        BatStatus.CrcError => "Ошибка CRC BAT",
        BatStatus.Missing => "Н/Д",
        _ => "OK"
    };

    public static BatStatus ParseStatus(string? text, BatStatus fallback) => text switch
    {
        "Таймаут BAT" => BatStatus.Timeout,
        "Ошибка CRC BAT" => BatStatus.CrcError,
        "Н/Д" => BatStatus.Missing,
        "OK" => BatStatus.Valid,
        _ => fallback
    };
}
