using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Channels;
using ProvodkaNG.Core.Depth;
using ProvodkaNG.Core.Models;
using ProvodkaNG.Core.Transport;
using ProvodkaNG.Core.Witsml;

namespace ProvodkaNG.Core.Protocols.Wits;

/// <summary>
/// Bidirectional WITS Level 0 Rig Gateway supporting:
/// - Multi-client asynchronous TCP Server (TcpListener)
/// - Reconnecting TCP Client with watchdog timer
/// - COM / RS-232 / RS-485 Serial transport (NativeSerialTransport)
/// - Dual non-blocking Channels: Priority OTK channel always drains BEFORE regular telemetry frames.
/// </summary>
public sealed class WitsGatewayService : IDisposable
{
    private readonly Func<WitsGatewayConfig, IByteTransport>? _customTransportFactory;
    private readonly object _configLock = new();
    private readonly ConcurrentDictionary<Guid, TcpClientSession> _serverClients = new();

    private WitsGatewayConfig _config = new();
    private WitsMappingProfile _profile = WitsMappingProfile.CreateDefault();

    private Channel<string> _priorityChannel = CreateBoundedChannel(64);
    private Channel<string> _normalChannel = CreateBoundedChannel(256);
    private SemaphoreSlim _txSignal = new(0);

    private CancellationTokenSource? _cts;
    private Task? _workerTask;
    private TcpListener? _listener;
    private IByteTransport? _activeTransport;

    private volatile bool _isRunning;
    private volatile bool _isConnected;
    private long _txPackets;
    private long _txPriorityOtkPackets;
    private long _rxPackets;
    private string _statusText = "WITS шлюз остановлен";
    private long _lastRxTickMs;

    public WitsGatewayService(Func<WitsGatewayConfig, IByteTransport>? customTransportFactory = null)
    {
        _customTransportFactory = customTransportFactory;
    }

    public event EventHandler<WitsInboundPacket>? PacketReceived;
    public event EventHandler<WitsGatewayStats>? StatsChanged;

    public WitsMappingProfile Profile
    {
        get { lock (_configLock) return _profile; }
        set { lock (_configLock) _profile = value ?? WitsMappingProfile.CreateDefault(); }
    }

    public WitsGatewayConfig Config
    {
        get { lock (_configLock) return _config; }
    }

    public int ActualListeningPort { get; private set; }

    public WitsGatewayStats CurrentStats => new(
        _isRunning,
        _isConnected,
        _serverClients.Count,
        Interlocked.Read(ref _txPackets),
        Interlocked.Read(ref _txPriorityOtkPackets),
        Interlocked.Read(ref _rxPackets),
        _statusText);

    public async Task StartAsync(WitsGatewayConfig config, CancellationToken ct = default)
    {
        await StopAsync().ConfigureAwait(false);

        lock (_configLock)
            _config = config;

        if (config.Mode == WitsTransportMode.Disabled)
        {
            UpdateStatus("WITS шлюз отключён");
            return;
        }

        _priorityChannel = CreateBoundedChannel(64);
        _normalChannel = CreateBoundedChannel(256);
        var oldSignal = Interlocked.Exchange(ref _txSignal, new SemaphoreSlim(0));
        oldSignal.Dispose();
        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _isRunning = true;
        _isConnected = false;
        ActualListeningPort = config.Port;

        _workerTask = config.Mode switch
        {
            WitsTransportMode.TcpServer => RunTcpServerAsync(config, _cts.Token),
            WitsTransportMode.TcpClient => RunSingleTransportLoopAsync(config, _cts.Token),
            WitsTransportMode.Serial => RunSingleTransportLoopAsync(config, _cts.Token),
            _ => Task.CompletedTask
        };
    }

    public async Task StopAsync()
    {
        _isRunning = false;
        _isConnected = false;

        var cts = _cts;
        var task = _workerTask;
        _cts = null;
        _workerTask = null;

        try { _listener?.Stop(); } catch { }
        _listener = null;

        if (cts is not null)
        {
            try { cts.Cancel(); } catch { }
        }

        foreach (var kv in _serverClients)
        {
            if (_serverClients.TryRemove(kv.Key, out var session))
                session.Dispose();
        }

        // Interrupt pending I/O without racing disposal; RunSingleTransportLoopAsync's finally owns Dispose().
        if (_activeTransport is { } transport)
        {
            try { await transport.CloseAsync().ConfigureAwait(false); } catch { }
        }

        if (task is not null)
        {
            try { await task.ConfigureAwait(false); } catch { }
        }

        cts?.Dispose();
        UpdateStatus("WITS шлюз остановлен");
    }

