using ProvodkaNG.Core.Witsml;

namespace ProvodkaNG.Core.Depth;

/// <summary>
/// Unified Depth Dispatcher supporting hot-switching between WITS Level 0, Leuza, Geosensor, and Manual providers,
/// applying BHA sensor offsets ("мертвые концы") from bharun.xml, and gating depth-log recording to active drilling advance.
/// </summary>
public sealed class DepthDispatcher : IDisposable
{
    private readonly object _lock = new();
    private readonly Dictionary<DepthSourceKind, IDepthProvider> _providers;
    private IDepthProvider _activeProvider;
    private SensorOffsets _offsets = new();
    private SensorDepths _currentDepths;

    private double _lastLoggedBitMd = -1.0;

    /// <summary>Minimum forward bit advance (m) required to append a new depth-log row.</summary>
    public double MinDepthStepM { get; set; } = 0.1;

    /// <summary>Maximum allowed |BottomHoleMd - BitMd| (m) to treat bit as on-bottom drilling.</summary>
    public double DrillingToleranceM { get; set; } = 1.5;

    public DepthDispatcher()
    {
        ManualProvider = new ManualDepthProvider();
        WitsProvider = new WitsDepthProvider();
        LeuzaProvider = new LeuzaDepthProvider();
        GeosensorProvider = new GeosensorDepthProvider();

        _providers = new Dictionary<DepthSourceKind, IDepthProvider>
        {
            [DepthSourceKind.Manual] = ManualProvider,
            [DepthSourceKind.WitsLevel0] = WitsProvider,
            [DepthSourceKind.LeuzaTcp] = LeuzaProvider,
            [DepthSourceKind.GeosensorTcp] = GeosensorProvider
        };

        foreach (var p in _providers.Values)
        {
            p.DepthUpdated += OnProviderDepthUpdated;
            p.StatusChanged += OnProviderStatusChanged;
        }

        _activeProvider = ManualProvider;
        _currentDepths = SensorDepths.Compute(ManualProvider.CurrentReading, _offsets);
    }

    public ManualDepthProvider ManualProvider { get; }
    public WitsDepthProvider WitsProvider { get; }
    public LeuzaDepthProvider LeuzaProvider { get; }
    public GeosensorDepthProvider GeosensorProvider { get; }

    public DepthSourceKind ActiveSourceKind
    {
        get { lock (_lock) return _activeProvider.Kind; }
    }

    public IDepthProvider ActiveProvider
    {
        get { lock (_lock) return _activeProvider; }
    }

    public SensorOffsets Offsets
    {
        get { lock (_lock) return _offsets.Clone(); }
    }

    public SensorDepths CurrentDepths
    {
        get { lock (_lock) return _currentDepths; }
    }

    public event EventHandler<SensorDepths>? SensorDepthsUpdated;
    public event EventHandler<string>? StatusChanged;

    public void UpdateOffsets(SensorOffsets offsets)
    {
        SensorDepths updated;
        lock (_lock)
        {
            _offsets = offsets.Clone();
            updated = SensorDepths.Compute(_activeProvider.CurrentReading, _offsets);
            _currentDepths = updated;
        }
        SensorDepthsUpdated?.Invoke(this, updated);
    }

    /// <summary>
    /// Hot-switches the active depth provider without losing offsets or state.
    /// When switching to Manual, initializes Manual depth from current reading if manual is still at 0.
    /// </summary>
    public async Task SwitchSourceAsync(
        DepthSourceKind targetSource,
        string? host = null,
        int? port = null,
        bool autoConnectTcp = false,
        CancellationToken ct = default)
    {
        IDepthProvider previous;
        IDepthProvider next;
        SensorDepths currentSnapshot;

        lock (_lock)
        {
            previous = _activeProvider;
            next = _providers[targetSource];
            currentSnapshot = _currentDepths;
        }

        if (!ReferenceEquals(previous, next))
        {
            await previous.StopAsync().ConfigureAwait(false);
        }

        if (next is TcpDepthProviderBase tcp && !string.IsNullOrWhiteSpace(host) && port.HasValue)
        {
            tcp.ConfigureEndpoint(host, port.Value);
        }
        else if (next is ManualDepthProvider manual && manual.CurrentReading.BitMdM <= 0 && currentSnapshot.BitMdM > 0)
        {
            manual.SetExactDepths(currentSnapshot.BottomHoleMdM, currentSnapshot.BitMdM);
        }

        SensorDepths refreshed;
        lock (_lock)
        {
            _activeProvider = next;
            refreshed = SensorDepths.Compute(next.CurrentReading, _offsets);
            _currentDepths = refreshed;
        }

        SensorDepthsUpdated?.Invoke(this, refreshed);
        StatusChanged?.Invoke(this, $"Источник глубины: {next.DisplayName}");

        if (next is ManualDepthProvider || autoConnectTcp)
        {
            await next.StartAsync(ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Checks whether the current bit position qualifies for appending a new depth-log row:
    /// 1) Not in static mode (must be drilling);
    /// 2) Bit MD > 0 and has advanced forward by at least MinDepthStepM since last logged depth;
    /// 3) If BottomHoleMd > 0, |BottomHoleMd - BitMd| &lt;= DrillingToleranceM (bit is on bottom, not tripping).
    /// </summary>
    public bool TryConsumeDrillingAdvance(bool isStaticMode, out SensorDepths depths)
    {
        lock (_lock)
        {
            depths = _currentDepths;
            if (isStaticMode) return false;
            if (depths.BitMdM <= 0.0) return false;

            if (depths.BottomHoleMdM > 0.0 && Math.Abs(depths.BottomHoleMdM - depths.BitMdM) > DrillingToleranceM)
                return false;

            if (_lastLoggedBitMd >= 0.0 && (depths.BitMdM - _lastLoggedBitMd) < MinDepthStepM)
                return false;

            _lastLoggedBitMd = depths.BitMdM;
            return true;
        }
    }

    public void ResetDrillingTracker(double? initialBitMd = null)
    {
        lock (_lock)
        {
            _lastLoggedBitMd = initialBitMd.HasValue ? initialBitMd.Value : -1.0;
        }
    }

    private void OnProviderDepthUpdated(object? sender, DepthReading reading)
    {
        SensorDepths updated;
        lock (_lock)
        {
            // Strict isolation: ignore updates from non-active providers (e.g. blocks external overwrite in Manual mode)
            if (!ReferenceEquals(sender, _activeProvider))
                return;

            updated = SensorDepths.Compute(reading, _offsets);
            _currentDepths = updated;
        }
        SensorDepthsUpdated?.Invoke(this, updated);
    }

    private void OnProviderStatusChanged(object? sender, string message)
    {
        if (ReferenceEquals(sender, _activeProvider))
            StatusChanged?.Invoke(this, message);
    }

    public void Dispose()
    {
        foreach (var p in _providers.Values)
        {
            p.DepthUpdated -= OnProviderDepthUpdated;
            p.StatusChanged -= OnProviderStatusChanged;
            p.Dispose();
        }
    }
}
