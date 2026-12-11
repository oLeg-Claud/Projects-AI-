using System.Buffers.Binary;
using System.Globalization;
using System.Net.Sockets;
using System.Text;

namespace ProvodkaNG.Core.Depth;

/// <summary>
/// Manual operator depth provider with keyboard set and DZ increment.
/// Completely blocks any external depth overwrites while active.
/// </summary>
public sealed class ManualDepthProvider : IDepthProvider
{
    private readonly object _lock = new();
    private DepthReading _current = new(DepthSourceKind.Manual, 0.0, 0.0, DateTimeOffset.UtcNow, "Ручной режим");

    public DepthSourceKind Kind => DepthSourceKind.Manual;
    public string DisplayName => "Ручной ввод";
    public bool IsConnected => true;

    public DepthReading CurrentReading
    {
        get { lock (_lock) return _current; }
    }

    public event EventHandler<DepthReading>? DepthUpdated;
    public event EventHandler<string>? StatusChanged;

    public void SetDepth(double bitMdM, double? bottomHoleMdM = null)
    {
        double bit = Math.Max(0.0, bitMdM);
        double bh = bottomHoleMdM.HasValue ? Math.Max(0.0, bottomHoleMdM.Value) : Math.Max(bit, CurrentReading.BottomHoleMdM);
        Emit(new DepthReading(DepthSourceKind.Manual, bh, bit, DateTimeOffset.UtcNow, "Ручной ввод"));
    }

    public void SetExactDepths(double bottomHoleMdM, double bitMdM)
    {
        Emit(new DepthReading(
            DepthSourceKind.Manual,
            Math.Max(0.0, bottomHoleMdM),
            Math.Max(0.0, bitMdM),
            DateTimeOffset.UtcNow,
            "Ручной ввод"));
    }

    public void StepBy(double dzM)
    {
        DepthReading next;
        lock (_lock)
        {
            double newBit = Math.Max(0.0, _current.BitMdM + dzM);
            double newBh = Math.Max(newBit, _current.BottomHoleMdM + (dzM > 0 && _current.BitMdM + dzM > _current.BottomHoleMdM ? dzM : 0.0));
            if (dzM > 0 && newBit > _current.BottomHoleMdM)
                newBh = newBit;
            else if (dzM < 0 && newBit < _current.BottomHoleMdM)
                newBh = _current.BottomHoleMdM;

            next = new DepthReading(DepthSourceKind.Manual, newBh, newBit, DateTimeOffset.UtcNow, $"Шаг DZ={dzM:+0.##;-0.##;0} м");
            _current = next;
        }
        DepthUpdated?.Invoke(this, next);
    }

    public Task StartAsync(CancellationToken ct = default)
    {
        StatusChanged?.Invoke(this, "Ручной режим активен (внешняя перезапись заблокирована)");
        return Task.CompletedTask;
    }

    public Task StopAsync() => Task.CompletedTask;

    public void Dispose() { }

    private void Emit(DepthReading reading)
    {
        lock (_lock) _current = reading;
        DepthUpdated?.Invoke(this, reading);
    }
}

/// <summary>
/// Base class for asynchronous reconnecting TCP depth providers (WITS, Leuza, Geosensor).
/// </summary>
public abstract class TcpDepthProviderBase : IDepthProvider
{
    private readonly object _lock = new();
    private CancellationTokenSource? _cts;
    private Task? _loopTask;
    private volatile bool _isConnected;

    protected DepthReading Current;

    protected TcpDepthProviderBase(DepthSourceKind kind, string displayName)
    {
        Kind = kind;
        DisplayName = displayName;
        Current = new DepthReading(kind, 0.0, 0.0, DateTimeOffset.UtcNow, "Отключено");
    }

    public DepthSourceKind Kind { get; }
    public string DisplayName { get; }
    public bool IsConnected => _isConnected;

    public string Host { get; set; } = "127.0.0.1";
    public int Port { get; set; } = 5000;
    public TimeSpan ReconnectDelay { get; set; } = TimeSpan.FromSeconds(3);