    /// <summary>
    /// Priority zero-latency toolface routing: called directly from native DspCore OnToolface callback
    /// without waiting for UI thread or full frame completion.
    /// </summary>
    public bool EnqueuePriorityToolface(ToolfaceReading reading, SensorDepths? depths)
    {
        if (!_isRunning) return false;
        if (!Config.PriorityToolfaceEnabled) return false;
        if (!ToolfaceCorrection.IsMeasured(reading.AngleDeg)) return false;

        string packet = WitsCodec.BuildPriorityToolfacePacket(reading, depths, Profile);
        if (string.IsNullOrEmpty(packet)) return false;

        if (_priorityChannel.Writer.TryWrite(packet))
        {
            SignalTx();
            return true;
        }
        return false;
    }

    /// <summary>
    /// Enqueues a complete MWD/LWD telemetry frame (Record 07 + Record 08) into the normal channel.
    /// </summary>
    public bool EnqueueTelemetryFrame(FrameSnapshot frame, SensorDepths? depths)
    {
        if (!_isRunning) return false;
        string packet = WitsCodec.BuildTelemetryFramePacket(frame, depths, Profile);
        if (!string.IsNullOrEmpty(packet) && _normalChannel.Writer.TryWrite(packet))
        {
            SignalTx();
            return true;
        }
        return false;
    }

    /// <summary>
    /// Enqueues an approved static survey station (Record 07) into the normal channel.
    /// </summary>
    public bool EnqueueStaticSurvey(TrajectoryStationRecord station)
    {
        if (!_isRunning) return false;
        string packet = WitsCodec.BuildStaticSurveyPacket(station, Profile);
        if (!string.IsNullOrEmpty(packet) && _normalChannel.Writer.TryWrite(packet))
        {
            SignalTx();
            return true;
        }
        return false;
    }

    /// <summary>
    /// Enqueues a service event message (Record 09) into the normal channel.
    /// </summary>
    public bool EnqueueServiceEvent(double? mdM, string message)
    {
        if (!_isRunning) return false;
        string packet = WitsCodec.BuildServiceEventPacket(mdM, message, Profile);
        if (!string.IsNullOrEmpty(packet) && _normalChannel.Writer.TryWrite(packet))
        {
            SignalTx();
            return true;
        }
        return false;
    }

    /// <summary>
    /// Enqueues a raw WITS frame directly (priority or normal).
    /// </summary>
    public bool EnqueueRawPacket(string witsPacket, bool highPriority = false)
    {
        if (!_isRunning || string.IsNullOrWhiteSpace(witsPacket)) return false;
        bool written = highPriority
            ? _priorityChannel.Writer.TryWrite(witsPacket)
            : _normalChannel.Writer.TryWrite(witsPacket);
        if (written) SignalTx();
        return written;
    }

    private void SignalTx()
    {
        try { _txSignal.Release(); } catch (ObjectDisposedException) { }
    }

    // ==================== TCP SERVER (MULTI-CLIENT) ====================

    private async Task RunTcpServerAsync(WitsGatewayConfig cfg, CancellationToken ct)
    {
        try
        {
            IPAddress bindAddr = string.IsNullOrWhiteSpace(cfg.Host) || cfg.Host == "0.0.0.0"
                ? IPAddress.Any
                : (IPAddress.TryParse(cfg.Host, out var parsed) ? parsed : IPAddress.Any);

            _listener = new TcpListener(bindAddr, Math.Clamp(cfg.Port, 0, 65535));
            _listener.Start();
            ActualListeningPort = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _isConnected = true;
            UpdateStatus($"WITS TCP-сервер слушает порт {ActualListeningPort}");

            var txTask = RunServerTxLoopAsync(ct);

            while (!ct.IsCancellationRequested)
            {
                TcpClient client = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                client.NoDelay = true;
                Guid id = Guid.NewGuid();
                var session = new TcpClientSession(id, client);
                _serverClients[id] = session;
                UpdateStatus($"WITS TCP-сервер :{ActualListeningPort} (клиентов: {_serverClients.Count})");
                _ = Task.Run(() => RunServerClientRxAsync(session, ct), ct);
            }

            await txTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Expected on stop
        }
        catch (ObjectDisposedException)
        {
            // Listener stopped
        }
        catch (Exception ex)
        {
            UpdateStatus($"WITS TCP-сервер ошибка: {ex.Message}");
        }
        finally
        {
            _isConnected = false;
            try { _listener?.Stop(); } catch { }
        }
    }

