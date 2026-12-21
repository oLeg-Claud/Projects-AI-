using ProvodkaNG.Core.Models;
using ProvodkaNG.Core.Native;

namespace ProvodkaNG.Core.Protocols.Geomash;

// Raw fields only: names, scales and physical units are not specified.
public sealed record GeomashPacket(int Fid, byte[] Data, int RepeatedBlocks, bool SourceError,
    int MinReliability)
{
    public string Hex => Convert.ToHexString(Data);
    public int DataBitCount => Fid switch { 1 => 90, 3 => 65, 6 => 25, _ => 0 };
    public int CrcBitOffset => 4 + DataBitCount;
    public ushort ExpectedCrc16 => (ushort)ReadBits(CrcBitOffset, 16);
    public ushort CalculatedCrc16
    {
        get
        {
            ushort crc = 0xFFFF;
            for (int bit = 0; bit < CrcBitOffset; bit++)
            {
                int feedback = (crc >> 15) ^ ReadBits(bit, 1);
                crc = (ushort)(crc << 1);
                if (feedback != 0) crc ^= 0x1021;
            }
            return crc;
        }
    }
    public bool CrcValid => ExpectedCrc16 == CalculatedCrc16;
    public bool PaddingValid => ReadBits(CrcBitOffset + 16, Data.Length * 8 - CrcBitOffset - 16) == 0;
    public string CrcStatus => CrcValid ? "CRC16 OK" : "Ошибка CRC16";
    public int[] Vectors5Bit => Enumerable.Range(0, DataBitCount / 5).Select(i => ReadBits(4 + i * 5, 5)).ToArray();
    public int[] ChannelsRaw => Enumerable.Range(0, DataBitCount / 10).Select(i => ReadBits(4 + i * 10, 10)).ToArray();
    public int? StatusRaw => DataBitCount % 10 == 5 ? ReadBits(4 + DataBitCount - 5, 5) : null;

    private int ReadBits(int offset, int count)
    {
        int value = 0;
        for (int bit = offset; bit < offset + count; bit++)
            value = (value << 1) | ((Data[bit / 8] >> (7 - bit % 8)) & 1);
        return value;
    }
}

public sealed class GeomashPacketAssembler
{
    private byte[]? _start;
    private int _length, _repeats, _reliability;
    private bool _error;
    private int? _frameNumber;
    private DspFrameFormat? _format;
    public int RepeatedBlocks { get; private set; }
    public int InterruptedPackets { get; private set; }

    public void Reset()
    {
        _start = null;
        _frameNumber = null;
        _format = null;
    }

    public GeomashPacket? PushBlock(ReadOnlySpan<byte> block, bool sourceError = false, int reliability = 100)
    {
        if (block.Length != 8) throw new ArgumentException("Expected one 64-bit Payload block.", nameof(block));
        if (_start is not null)
        {
            if (block.SequenceEqual(_start))
            {
                _repeats++;
                RepeatedBlocks++;
                _error |= sourceError;
                _reliability = Math.Min(_reliability, reliability);
                return null;
            }
            int remaining = _length - 8;
            // Observed packets end with zero padding to the 64-bit block boundary.
            if (block[remaining..].IndexOfAnyExcept((byte)0) < 0)
            {
                var bytes = new byte[_length];
                _start.CopyTo(bytes, 0);
                block[..remaining].CopyTo(bytes.AsSpan(8));
                var packet = new GeomashPacket(bytes[0] >> 4, bytes, _repeats,
                    _error || sourceError, Math.Min(_reliability, reliability));
                _start = null;
                return packet;
            }
            InterruptedPackets++;
            _start = null;
        }
        int length = (block[0] >> 4) switch { 6 => 6, 3 => 11, 1 => 14, _ => 0 };
        if (length == 0) return null; // Unsupported FID: raw Payload remains in the frame archive.
        if (length < 8)
        {
            if (block[length..].IndexOfAnyExcept((byte)0) >= 0) return null;
            return new(block[0] >> 4, block[..length].ToArray(), 0, sourceError, reliability);
        }
        _start = block.ToArray();
        _length = length;
        _repeats = 0;
        _error = sourceError;
        _reliability = reliability;
        return null;
    }

    public IReadOnlyList<GeomashPacket> PushFrame(FrameSnapshot frame)
    {
        bool retr = frame.FormatId is DspFrameFormat.GeomashRetr or DspFrameFormat.Geomash256Retr;
        int count = frame.FormatId switch
        {
            DspFrameFormat.Geomash or DspFrameFormat.GeomashRetr => 2,
            DspFrameFormat.Geomash256 or DspFrameFormat.Geomash256Retr => 4,
            _ => 0
        };
        int required = count == 4 ? (retr ? 63 : 59) : (retr ? 35 : 33);
        if (count == 0 || frame.Vectors5Bit.Length < required || frame.Reliabilities.Length < required)
        { Reset(); return []; }
        if (_format == frame.FormatId && _frameNumber == frame.FrameNumber) return [];
        if (_format != frame.FormatId || (_frameNumber.HasValue && frame.FrameNumber != _frameNumber.Value + 1))
            Reset();
        _format = frame.FormatId;
        _frameNumber = frame.FrameNumber;
        int[] starts = retr ? [4, 20, 36, 50] : [3, 18, 33, 46];
        var packets = new List<GeomashPacket>();
        for (int i = 0; i < count; i++)
        {
            var bytes = new byte[8];
            int start = starts[i];
            for (int bit = 0; bit < 64; bit++)
                bytes[bit / 8] |= (byte)(((frame.Vectors5Bit[start + bit / 5] >> (4 - bit % 5)) & 1) << (7 - bit % 8));
            int rel = 100;
            for (int j = 0; j < 13; j++) rel = Math.Min(rel, frame.Reliabilities[start + j]);
            var packet = PushBlock(bytes, (frame.Vectors5Bit[start + 12] & 1) != 0, rel);
            if (packet is not null) packets.Add(packet);
        }
        return packets;
    }
}
