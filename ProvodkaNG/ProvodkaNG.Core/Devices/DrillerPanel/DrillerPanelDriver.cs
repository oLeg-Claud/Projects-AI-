using System.Diagnostics;
using System.Globalization;
using System.Threading.Channels;
using ProvodkaNG.Core.Models;
using ProvodkaNG.Core.Native;
using ProvodkaNG.Core.Transport;

namespace ProvodkaNG.Core.Devices.DrillerPanel;

/// <summary>
/// High-priority Zero-Latency Driller Panel driver.
/// Accepts toolface updates directly on the native DspCore callback thread (bypassing UI Dispatcher)
/// and dispatches packets in &lt; 1 ms over COM (RS-232/RS-485) or transparent TCP converter.
/// </summary>
public sealed class DrillerPanelDriver : IDisposable
{
    private readonly Func<DrillerPanelConfig, IByteTransport>? _customTransportFactory;
    private readonly object _configLock = new();
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    private DrillerPanelConfig _config = new();
    private Channel<DrillerPanelDispatchItem> _fastChannel = CreateFastChannel();
    private CancellationTokenSource? _cts;
    private Task? _workerTask;
    private IByteTransport? _activeTransport;

    private volatile bool _isRunning;
    private volatile bool _isConnected;
    private long _txPackets;
    private long _txToolfacePackets;
    private long _rxResponses;
    private double _lastDeliveryLatencyMs;
    private string _displayPositionText = "—";
    private bool? _lastResponseOk;
    private string _statusText = "Пульт бурильщика отключён";

    // Cached secondary frame metrics so OTK updates carry latest context when needed
    private double _lastZuDeg;
    private double _lastAzimuthDeg;
    private double _lastGkZts;
    private bool _lastIsStatic;

    public DrillerPanelDriver(Func<DrillerPanelConfig, IByteTransport>? customTransportFactory = null)
    {
        _customTransportFactory = customTransportFactory;
    }

    public event EventHandler<DrillerPanelStatus>? StatusChanged;

    public DrillerPanelConfig Config
    {
        get { lock (_configLock) return _config; }
    }

    public DrillerPanelStatus CurrentStatus => new(
        _isRunning,
        _isConnected,
        Interlocked.Read(ref _txPackets),
        Interlocked.Read(ref _txToolfacePackets),
        Interlocked.Read(ref _rxResponses),
        Volatile.Read(ref _lastDeliveryLatencyMs),
        _displayPositionText,
        _lastResponseOk,
        _statusText);

    public async Task StartAsync(DrillerPanelConfig config, CancellationToken ct = default)
    {
        await StopAsync().ConfigureAwait(false);

        lock (_configLock)
            _config = config;

        if (config.TransportMode == DrillerPanelTransportMode.Disabled)
        {
            UpdateStatus("Пульт бурильщика отключён");
            return;
        }

        _fastChannel = CreateFastChannel();
        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _isRunning = true;
        _isConnected = false;
        _lastResponseOk = null;
        _displayPositionText = "—";

        var token = _cts.Token;
        _workerTask = Task.Run(() => RunDriverLoopAsync(config, token), token);
    }

    public async Task StopAsync()
    {
        _isRunning = false;
        _isConnected = false;

        var cts = _cts;
        var task = _workerTask;
        _cts = null;
        _workerTask = null;

        if (cts is not null)
        {
            try { cts.Cancel(); } catch { }
        }

        // Interrupt pending I/O. The worker's finally owns disposal.
        if (_activeTransport is { } transport)
        {
            try { await transport.CloseAsync().ConfigureAwait(false); } catch { }
        }

        if (task is not null)
        {
            try { await task.ConfigureAwait(false); } catch { }
        }

        cts?.Dispose();
        UpdateStatus("Пульт бурильщика остановлен");
    }

    /// <summary>
    /// Zero-Latency direct channel entry point: invoked directly from native C++ DspCore OnToolface callback
    /// BEFORE any UI Dispatcher.Post. Non-blocking O(1) enqueue with DropOldest semantics.
    /// </summary>
    public bool PublishToolfaceZeroLatency(ToolfaceReading reading)
    {
        if (!_isRunning) return false;
        if (!ToolfaceCorrection.IsMeasured(reading.AngleDeg)) return false;

        var item = new DrillerPanelDispatchItem(
            IsToolfaceOnly: true,
            ToolfaceDeg: reading.AngleDeg,
            ToolfaceChannel: reading.Channel,
            ReliabilityPct: reading.ReliabilityPct,
            ZuDeg: Volatile.Read(ref _lastZuDeg),
            AzimuthDeg: Volatile.Read(ref _lastAzimuthDeg),
            GkZts: Volatile.Read(ref _lastGkZts),
            IsStaticMode: _lastIsStatic,
            EnqueuedTicks: Stopwatch.GetTimestamp());

        return _fastChannel.Writer.TryWrite(item);
    }