    public DepthReading CurrentReading
    {
        get { lock (_lock) return Current; }
    }

    public event EventHandler<DepthReading>? DepthUpdated;
    public event EventHandler<string>? StatusChanged;

    public void ConfigureEndpoint(string host, int port)
    {
        Host = string.IsNullOrWhiteSpace(host) ? "127.0.0.1" : host.Trim();
        Port = Math.Clamp(port, 1, 65535);
    }

    public async Task StartAsync(CancellationToken ct = default)
    {
        await StopAsync();
        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _loopTask = Task.Run(() => RunLoopAsync(_cts.Token), _cts.Token);
    }

    public async Task StopAsync()
    {
        var cts = _cts;
        var task = _loopTask;
        _cts = null;
        _loopTask = null;

        if (cts is not null)
        {
            try { cts.Cancel(); } catch { }
            if (task is not null)
            {
                try { await task.ConfigureAwait(false); } catch { }
            }
            cts.Dispose();
        }
        _isConnected = false;
    }

    private async Task RunLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            using var client = new TcpClient();
            try
            {
                EmitStatus($"{DisplayName}: подключение к {Host}:{Port}...");
                await client.ConnectAsync(Host, Port, ct).ConfigureAwait(false);
                _isConnected = true;
                EmitStatus($"{DisplayName}: подключено ({Host}:{Port})");

                using NetworkStream stream = client.GetStream();
                await ProcessStreamAsync(stream, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _isConnected = false;
                EmitStatus($"{DisplayName}: ошибка связи ({ex.Message})");
            }
            finally
            {
                _isConnected = false;
            }

            try { await Task.Delay(ReconnectDelay, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
        }
    }

    protected abstract Task ProcessStreamAsync(NetworkStream stream, CancellationToken ct);

    protected void PublishReading(double? bottomHoleMdM, double? bitMdM, string status = "OK")
    {
        DepthReading next;
        lock (_lock)
        {
            double bh = bottomHoleMdM.HasValue ? Math.Max(0.0, bottomHoleMdM.Value) : Current.BottomHoleMdM;
            double bit = bitMdM.HasValue ? Math.Max(0.0, bitMdM.Value) : Current.BitMdM;
            if (bottomHoleMdM.HasValue && !bitMdM.HasValue && Current.BitMdM <= 0)
                bit = bh;
            if (bitMdM.HasValue && !bottomHoleMdM.HasValue && bh < bit)
                bh = bit;

            next = new DepthReading(Kind, bh, bit, DateTimeOffset.UtcNow, status);
            Current = next;
        }
        DepthUpdated?.Invoke(this, next);
    }

    protected void EmitStatus(string message) => StatusChanged?.Invoke(this, message);

    public void Dispose()
    {
        try { _cts?.Cancel(); } catch { }
        _cts?.Dispose();
    }
}

/// <summary>
/// WITS Level 0 depth provider: extracts bottom-hole depth (0108) and bit depth (0110)
/// from incoming &amp;&amp; ... !! frames over TCP or direct WITS gateway push.
/// </summary>
public sealed class WitsDepthProvider : TcpDepthProviderBase
{
    public WitsDepthProvider() : base(DepthSourceKind.WitsLevel0, "WITS Level 0 (ГТИ)")
    {
        Port = 5000;
    }

    /// <summary>
    /// Feeds a complete or partial WITS Level 0 packet (e.g. from external WITS gateway or COM port).
    /// </summary>
    public bool FeedWitsPacket(string packet)
    {
        if (!TryParseWitsPacket(packet, out double? bh, out double? bit))
            return false;

        PublishReading(bh, bit, "WITS 0108/0110");
        return true;
    }

