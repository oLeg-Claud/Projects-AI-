using System.Text;
using System.Text.RegularExpressions;
using ProvodkaNG.Core.Protocols.Geomash;
using ProvodkaNG.Core.Models;
using ProvodkaNG.Core.Native;
using ProvodkaNG.Desktop.ViewModels;
using Xunit;

namespace ProvodkaNG.Tests;

public sealed class GeomashPacketTests
{
    [Fact]
    public void ReferenceFile_AllPacketsAndRepeatedStartsMatch()
    {
        var assembler = new GeomashPacketAssembler();
        var actual = new Queue<GeomashPacket>();
        int network = 0, telemetry = 0;
        foreach (string line in File.ReadLines(Path.Combine(AppContext.BaseDirectory, "Fixtures", "geomash-5hz.txt")))
        {
            if (line.StartsWith("Net packet: "))
            {
                var hex = line.Split(' ')[2].Replace(":", "");
                byte[] bytes = Convert.FromHexString(hex);
                Assert.True(GeomashNetworkCrc.IsValidReferencePacket(bytes));
                var packet = assembler.PushBlock(bytes.AsSpan(15, 8));
                if (packet is not null) actual.Enqueue(packet);
                network++;
            }
            else if (line.StartsWith("Telemetry packet: "))
            {
                var match = Regex.Match(line, @" : ([0-3]+) :: FID: (\d+)");
                string digits = match.Groups[1].Value;
                var expected = new byte[digits.Length / 4];
                for (int i = 0; i < digits.Length; i++)
                    expected[i / 4] |= (byte)((digits[i] - '0') << (6 - i % 4 * 2));
                Assert.Single(actual);
                var packet = actual.Dequeue();
                Assert.Equal(int.Parse(match.Groups[2].Value), packet.Fid);
                Assert.Equal(expected, packet.Data);
                Assert.True(packet.CrcValid);
                Assert.True(packet.PaddingValid);
                Assert.Equal(packet.Fid == 1 ? 18 : packet.Fid == 3 ? 13 : 5, packet.Vectors5Bit.Length);
                telemetry++;
            }
        }
        Assert.Equal(50, network);
        Assert.Equal(29, telemetry);
        Assert.Equal(2, assembler.RepeatedBlocks);
        Assert.Equal(0, assembler.InterruptedPackets);
        Assert.Empty(actual);
    }

    [Fact]
    public void Crc_IeeeCheckVectorAndExternalByteOrder()
    {
        Assert.Equal(0xCBF43926u, GeomashNetworkCrc.Compute(Encoding.ASCII.GetBytes("123456789")));
        var packet = Convert.FromHexString("ff02000000d840000001a28385395b603c1eb1fa500000e2160b23");
        Assert.True(GeomashNetworkCrc.IsValidReferencePacket(packet));
        Array.Reverse(packet, 23, 4);
        Assert.False(GeomashNetworkCrc.IsValidReferencePacket(packet));
        Array.Reverse(packet, 23, 4);
        packet[15] ^= 1;
        Assert.False(GeomashNetworkCrc.IsValidReferencePacket(packet));
    }

    [Fact]
    public void Repeats_AreLocalToIncompletePacket_AndQualityIsPreserved()
    {
        var assembler = new GeomashPacketAssembler();
        var start = Convert.FromHexString("3549ceb66bcca514");
        var end = Convert.FromHexString("7c29c00000000000");
        Assert.Null(assembler.PushBlock(start));
        Assert.Null(assembler.PushBlock(start, true, 40));
        var packet = assembler.PushBlock(end)!;
        Assert.True(packet.SourceError);
        Assert.Equal(40, packet.MinReliability);
        Assert.Equal(1, packet.RepeatedBlocks);
        Assert.Null(assembler.PushBlock(start));
        Assert.NotNull(assembler.PushBlock(end)); // identical complete packets are legitimate new samples
        var shortPacket = Convert.FromHexString("603c1eb1fa500000");
        Assert.NotNull(assembler.PushBlock(shortPacket));
        Assert.NotNull(assembler.PushBlock(shortPacket));
        Assert.Null(assembler.PushBlock(start));
        assembler.Reset();
        Assert.Null(assembler.PushBlock(end));
        Assert.Throws<ArgumentException>(() => assembler.PushBlock(new byte[7]));
    }