    /// <summary>
    /// Publishes full frame context (ZU, Azimuth, GK, Static mode) to the Driller Panel.
    /// </summary>
    public bool PublishFrameSummary(FrameSnapshot frame)
    {
        double az = frame.AzTrueDeg > -9000.0 ? frame.AzTrueDeg
            : frame.AzKorrDeg > -9000.0 ? frame.AzKorrDeg
            : frame.AzRawDeg;

        Volatile.Write(ref _lastZuDeg, frame.ZuDeg);
        Volatile.Write(ref _lastAzimuthDeg, az);
        Volatile.Write(ref _lastGkZts, frame.GkZts);
        _lastIsStatic = frame.IsStaticMode;

        if (!_isRunning) return false;

        // A missing angle is not 0° ("up"). Static toolface uses the supported
        // gravity/toolface address, as in the direct priority protocol.
        bool stat = frame.IsStaticMode && ToolfaceCorrection.IsMeasured(frame.OtkStatDeg);
        bool grav = ToolfaceCorrection.IsMeasured(frame.OtkGravDeg);
        double otk = stat ? frame.OtkStatDeg : grav ? frame.OtkGravDeg : frame.OtkMagDeg;
        var ch = stat ? DspToolfaceChannel.Static : grav ? DspToolfaceChannel.Gravity : DspToolfaceChannel.Magnetic;

        var item = new DrillerPanelDispatchItem(
            IsToolfaceOnly: false,
            ToolfaceDeg: otk,
            ToolfaceChannel: ch,
            ReliabilityPct: frame.SyncCorrPct,
            ZuDeg: frame.ZuDeg,
            AzimuthDeg: az,
            GkZts: frame.GkZts,
            IsStaticMode: frame.IsStaticMode,
            EnqueuedTicks: Stopwatch.GetTimestamp());

        return _fastChannel.Writer.TryWrite(item);
    }