    private async Task RunServerClientRxAsync(TcpClientSession session, CancellationToken ct)
    {
        byte[] buf = new byte[2048];
        var sb = new StringBuilder(1024);
        var clock = new WitsClock();

        try
        {
            NetworkStream stream = session.Client.GetStream();
            while (!ct.IsCancellationRequested)
            {
                int read = await stream.ReadAsync(buf.AsMemory(), ct).ConfigureAwait(false);
                if (read <= 0) break;

                Interlocked.Exchange(ref _lastRxTickMs, Environment.TickCount64);
                sb.Append(Encoding.ASCII.GetString(buf, 0, read));
                ExtractAndDispatchInbound(sb, clock);
            }
        }
        catch
        {
            // Client disconnected
        }
        finally
        {
            if (_serverClients.TryRemove(session.Id, out _))
                session.Dispose();

            if (_isRunning)
                UpdateStatus($"WITS TCP-сервер :{ActualListeningPort} (клиентов: {_serverClients.Count})");
        }
    }

    private async Task RunServerTxLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var (packet, isPriority) = await ReadNextOutboundPacketAsync(ct).ConfigureAwait(false);
            if (packet is null) break;

            byte[] bytes = Encoding.ASCII.GetBytes(packet);
            bool sentAny = false;

            foreach (var kv in _serverClients)
            {
                if (!kv.Value.Client.Connected)
                {
                    if (_serverClients.TryRemove(kv.Key, out var dead))
                        dead.Dispose();
                    continue;
                }

                try
                {
                    await kv.Value.WriteAsync(bytes, ct).ConfigureAwait(false);
                    sentAny = true;
                }
                catch
                {
                    if (_serverClients.TryRemove(kv.Key, out var broken))
                        broken.Dispose();
                }
            }

