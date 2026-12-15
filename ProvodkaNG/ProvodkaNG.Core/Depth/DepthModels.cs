using ProvodkaNG.Core.Witsml;

namespace ProvodkaNG.Core.Depth;

public enum DepthSourceKind
{
    Manual = 0,
    WitsLevel0 = 1,
    LeuzaTcp = 2,
    GeosensorTcp = 3
}

/// <summary>
/// Raw depth reading emitted by an IDepthProvider.
/// </summary>
public sealed record DepthReading(
    DepthSourceKind Source,
    double BottomHoleMdM,
    double BitMdM,
    DateTimeOffset TimestampUtc,
    string StatusText = "OK",
    DateTimeOffset? GtiTimestampUtc = null,
    DateTimeOffset? ReceivedUtc = null);

/// <summary>
/// Real-time depth values with "мертвые концы" (SensorOffsets) applied:
/// MD_sensor = max(0, MD_bit - L_offset).
/// </summary>
public sealed record SensorDepths(
    DepthSourceKind Source,
    double BottomHoleMdM,
    double BitMdM,
    double ZtsMdM,
    double GkZtsMdM,
    double NdmMdM,
    DateTimeOffset TimestampUtc,
    DateTimeOffset? GtiTimestampUtc = null,
    DateTimeOffset? ReceivedUtc = null)
{
    public static SensorDepths Compute(DepthReading reading, SensorOffsets offsets) =>
        new(
            reading.Source,
            Math.Max(0.0, reading.BottomHoleMdM),
            Math.Max(0.0, reading.BitMdM),
            Math.Max(0.0, reading.BitMdM - offsets.MkonecZtsM),
            Math.Max(0.0, reading.BitMdM - offsets.MkonecGkZtsM),
            Math.Max(0.0, reading.BitMdM - offsets.MkonecNdmM),
            reading.TimestampUtc, reading.GtiTimestampUtc, reading.ReceivedUtc);
}

/// <summary>
/// Abstraction for any physical or manual depth source (WITS Level 0, Leuza, Geosensor, Manual).
/// </summary>
public interface IDepthProvider : IDisposable
{
    DepthSourceKind Kind { get; }
    string DisplayName { get; }
    bool IsConnected { get; }
    DepthReading CurrentReading { get; }

    event EventHandler<DepthReading>? DepthUpdated;
    event EventHandler<string>? StatusChanged;

    Task StartAsync(CancellationToken ct = default);
    Task StopAsync();
}
