using System.Net.Sockets;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace ProvodkaNG.Core.Transport;

/// <summary>
/// Minimal asynchronous byte-stream transport abstraction shared by WITS Level 0 and Driller Panel
/// (implemented by COM/RS-232/RS-485 native serial, transparent TCP client, and test doubles).
/// </summary>
public interface IByteTransport : IDisposable
{
    bool IsConnected { get; }
    string EndpointLabel { get; }

    Task OpenAsync(CancellationToken ct = default);
    Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct = default);
    Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct = default);
    Task CloseAsync();
}

/// <summary>
/// Transparent TCP client byte transport (used by WITS client and TCP-to-RS485 Driller Panel converters).
/// </summary>
public sealed class TcpByteTransport : IByteTransport
{
    private readonly string _host;
    private readonly int _port;
    private TcpClient? _client;
    private NetworkStream? _stream;

    public TcpByteTransport(string host, int port)
    {
        _host = string.IsNullOrWhiteSpace(host) ? "127.0.0.1" : host.Trim();
        _port = Math.Clamp(port, 1, 65535);
    }

    public bool IsConnected => _client is { Connected: true } && _stream is not null;
    public string EndpointLabel => $"TCP {_host}:{_port}";

    public async Task OpenAsync(CancellationToken ct = default)
    {
        await CloseAsync().ConfigureAwait(false);
        var client = new TcpClient { NoDelay = true };
        try
        {
            await client.ConnectAsync(_host, _port, ct).ConfigureAwait(false);
            _client = client;
            _stream = client.GetStream();
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    public async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct = default)
    {
        var s = _stream ?? throw new IOException("TCP transport is not open.");
        return await s.ReadAsync(buffer.AsMemory(offset, count), ct).ConfigureAwait(false);
    }

    public async Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct = default)
    {
        var s = _stream ?? throw new IOException("TCP transport is not open.");
        await s.WriteAsync(buffer.AsMemory(offset, count), ct).ConfigureAwait(false);
        await s.FlushAsync(ct).ConfigureAwait(false);
    }

    public Task CloseAsync()
    {
        try { _stream?.Dispose(); } catch { }
        try { _client?.Dispose(); } catch { }
        _stream = null;
        _client = null;
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        _ = CloseAsync();
    }
}

/// <summary>
/// Zero-dependency cross-platform COM / RS-232 / RS-485 serial port transport.
/// On Windows uses Win32 kernel32 CreateFileW / GetCommState / SetCommState / SetCommTimeouts;
/// on Linux/macOS opens the character device path (/dev/ttyUSB*, /dev/ttyS*).
/// </summary>
public sealed class NativeSerialTransport : IByteTransport
{
    private readonly string _portName;
    private readonly int _baudRate;
    private readonly int _readTimeoutMs;
    private SafeFileHandle? _winHandle;
    private FileStream? _stream;
    private volatile bool _isOpen;

    public NativeSerialTransport(string portName, int baudRate = 9600, int readTimeoutMs = 150)
    {
        _portName = string.IsNullOrWhiteSpace(portName) ? "COM1" : portName.Trim();
        _baudRate = baudRate > 0 ? baudRate : 9600;
        _readTimeoutMs = Math.Clamp(readTimeoutMs, 20, 5000);
    }

    public bool IsConnected => _isOpen;
    public string EndpointLabel => $"{_portName}@{_baudRate}";

    public Task OpenAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        CloseSync();

        if (OperatingSystem.IsWindows())
        {
            OpenWindows();
        }
        else
        {
            _stream = new FileStream(_portName, FileMode.Open, FileAccess.ReadWrite, FileShare.None, bufferSize: 256, useAsync: false);
            _isOpen = true;
        }

