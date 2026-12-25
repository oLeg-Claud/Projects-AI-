using ProvodkaNG.Core.Models;
using ProvodkaNG.Core.Native;

namespace ProvodkaNG.Core.Devices.DrillerPanel;

/// <summary>
/// Protocol 1: «Наш ПБ» — 4-byte packets [Address, HighByte, LowByte, Checksum]
/// terminated with end-of-burst marker 0xFD.
/// </summary>
public static class Nash4ByteProtocol
{
    public const byte EndOfBurstMarker = 0xFD;

    public const byte AddrOtkGrav = 0x01;
    public const byte AddrOtkMag = 0x02;
    public const byte AddrZu = 0x03;
    public const byte AddrAzimuth = 0x04;
    public const byte AddrGk = 0x05;
    public const byte AddrStatus = 0x06;

    public static byte[] Encode4BytePacket(byte address, ushort rawValue)
    {
        byte hi = (byte)((rawValue >> 8) & 0xFF);
        byte lo = (byte)(rawValue & 0xFF);
        byte csum = ComputeChecksum(address, hi, lo);
        return [address, hi, lo, csum];
    }

    public static byte ComputeChecksum(byte address, byte hi, byte lo) =>
        (byte)((address + hi + lo) & 0xFF);

    public static bool TryVerify4BytePacket(ReadOnlySpan<byte> packet, out byte address, out ushort rawValue)
    {
        address = 0;
        rawValue = 0;
        if (packet.Length < 4) return false;

        byte addr = packet[0];
        byte hi = packet[1];
        byte lo = packet[2];
        byte csum = packet[3];
        if (csum != ComputeChecksum(addr, hi, lo))
            return false;

        address = addr;
        rawValue = (ushort)((hi << 8) | lo);
        return true;
    }

    /// <summary>
    /// Builds a compact high-priority OTK burst: [OTK 4B][Status 4B][0xFD].
    /// </summary>
    public static byte[] BuildToolfaceBurst(DrillerPanelDispatchItem item)
    {
        byte otkAddr = item.ToolfaceChannel == DspToolfaceChannel.Magnetic ? AddrOtkMag : AddrOtkGrav;
        ushort otkRaw = (ushort)Math.Round(ToolfaceCorrection.Rounded(item.ToolfaceDeg, 1) * 10);
        ushort statusRaw = PackStatus(item.ReliabilityPct, item.IsStaticMode);

        byte[] burst = new byte[9];
        Write4ByteInto(burst, 0, otkAddr, otkRaw);
        Write4ByteInto(burst, 4, AddrStatus, statusRaw);
        burst[8] = EndOfBurstMarker;
        return burst;
    }

    /// <summary>
    /// Builds a full telemetry burst: [OTK 4B][ZU 4B][Az 4B][GK 4B][Status 4B][0xFD].
    /// </summary>
    public static byte[] BuildFullFrameBurst(DrillerPanelDispatchItem item)
    {
        byte otkAddr = item.ToolfaceChannel == DspToolfaceChannel.Magnetic ? AddrOtkMag : AddrOtkGrav;
        ushort otkRaw = (ushort)Math.Round(ToolfaceCorrection.Rounded(item.ToolfaceDeg, 1) * 10);
        ushort zuRaw = (ushort)Math.Clamp((int)Math.Round(item.ZuDeg * 100.0), 0, 18000);
        ushort azRaw = ScaleAngleTenths(item.AzimuthDeg);
        ushort gkRaw = (ushort)Math.Clamp((int)Math.Round(Math.Max(0.0, item.GkZts) * 10.0), 0, 65000);
        ushort statusRaw = PackStatus(item.ReliabilityPct, item.IsStaticMode);

        int start = ToolfaceCorrection.IsMeasured(item.ToolfaceDeg) ? 4 : 0;
        byte[] burst = new byte[start + 17];
        if (start != 0) Write4ByteInto(burst, 0, otkAddr, otkRaw);
        Write4ByteInto(burst, start, AddrZu, zuRaw);
        Write4ByteInto(burst, start + 4, AddrAzimuth, azRaw);
        Write4ByteInto(burst, start + 8, AddrGk, gkRaw);
        Write4ByteInto(burst, start + 12, AddrStatus, statusRaw);
        burst[^1] = EndOfBurstMarker;
        return burst;
    }