    private async Task RunDriverLoopAsync(DrillerPanelConfig cfg, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            IByteTransport transport = CreateTransport(cfg);
            _activeTransport = transport;

            try
            {
                string protoName = cfg.Protocol == DrillerPanelProtocolKind.Nash4Byte ? "Наш ПБ (4Б)" : "Сторонний ПБ (6Б)";
                UpdateStatus($"ПБ [{protoName}]: подключение {transport.EndpointLabel}...");
                await transport.OpenAsync(ct).ConfigureAwait(false);
                _isConnected = true;
                UpdateStatus($"ПБ [{protoName}]: подключено ({transport.EndpointLabel})");

                using var linkCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var txTask = RunTxLoopAsync(transport, cfg, linkCts.Token);
                var pollTask = cfg.Protocol == DrillerPanelProtocolKind.ThirdParty6Byte
                    ? RunThirdPartyPollAndRxLoopAsync(transport, cfg, linkCts.Token)
                    : Task.Delay(Timeout.Infinite, linkCts.Token);

                await Task.WhenAny(txTask, pollTask).ConfigureAwait(false);
                linkCts.Cancel();
                try { await Task.WhenAll(txTask, pollTask).ConfigureAwait(false); } catch { }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _isConnected = false;
                UpdateStatus($"ПБ ошибка ({transport.EndpointLabel}): {ex.Message}");
            }
            finally
            {
                _isConnected = false;
                try { await transport.CloseAsync().ConfigureAwait(false); } catch { }
                transport.Dispose();
                if (ReferenceEquals(_activeTransport, transport))
                    _activeTransport = null;
            }

            if (ct.IsCancellationRequested) break;
            try { await Task.Delay(Math.Max(200, cfg.ReconnectDelayMs), ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
        }
    }

    private async Task RunTxLoopAsync(IByteTransport transport, DrillerPanelConfig cfg, CancellationToken ct)
    {
        var reader = _fastChannel.Reader;
        while (await reader.WaitToReadAsync(ct).ConfigureAwait(false))
        {
            while (reader.TryRead(out DrillerPanelDispatchItem? item))
            {
                if (cfg.Protocol == DrillerPanelProtocolKind.Nash4Byte)
                {
                    byte[] burst = item.IsToolfaceOnly
                        ? Nash4ByteProtocol.BuildToolfaceBurst(item)
                        : Nash4ByteProtocol.BuildFullFrameBurst(item);

                    await WriteSerializedAsync(transport, burst, ct).ConfigureAwait(false);
                    RecordDeliveryMetrics(item);

                    if (cfg.InterFrameDelayMs > 0)
                        await Task.Delay(cfg.InterFrameDelayMs, ct).ConfigureAwait(false);
                }
                else
                {
                    if (ToolfaceCorrection.IsMeasured(item.ToolfaceDeg))
                    {
                        byte[] otkFrame = ThirdParty6ByteProtocol.BuildToolfaceFrame(item);
                        await WriteSerializedAsync(transport, otkFrame, ct).ConfigureAwait(false);
                        RecordDeliveryMetrics(item);
                    }

                    if (!item.IsToolfaceOnly)
                    {
                        byte[] dirFrame = ThirdParty6ByteProtocol.BuildDirectionalFrame(item.ZuDeg, item.AzimuthDeg);
                        await WriteSerializedAsync(transport, dirFrame, ct).ConfigureAwait(false);
                        Interlocked.Increment(ref _txPackets);
                    }
                }
            }
        }
    }

    private async Task RunThirdPartyPollAndRxLoopAsync(IByteTransport transport, DrillerPanelConfig cfg, CancellationToken ct)
    {
        var rxTask = RunThirdPartyRxLoopAsync(transport, ct);
        int pollMs = Math.Clamp(cfg.PollDisplayPosIntervalMs, 250, 30000);
        byte[] getDispPos = ThirdParty6ByteProtocol.BuildGetDispPosFrame();

        while (!ct.IsCancellationRequested)
        {
            await WriteSerializedAsync(transport, getDispPos, ct).ConfigureAwait(false);
            Interlocked.Increment(ref _txPackets);
            EmitStatus();

            await Task.Delay(pollMs, ct).ConfigureAwait(false);
        }

        await rxTask.ConfigureAwait(false);
    }

    private async Task WriteSerializedAsync(IByteTransport transport, byte[] payload, CancellationToken ct)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await transport.WriteAsync(payload, 0, payload.Length, ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private async Task RunThirdPartyRxLoopAsync(IByteTransport transport, CancellationToken ct)
    {
        byte[] readBuf = new byte[128];
        var acc = new List<byte>(64);

        while (!ct.IsCancellationRequested)
        {
            int n = await transport.ReadAsync(readBuf, 0, readBuf.Length, ct).ConfigureAwait(false);
            if (n < 0) break;
            if (n == 0)
            {
                if (Config.TransportMode == DrillerPanelTransportMode.TcpConverter)
                    break;
                await Task.Delay(15, ct).ConfigureAwait(false);
                continue;
            }

            for (int i = 0; i < n; i++)
                acc.Add(readBuf[i]);

            DrainThirdPartyResponses(acc);
        }
    }

    /// <summary>
    /// Synchronous response parser kept outside async methods for strict C# 12.0 compatibility.
    /// </summary>
    private void DrainThirdPartyResponses(List<byte> acc)
    {
        while (acc.Count >= 6)
        {
            var span = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(acc);
            if (ThirdParty6ByteProtocol.TryParse6ByteResponse(span, out byte cmd, out ushort data16, out bool ok))
            {
                Interlocked.Increment(ref _rxResponses);
                _lastResponseOk = ok;
                if (cmd == ThirdParty6ByteProtocol.CmdGetDispPos)
                {
                    double deg = data16 / 10.0;
                    _displayPositionText = ok
                        ? $"{deg.ToString("F1", CultureInfo.InvariantCulture)}° (OK)"
                        : $"{deg.ToString("F1", CultureInfo.InvariantCulture)}° (ERR)";
                }
                EmitStatus();
                acc.RemoveRange(0, 6);
            }
            else
            {
                acc.RemoveAt(0);
            }
        }
    }

    private void RecordDeliveryMetrics(DrillerPanelDispatchItem item)
    {
        double latencyMs = (Stopwatch.GetTimestamp() - item.EnqueuedTicks) * 1000.0 / Stopwatch.Frequency;
        Volatile.Write(ref _lastDeliveryLatencyMs, Math.Round(latencyMs, 3));
        Interlocked.Increment(ref _txPackets);
        if (item.IsToolfaceOnly)
            Interlocked.Increment(ref _txToolfacePackets);
        EmitStatus();
    }

    private IByteTransport CreateTransport(DrillerPanelConfig cfg)
    {
        if (_customTransportFactory is not null)
            return _customTransportFactory(cfg);

        return cfg.TransportMode == DrillerPanelTransportMode.TcpConverter
            ? new TcpByteTransport(cfg.TcpHost, cfg.TcpPort)
            : new NativeSerialTransport(cfg.SerialPortName, cfg.BaudRate);
    }

    private void UpdateStatus(string text)
    {
        _statusText = text;
        EmitStatus();
    }

    private void EmitStatus() => StatusChanged?.Invoke(this, CurrentStatus);

    private static Channel<DrillerPanelDispatchItem> CreateFastChannel() =>
        Channel.CreateBounded<DrillerPanelDispatchItem>(new BoundedChannelOptions(32)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });

    public void Dispose()
    {
        try { _cts?.Cancel(); } catch { }
        try { _activeTransport?.Dispose(); } catch { }
        try { _writeLock.Dispose(); } catch { }
        _cts?.Dispose();
    }
}