        return Task.CompletedTask;
    }

    public async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct = default)
    {
        if (!_isOpen) throw new IOException($"Serial port {_portName} is not open.");

        if (OperatingSystem.IsWindows())
        {
            return await Task.Run(() => ReadWindows(buffer, offset, count), ct).ConfigureAwait(false);
        }

        var s = _stream ?? throw new IOException($"Serial port {_portName} is not open.");
        return await s.ReadAsync(buffer.AsMemory(offset, count), ct).ConfigureAwait(false);
    }

    public async Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct = default)
    {
        if (!_isOpen) throw new IOException($"Serial port {_portName} is not open.");

        if (OperatingSystem.IsWindows())
        {
            await Task.Run(() => WriteWindows(buffer, offset, count), ct).ConfigureAwait(false);
            return;
        }

        var s = _stream ?? throw new IOException($"Serial port {_portName} is not open.");
        await s.WriteAsync(buffer.AsMemory(offset, count), ct).ConfigureAwait(false);
        await s.FlushAsync(ct).ConfigureAwait(false);
    }

    public Task CloseAsync()
    {
        CloseSync();
        return Task.CompletedTask;
    }

    public void Dispose() => CloseSync();

    private void CloseSync()
    {
        _isOpen = false;
        try { _stream?.Dispose(); } catch { }
        try { _winHandle?.Dispose(); } catch { }
        _stream = null;
        _winHandle = null;
    }

    private void OpenWindows()
    {
        string devicePath = _portName.StartsWith(@"\\.\", StringComparison.Ordinal)
            ? _portName
            : @"\\.\" + _portName;

        var handle = CreateFileW(
            devicePath,
            GenericRead | GenericWrite,
            0,
            nint.Zero,
            OpenExisting,
            0,
            nint.Zero);

        if (handle.IsInvalid)
        {
            int err = Marshal.GetLastWin32Error();
            handle.Dispose();
            throw new IOException($"Не удалось открыть порт {_portName} (Win32 error {err}).");
        }

        try
        {
            var dcb = new Dcb { DCBlength = (uint)Marshal.SizeOf<Dcb>() };
            if (!GetCommState(handle, ref dcb))
                throw new IOException($"GetCommState failed on {_portName} (err {Marshal.GetLastWin32Error()}).");

            dcb.BaudRate = (uint)_baudRate;
            dcb.ByteSize = 8;
            dcb.Parity = 0;   // NOPARITY
            dcb.StopBits = 0; // ONESTOPBIT
            dcb.Flags = 0x0001; // fBinary = 1

            if (!SetCommState(handle, ref dcb))
                throw new IOException($"SetCommState failed on {_portName} (err {Marshal.GetLastWin32Error()}).");

            var timeouts = new CommTimeouts
            {
                ReadIntervalTimeout = 20,
                ReadTotalTimeoutMultiplier = 0,
                ReadTotalTimeoutConstant = (uint)_readTimeoutMs,
                WriteTotalTimeoutMultiplier = 0,
                WriteTotalTimeoutConstant = 500
            };
            SetCommTimeouts(handle, ref timeouts);

            _winHandle = handle;
            _isOpen = true;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    private int ReadWindows(byte[] buffer, int offset, int count)
    {
        var handle = _winHandle;
        if (handle is null || handle.IsInvalid || handle.IsClosed)
            throw new IOException($"Serial port {_portName} is closed.");

        byte[] tmp = offset == 0 ? buffer : new byte[count];
        if (!ReadFile(handle, tmp, (uint)count, out uint bytesRead, nint.Zero))
        {
            int err = Marshal.GetLastWin32Error();
            throw new IOException($"ReadFile failed on {_portName} (Win32 error {err}).");
        }

        if (offset != 0 && bytesRead > 0)
            Array.Copy(tmp, 0, buffer, offset, (int)bytesRead);

        return (int)bytesRead;
    }

    private void WriteWindows(byte[] buffer, int offset, int count)
    {
        var handle = _winHandle;
        if (handle is null || handle.IsInvalid || handle.IsClosed)
            throw new IOException($"Serial port {_portName} is closed.");

        byte[] slice;
        if (offset == 0 && count == buffer.Length)
        {
            slice = buffer;
        }
        else
        {
            slice = new byte[count];
            Array.Copy(buffer, offset, slice, 0, count);
        }

        if (!WriteFile(handle, slice, (uint)count, out _, nint.Zero))
        {
            int err = Marshal.GetLastWin32Error();
            throw new IOException($"WriteFile failed on {_portName} (Win32 error {err}).");
        }
    }

    /// <summary>
    /// Lists available serial ports without external NuGet packages.
    /// </summary>
    public static IReadOnlyList<string> ListAvailablePorts()
    {
        var result = new List<string>();
        if (OperatingSystem.IsWindows())
        {
            char[] buf = new char[65536];
            uint len = QueryDosDeviceW(null, buf, (uint)buf.Length);
            if (len > 0)
            {
                string all = new string(buf, 0, (int)len);
                foreach (string dev in all.Split('\0', StringSplitOptions.RemoveEmptyEntries))
                {
                    if (dev.StartsWith("COM", StringComparison.OrdinalIgnoreCase) &&
                        dev.Length >= 4 &&
                        int.TryParse(dev[3..], out _))
                    {
                        result.Add(dev.ToUpperInvariant());
                    }
                }
            }
            result.Sort((a, b) =>
            {
                int na = int.TryParse(a[3..], out int ia) ? ia : 0;
                int nb = int.TryParse(b[3..], out int ib) ? ib : 0;
                return na.CompareTo(nb);
            });
        }
        else if (Directory.Exists("/dev"))
        {
            foreach (string pattern in new[] { "ttyUSB*", "ttyACM*", "ttyS*" })
            {
                try
                {
                    result.AddRange(Directory.GetFiles("/dev", pattern));
                }
                catch
                {
                    // Ignore inaccessible /dev entries
                }
            }
            result.Sort(StringComparer.Ordinal);
        }

        if (result.Count == 0)
            result.Add("COM1");

        return result;
    }

    private const uint GenericRead = 0x80000000;
    private const uint GenericWrite = 0x40000000;
    private const uint OpenExisting = 3;

    [StructLayout(LayoutKind.Sequential)]
    private struct Dcb
    {
        public uint DCBlength;
        public uint BaudRate;
        public uint Flags;
        public ushort wReserved;
        public ushort XonLim;
        public ushort XoffLim;
        public byte ByteSize;
        public byte Parity;
        public byte StopBits;
        public byte XonChar;
        public byte XoffChar;
        public byte ErrorChar;
        public byte EofChar;
        public byte EvtChar;
        public ushort wReserved1;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CommTimeouts
    {
        public uint ReadIntervalTimeout;
        public uint ReadTotalTimeoutMultiplier;
        public uint ReadTotalTimeoutConstant;
        public uint WriteTotalTimeoutMultiplier;
        public uint WriteTotalTimeoutConstant;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        nint lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        nint hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetCommState(SafeFileHandle hFile, ref Dcb lpDcb);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetCommState(SafeFileHandle hFile, ref Dcb lpDcb);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetCommTimeouts(SafeFileHandle hFile, ref CommTimeouts lpCommTimeouts);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ReadFile(SafeFileHandle hFile, byte[] lpBuffer, uint nNumberOfBytesToRead, out uint lpNumberOfBytesRead, nint lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool WriteFile(SafeFileHandle hFile, byte[] lpBuffer, uint nNumberOfBytesToWrite, out uint lpNumberOfBytesWritten, nint lpOverlapped);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint QueryDosDeviceW(string? lpDeviceName, [Out] char[] lpTargetPath, uint ucchMax);
}