    public static bool TryParseWitsPacket(string packet, out double? bottomHoleMdM, out double? bitMdM)
    {
        bottomHoleMdM = null;
        bitMdM = null;
        if (string.IsNullOrWhiteSpace(packet)) return false;

        var lines = packet.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        foreach (string rawLine in lines)
        {
            string line = rawLine.Trim();
            if (line.Length < 5 || line == "&&" || line == "!!") continue;

            if (line.StartsWith("0108", StringComparison.Ordinal))
            {
                if (TryParseFlexibleDouble(line[4..], out double val))
                    bottomHoleMdM = val;
            }
            else if (line.StartsWith("0110", StringComparison.Ordinal))
            {
                if (TryParseFlexibleDouble(line[4..], out double val))
                    bitMdM = val;
            }
        }

        return bottomHoleMdM.HasValue || bitMdM.HasValue;
    }

    protected override async Task ProcessStreamAsync(NetworkStream stream, CancellationToken ct)
    {
        var buffer = new byte[4096];
        var sb = new StringBuilder(1024);

        while (!ct.IsCancellationRequested)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
            if (read <= 0) break;

            sb.Append(Encoding.ASCII.GetString(buffer, 0, read));
            ExtractFrames(sb);
        }
    }

    private void ExtractFrames(StringBuilder sb)
    {
        while (true)
        {
            string text = sb.ToString();
            int endIdx = text.IndexOf("!!", StringComparison.Ordinal);
            if (endIdx < 0)
            {
                if (sb.Length > 16384) sb.Remove(0, sb.Length - 4096);
                return;
            }

            int startIdx = text.LastIndexOf("&&", endIdx, StringComparison.Ordinal);
            string frame = startIdx >= 0
                ? text.Substring(startIdx, endIdx - startIdx + 2)
                : text.Substring(0, endIdx + 2);

            sb.Remove(0, endIdx + 2);
            FeedWitsPacket(frame);
        }
    }

    private static bool TryParseFlexibleDouble(string s, out double value)
    {
        string normalized = s.Trim().Replace(',', '.');
        return double.TryParse(normalized, NumberStyles.Float, CultureInfo.InvariantCulture, out value)
            && double.IsFinite(value)
            && value >= 0.0
            && value < 100000.0;
    }
}

/// <summary>
/// "Леуза" TCP binary depth provider:
/// searches for ASCII signature "UDataStorage", skips +19 bytes from signature start,
/// and reads two Little-Endian 64-bit IEEE-754 doubles (bottomHoleMd, bitMd).
/// </summary>
public sealed class LeuzaDepthProvider : TcpDepthProviderBase
{
    public static readonly byte[] Signature = Encoding.ASCII.GetBytes("UDataStorage");
    public const int PayloadOffsetBytes = 19;
    public const int RequiredFrameBytes = PayloadOffsetBytes + 16; // +19 offset + 2 * 8-byte doubles

    public LeuzaDepthProvider() : base(DepthSourceKind.LeuzaTcp, "ПО «Леуза» (TCP)")
    {
        Port = 6001;
    }

    public bool FeedBinaryChunk(ReadOnlySpan<byte> data)
    {
        if (!TryParseBinaryFrame(data, out double bh, out double bit, out _))
            return false;

        PublishReading(bh, bit, "Леуза TCP");
        return true;
    }

    public static bool TryParseBinaryFrame(
        ReadOnlySpan<byte> data,
        out double bottomHoleMdM,
        out double bitMdM,
        out int consumedBytes)
    {
        bottomHoleMdM = 0.0;
        bitMdM = 0.0;
        consumedBytes = 0;

        int sigIdx = data.IndexOf(Signature);
        if (sigIdx < 0) return false;

        if (sigIdx + RequiredFrameBytes > data.Length)
            return false;

        double bh = BinaryPrimitives.ReadDoubleLittleEndian(data.Slice(sigIdx + PayloadOffsetBytes, 8));
        double bit = BinaryPrimitives.ReadDoubleLittleEndian(data.Slice(sigIdx + PayloadOffsetBytes + 8, 8));
        consumedBytes = sigIdx + RequiredFrameBytes;

        if (!double.IsFinite(bh) || !double.IsFinite(bit) || bh < 0 || bit < 0 || bh > 100000 || bit > 100000)
            return false;

        bottomHoleMdM = bh;
        bitMdM = bit;
        return true;
    }