    [Fact]
    public void InternalCrcAndPadding_AreIndependent_PayloadIsRetained()
    {
        var assembler = new GeomashPacketAssembler();
        var bytes = Convert.FromHexString("603c1eb1fa500000");
        var good = assembler.PushBlock(bytes)!;
        Assert.Equal((ushort)0x3F4A, good.ExpectedCrc16);
        Assert.True(good.CrcValid);
        Assert.Equal(new[] { 15, 30 }, good.ChannelsRaw);
        Assert.Equal(22, good.StatusRaw);
        bytes[2] ^= 1;
        var bad = assembler.PushBlock(bytes)!;
        Assert.False(bad.CrcValid);
        Assert.Equal(bytes[..6], bad.Data);
        bytes[2] ^= 1;
        bytes[5] |= 1;
        var padding = assembler.PushBlock(bytes)!;
        Assert.True(padding.CrcValid);
        Assert.False(padding.PaddingValid);
    }

    [Fact]
    public void FidPlot_DisplaysLivePacketValuesAndPreservesQuality()
    {
        var assembler = new GeomashPacketAssembler();
        var block = Convert.FromHexString("603c1eb1fa500000");
        var plot = new FidPlot(6, 2) { Window = 1 };

        plot.Add(assembler.PushBlock(block)!);
        var sample = Assert.Single(plot.Samples);
        Assert.Equal(1, sample.Number);
        Assert.Equal(new[] { 15, 30, 22 }, sample.Values);
        Assert.True(sample.Valid);

        plot.Add(assembler.PushBlock(block, sourceError: true)!);
        sample = Assert.Single(plot.Samples);
        Assert.Equal(2, sample.Number);
        Assert.False(sample.Valid);
    }

    [Theory]
    [InlineData(DspFrameFormat.Geomash, 33, 3, 18)]
    [InlineData(DspFrameFormat.GeomashRetr, 35, 4, 20)]
    [InlineData(DspFrameFormat.Geomash256, 59, 3, 18)]
    [InlineData(DspFrameFormat.Geomash256Retr, 63, 4, 20)]
    public unsafe void FramePayload_UsesCorrectSlotsAndIgnoresLegacyCrc(DspFrameFormat format, int count, int first, int second)
    {
        DspFrameDataNative native = default;
        native.FormatId = format;
        native.FrameNumber = 1;
        native.VectorCount = count;
        native.CrcValid = 0;
        var payload = Convert.FromHexString("3549ceb66bcca5147c29c00000000000");
        for (int b = 0; b < 2; b++)
        {
            int start = b == 0 ? first : second;
            for (int bit = 0; bit < 64; bit++)
                native.Vectors5Bit[start + bit / 5] |= (byte)(((payload[b * 8 + bit / 8] >> (7 - bit % 8)) & 1) << (4 - bit % 5));
            for (int j = 0; j < 13; j++) native.Reliabilities[start + j] = 99;
        }
        var assembler = new GeomashPacketAssembler();
        var frame = FrameSnapshot.FromNative(in native);
        var packet = Assert.Single(assembler.PushFrame(frame));
        Assert.Equal("3549CEB66BCCA5147C29C0", packet.Hex);
        Assert.Empty(assembler.PushFrame(frame));
        // Packet starts in the final Payload of one frame and ends in the next.
        assembler.Reset();
        int last = count > 40 ? (format == DspFrameFormat.Geomash256Retr ? 50 : 46) : second;
        var before = new byte[count];
        var after = new byte[count];
        Array.Copy(frame.Vectors5Bit, first, before, last, 13);
        Array.Copy(frame.Vectors5Bit, second, after, first, 13);
        Assert.Empty(assembler.PushFrame(frame with { Vectors5Bit = before }));
        Assert.True(Assert.Single(assembler.PushFrame(frame with { FrameNumber = 2, Vectors5Bit = after })).CrcValid);
        assembler.Reset();
        Assert.Empty(assembler.PushFrame(frame with { Vectors5Bit = before }));
        Assert.Empty(assembler.PushFrame(frame with { FrameNumber = 3, Vectors5Bit = after }));
    }
}