    private static void Write4ByteInto(byte[] dst, int offset, byte addr, ushort val)
    {
        byte hi = (byte)((val >> 8) & 0xFF);
        byte lo = (byte)(val & 0xFF);
        dst[offset] = addr;
        dst[offset + 1] = hi;
        dst[offset + 2] = lo;
        dst[offset + 3] = ComputeChecksum(addr, hi, lo);
    }

    private static ushort ScaleAngleTenths(double deg)
    {
        if (!double.IsFinite(deg)) return 0;
        double norm = deg % 360.0;
        if (norm < 0) norm += 360.0;
        return (ushort)Math.Clamp((int)Math.Round(norm * 10.0), 0, 3600);
    }

    private static ushort PackStatus(int reliabilityPct, bool isStatic)
    {
        int rel = Math.Clamp(reliabilityPct, 0, 100);
        return (ushort)((isStatic ? 0x0100 : 0x0000) | rel);
    }
}

/// <summary>
/// Protocol 2: «Сторонний ПБ» — 6-byte fixed frames [Sync, Command, DataHi, DataLo, Aux, ChecksumXor]
/// with GET_DISP_POS polling and response verification.
/// </summary>
public static class ThirdParty6ByteProtocol
{
    public const byte TxSync = 0xAA;
    public const byte RxSync = 0x55;

    public const byte CmdToolfaceGrav = 0x10;
    public const byte CmdToolfaceMag = 0x11;
    public const byte CmdDirectional = 0x12;
    public const byte CmdGetDispPos = 0x20; // GET_DISP_POS

    public static byte[] Encode6ByteFrame(byte sync, byte command, ushort data16, byte aux)
    {
        byte hi = (byte)((data16 >> 8) & 0xFF);
        byte lo = (byte)(data16 & 0xFF);
        byte xor = (byte)(sync ^ command ^ hi ^ lo ^ aux);
        return [sync, command, hi, lo, aux, xor];
    }

    public static byte[] BuildToolfaceFrame(DrillerPanelDispatchItem item)
    {
        byte cmd = item.ToolfaceChannel == DspToolfaceChannel.Magnetic ? CmdToolfaceMag : CmdToolfaceGrav;
        ushort angleTenths = (ushort)Math.Round(ToolfaceCorrection.Rounded(item.ToolfaceDeg, 1) * 10);
        byte rel = (byte)Math.Clamp(item.ReliabilityPct, 0, 100);
        return Encode6ByteFrame(TxSync, cmd, angleTenths, rel);
    }

    public static byte[] BuildDirectionalFrame(double zuDeg, double azDeg)
    {
        byte zuByte = (byte)Math.Clamp((int)Math.Round(Math.Max(0.0, zuDeg)), 0, 180);
        double normAz = double.IsFinite(azDeg) ? ((azDeg % 360.0) + 360.0) % 360.0 : 0.0;
        ushort azTenths = (ushort)Math.Clamp((int)Math.Round(normAz * 10.0), 0, 3600);
        return Encode6ByteFrame(TxSync, CmdDirectional, azTenths, zuByte);
    }

    public static byte[] BuildGetDispPosFrame() =>
        Encode6ByteFrame(TxSync, CmdGetDispPos, 0x0000, 0x00);

    public static byte[] BuildMockDisplayPosResponse(ushort positionTenthsDeg, bool ok = true) =>
        Encode6ByteFrame(RxSync, CmdGetDispPos, positionTenthsDeg, ok ? (byte)0x01 : (byte)0x00);

    public static bool TryParse6ByteResponse(
        ReadOnlySpan<byte> frame,
        out byte command,
        out ushort data16,
        out bool statusOk)
    {
        command = 0;
        data16 = 0;
        statusOk = false;

        if (frame.Length < 6) return false;
        byte sync = frame[0];
        if (sync != RxSync && sync != TxSync) return false;

        byte expectedXor = (byte)(frame[0] ^ frame[1] ^ frame[2] ^ frame[3] ^ frame[4]);
        if (frame[5] != expectedXor) return false;

        command = frame[1];
        data16 = (ushort)((frame[2] << 8) | frame[3]);
        statusOk = frame[4] != 0;
        return true;
    }
}