            if (sentAny)
            {
                Interlocked.Increment(ref _txPackets);
                if (isPriority) Interlocked.Increment(ref _txPriorityOtkPackets);
                EmitStats();
            }
        }
    }

    // ==================== TCP CLIENT / SERIAL LOOP WITH WATCHDOG & RECONNECT ====================

    private async Task RunSingleTransportLoopAsync(WitsGatewayConfig cfg, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            IByteTransport transport = CreateSingleTransport(cfg);
            _activeTransport = transport;

            try
            {
                UpdateStatus($"WITS подключение: {transport.EndpointLabel}...");
                await transport.OpenAsync(ct).ConfigureAwait(false);
                _isConnected = true;
                Interlocked.Exchange(ref _lastRxTickMs, Environment.TickCount64);
                UpdateStatus($"WITS подключён: {transport.EndpointLabel}");

                using var linkCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var rxTask = RunSingleRxAsync(transport, linkCts.Token);
                var txTask = RunSingleTxAsync(transport, linkCts.Token);
                var wdTask = cfg.Mode == WitsTransportMode.TcpClient && cfg.WatchdogTimeoutSec > 0
                    ? RunWatchdogAsync(cfg.WatchdogTimeoutSec, linkCts)
                    : Task.Delay(Timeout.Infinite, linkCts.Token);

                await Task.WhenAny(rxTask, txTask, wdTask).ConfigureAwait(false);
                linkCts.Cancel();
                try { await Task.WhenAll(rxTask, txTask).ConfigureAwait(false); } catch { }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _isConnected = false;
                UpdateStatus($"WITS ошибка ({transport.EndpointLabel}): {ex.Message}");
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

    private IByteTransport CreateSingleTransport(WitsGatewayConfig cfg)
    {
        if (_customTransportFactory is not null)
            return _customTransportFactory(cfg);

        return cfg.Mode == WitsTransportMode.Serial
            ? new NativeSerialTransport(cfg.SerialPortName, cfg.SerialBaudRate)
            : new TcpByteTransport(cfg.Host, cfg.Port);
    }

    private async Task RunSingleRxAsync(IByteTransport transport, CancellationToken ct)
    {
        byte[] buf = new byte[2048];
        var sb = new StringBuilder(1024);
        var clock = new WitsClock();

        while (!ct.IsCancellationRequested)
        {
            int n = await transport.ReadAsync(buf, 0, buf.Length, ct).ConfigureAwait(false);
            if (n < 0) break;
            if (n == 0)
            {
                if (Config.Mode == WitsTransportMode.TcpClient)
                    break; // EOF on TCP socket
                await Task.Delay(10, ct).ConfigureAwait(false);
                continue;
            }

            Interlocked.Exchange(ref _lastRxTickMs, Environment.TickCount64);
            sb.Append(Encoding.ASCII.GetString(buf, 0, n));
            ExtractAndDispatchInbound(sb, clock);
        }
    }

    private async Task RunSingleTxAsync(IByteTransport transport, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var (packet, isPriority) = await ReadNextOutboundPacketAsync(ct).ConfigureAwait(false);
            if (packet is null) break;

            byte[] bytes = Encoding.ASCII.GetBytes(packet);
            await transport.WriteAsync(bytes, 0, bytes.Length, ct).ConfigureAwait(false);
            Interlocked.Increment(ref _txPackets);
            if (isPriority) Interlocked.Increment(ref _txPriorityOtkPackets);
            EmitStats();
        }
    }

    private async Task RunWatchdogAsync(int timeoutSec, CancellationTokenSource linkCts)
    {
        long timeoutMs = timeoutSec * 1000L;
        while (!linkCts.IsCancellationRequested)
        {
            await Task.Delay(1000, linkCts.Token).ConfigureAwait(false);
            long elapsed = Environment.TickCount64 - Interlocked.Read(ref _lastRxTickMs);
            if (elapsed > timeoutMs)
            {
                UpdateStatus($"WITS watchdog ({timeoutSec} с без входящих данных) — переподключение...");
                linkCts.Cancel();
                return;
            }
        }
    }

    // ==================== PRIORITY CHANNEL SELECTION ====================

    /// <summary>
    /// Always prefers pending Priority OTK packets before draining normal telemetry frames.
    /// </summary>
    private async Task<(string? Packet, bool IsPriority)> ReadNextOutboundPacketAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            if (_priorityChannel.Reader.TryRead(out string? pri))
                return (pri, true);

            if (_normalChannel.Reader.TryRead(out string? norm))
                return (norm, false);

            await _txSignal.WaitAsync(ct).ConfigureAwait(false);
        }

        return (null, false);
    }

    private void ExtractAndDispatchInbound(StringBuilder sb, WitsClock clock)
    {
        while (true)
        {
            string text = sb.ToString();
            int endIdx = text.IndexOf("!!", StringComparison.Ordinal);
            if (endIdx < 0)
            {
                if (sb.Length > 16384)
                    sb.Remove(0, sb.Length - 4096);
                return;
            }

            int startIdx = text.LastIndexOf("&&", endIdx, StringComparison.Ordinal);
            string frame = startIdx >= 0
                ? text.Substring(startIdx, endIdx - startIdx + 2)
                : text.Substring(0, endIdx + 2);

            sb.Remove(0, endIdx + 2);

            var parsed = WitsCodec.TryParseInboundPacket(frame, Profile);
            if (parsed is not null)
            {
                Interlocked.Increment(ref _rxPackets);
                PacketReceived?.Invoke(this, clock.Align(parsed));
                EmitStats();
            }
        }
    }

    private void UpdateStatus(string text)
    {
        _statusText = text;
        EmitStats();
    }

    private void EmitStats() => StatsChanged?.Invoke(this, CurrentStats);

    private static Channel<string> CreateBoundedChannel(int capacity) =>
        Channel.CreateBounded<string>(new BoundedChannelOptions(capacity)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });

    public void Dispose()
    {
        try { _cts?.Cancel(); } catch { }
        try { _listener?.Stop(); } catch { }
        foreach (var kv in _serverClients)
            kv.Value.Dispose();
        _serverClients.Clear();
        try { _activeTransport?.Dispose(); } catch { }
        try { _txSignal.Dispose(); } catch { }
        _cts?.Dispose();
    }

    private sealed class TcpClientSession : IDisposable
    {
        private readonly SemaphoreSlim _writeLock = new(1, 1);

        public TcpClientSession(Guid id, TcpClient client)
        {
            Id = id;
            Client = client;
        }

        public Guid Id { get; }
        public TcpClient Client { get; }

        public async Task WriteAsync(byte[] bytes, CancellationToken ct)
        {
            await _writeLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                NetworkStream stream = Client.GetStream();
                await stream.WriteAsync(bytes.AsMemory(), ct).ConfigureAwait(false);
                await stream.FlushAsync(ct).ConfigureAwait(false);
            }
            finally
            {
                _writeLock.Release();
            }
        }

        public void Dispose()
        {
            try { Client.Dispose(); } catch { }
            _writeLock.Dispose();
        }
    }
}