    protected override async Task ProcessStreamAsync(NetworkStream stream, CancellationToken ct)
    {
        var readBuf = new byte[4096];
        var acc = new List<byte>(4096);

        while (!ct.IsCancellationRequested)
        {
            int n = await stream.ReadAsync(readBuf.AsMemory(), ct).ConfigureAwait(false);
            if (n <= 0) break;

            for (int i = 0; i < n; i++)
                acc.Add(readBuf[i]);

            DrainAccumulator(acc);
        }
    }

    private void DrainAccumulator(List<byte> acc)
    {
        while (acc.Count >= RequiredFrameBytes)
        {
            var span = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(acc);
            int sigIdx = span.IndexOf(Signature);
            if (sigIdx < 0)
            {
                int keep = Math.Min(Signature.Length - 1, acc.Count);
                acc.RemoveRange(0, acc.Count - keep);
                break;
            }

            if (sigIdx + RequiredFrameBytes > acc.Count)
            {
                if (sigIdx > 0) acc.RemoveRange(0, sigIdx);
                break;
            }

            if (TryParseBinaryFrame(span, out double bh, out double bit, out int consumed))
            {
                PublishReading(bh, bit, "Леуза TCP");
                acc.RemoveRange(0, consumed);
            }
            else
            {
                acc.RemoveRange(0, sigIdx + Signature.Length);
            }
        }
    }
}

/// <summary>
/// "Геосенсор" TCP text depth provider:
/// parses frames delimited by markers "1k" ... "po" to extract current bit position.
/// </summary>
public sealed class GeosensorDepthProvider : TcpDepthProviderBase
{
    public GeosensorDepthProvider() : base(DepthSourceKind.GeosensorTcp, "«Геосенсор» (TCP)")
    {
        Port = 6002;
    }

    public bool FeedTextChunk(string text)
    {
        if (!TryParseTextFrame(text, out double bitMd))
            return false;

        PublishReading(null, bitMd, "Геосенсор TCP");
        return true;
    }

    public static bool TryParseTextFrame(string text, out double bitMdM)
    {
        bitMdM = 0.0;
        if (string.IsNullOrEmpty(text)) return false;

        int start = text.IndexOf("1k", StringComparison.OrdinalIgnoreCase);
        if (start < 0) return false;
        start += 2;

        int end = text.IndexOf("po", start, StringComparison.OrdinalIgnoreCase);
        if (end < 0) return false;

        string payload = text.Substring(start, end - start).Trim();
        if (string.IsNullOrEmpty(payload)) return false;

        // Extract first valid numeric token inside 1k...po payload
        var tokens = payload.Split([' ', '\t', ';', '|', '=', ':'], StringSplitOptions.RemoveEmptyEntries);
        foreach (string token in tokens)
        {
            string normalized = token.Trim().Replace(',', '.');
            if (double.TryParse(normalized, NumberStyles.Float, CultureInfo.InvariantCulture, out double val)
                && double.IsFinite(val)
                && val >= 0.0
                && val < 100000.0)
            {
                bitMdM = val;
                return true;
            }
        }

        return false;
    }

    protected override async Task ProcessStreamAsync(NetworkStream stream, CancellationToken ct)
    {
        var buffer = new byte[4096];
        var sb = new StringBuilder(1024);

        while (!ct.IsCancellationRequested)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
            if (read <= 0) break;

            sb.Append(Encoding.ASCII.GetString(buffer, 0, read));
            ExtractFrames(sb);
        }
    }

    private void ExtractFrames(StringBuilder sb)
    {
        while (true)
        {
            string text = sb.ToString();
            int start = text.IndexOf("1k", StringComparison.OrdinalIgnoreCase);
            if (start < 0)
            {
                if (sb.Length > 4096) sb.Remove(0, sb.Length - 16);
                return;
            }

            int end = text.IndexOf("po", start + 2, StringComparison.OrdinalIgnoreCase);
            if (end < 0)
            {
                if (start > 0) sb.Remove(0, start);
                return;
            }

            string frame = text.Substring(start, end - start + 2);
            sb.Remove(0, end + 2);
            FeedTextChunk(frame);
        }
    }
}
