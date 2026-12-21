using System.Buffers.Binary;

namespace ProvodkaNG.Core.Protocols.Geomash;

public static class GeomashNetworkCrc
{
    // CRC-32/ISO-HDLC (IEEE), reflected polynomial 0xEDB88320.
    public static uint Compute(ReadOnlySpan<byte> bytes)
    {
        uint crc = 0xFFFFFFFF;
        foreach (byte b in bytes)
        {
            crc ^= b;
            for (int bit = 0; bit < 8; bit++)
                crc = (crc >> 1) ^ ((crc & 1) != 0 ? 0xEDB88320u : 0u);
        }
        return ~crc;
    }

    // Reference Net packet: 23 covered bytes followed by a BIG-ENDIAN CRC32.
    // This check must never be applied to the opaque 8-byte Payload blocks.
    public static bool IsValidReferencePacket(ReadOnlySpan<byte> packet) =>
        packet.Length == 27 && Compute(packet[..23]) == BinaryPrimitives.ReadUInt32BigEndian(packet[23..]);
}
