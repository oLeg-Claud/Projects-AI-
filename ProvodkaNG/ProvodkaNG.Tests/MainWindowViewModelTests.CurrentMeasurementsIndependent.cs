using ProvodkaNG.Core.Depth;
using ProvodkaNG.Core.Models;
using ProvodkaNG.Core.Native;
using ProvodkaNG.Desktop.Services;
using Xunit;

namespace ProvodkaNG.Tests;

public sealed partial class MainWindowViewModelTests
{
    private static readonly DateTimeOffset TableTestTime = new(2026, 12, 25, 10, 0, 0, TimeSpan.Zero);
    private static SensorDepths TableTestDepth(bool actual = false) => new(DepthSourceKind.Manual,
        155.0, 150.0, 145.0, 144.0, 142.0, TableTestTime, ReceivedUtc: actual ? TableTestTime : null);

    [Fact]
    public void LiveMeasurementsIndependent_RpmZeroHeldCorruptAndFormatReset()
    {
        var projector = new CurrentMeasurementProjector();
        CurrentMeasurementRow row(FrameSnapshot frame, SensorDepths? depths = null) =>
            projector.Project(frame, 55, TableTestTime, depths ?? TableTestDepth(), "demo / 1", true, []);
        var f = MakeGeneratorRpmFrame(DspFrameFormat.Std, 0, 0, 0);
        Assert.Equal("0", row(f)["rpmGen"]);
        Assert.Equal("—", row(f)["bitMd"]); // no depth datum yet, do not show synthetic zero
        Assert.Equal("150.00", row(f, TableTestDepth(true))["bitMd"]);
        Assert.Equal("—", row(f, TableTestDepth(true))["gkZts"]); // format 12 has no gamma
        var v = MakeGeneratorRpmFrame(DspFrameFormat.Std, 2, 123, 0) with { VoltZts = 12.3 };
        var held = row(v);
        Assert.Equal("0 (посл.)", held["rpmGen"]);
        Assert.Equal("12.3", held["voltZts"]);
        var corrupted = row(v with { CrcValid = 0 });
        Assert.Equal("—", corrupted["rpmGen"]);
        Assert.Equal("—", corrupted["voltZts"]);
        Assert.Equal("Ошибка", corrupted["crc"]);
        var switched = MakeGeneratorRpmFrame(DspFrameFormat.StdGk, 2, 123, 0) with { VoltZts = 12.3 };
        Assert.Equal("—", row(switched)["rpmGen"]);
        Assert.Equal("12.3", row(switched)["voltZts"]);
        Assert.Equal("—", held["gkZts"]); // previous row is immutable
    }

    [Theory]
    [InlineData(DspFrameFormat.Geomash, 16, 31)]
    [InlineData(DspFrameFormat.GeomashRetr, 17, 33)]
    [InlineData(DspFrameFormat.Geomash256, 16, 31)]
    [InlineData(DspFrameFormat.Geomash256Retr, 17, 33)]
    public void LiveMeasurementsIndependent_GeoWireValidityAndUnavailableFields(DspFrameFormat format, int service, int vibration)
    {
        var projector = new CurrentMeasurementProjector();
        var f = MakeGeneratorRpmFrame(format, 2, 0, 0) with { VoltZts = 12.3, OtkGravDeg = 123, ZuDeg = 42, GkZts = 99, VibrZts = 4, QualStat = 0 };
        f.Vectors5Bit[1] = (byte)format;
        f.Vectors5Bit[service] = 3;
        f.Vectors5Bit[service + 1] = 27; // 123 -> 12.3 V
        f.Vectors5Bit[vibration + 1] = 4;
        CurrentMeasurementRow row(FrameSnapshot frame) => projector.Project(frame, 55, TableTestTime, TableTestDepth(), "demo / 1", false, []);
        var valid = row(f);
        Assert.Equal("12.3", valid["voltZts"]);
        Assert.Equal("4", valid["vibr"]);
        foreach (var id in new[] { "rpmGen", "otkGrav", "zu", "gkZts", "zuNdm", "azTrue", "tempZts" }) Assert.Equal("—", valid[id]);
        projector.Reset();
        f.Vectors5Bit[1] = 12; // inconsistent received format, despite configured enum
        var mismatch = row(f);
        Assert.Equal("—", mismatch["voltZts"]);
        Assert.Equal("—", mismatch["vibr"]);
    }
}