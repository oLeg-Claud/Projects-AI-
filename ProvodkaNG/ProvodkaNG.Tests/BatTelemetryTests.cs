using System.Xml.Linq;
using ProvodkaNG.Core.Models;
using ProvodkaNG.Core.Witsml;
using ProvodkaNG.Desktop.ViewModels;
using Xunit;

namespace ProvodkaNG.Tests;

public sealed class BatTelemetryTests
{
    [Fact]
    public void MissingTelemetryChannels_RemainMissingAfterLogRoundTrip()
    {
        var doc = WitsmlXmlSerializer.SerializeTimeLog(new(), new(), "test", "test",
            [new TimeLogRecord { ZuZtsDeg = double.NaN, AzTrueZtsDeg = double.NaN,
                GkZts = double.NaN, TempZtsC = double.NaN, RpmZts = double.NaN,
                OtkDeg = double.NaN, VoltZts = 22.3, VibrZts = 0 }]);
        var row = Assert.Single(WitsmlXmlSerializer.DeserializeTimeLog(doc));
        Assert.True(double.IsNaN(row.ZuZtsDeg));
        Assert.True(double.IsNaN(row.AzTrueZtsDeg));
        Assert.True(double.IsNaN(row.GkZts));
        Assert.True(double.IsNaN(row.TempZtsC));
        Assert.True(double.IsNaN(row.RpmZts));
        Assert.True(double.IsNaN(row.OtkDeg));
        Assert.Equal(22.3, row.VoltZts);
        Assert.Equal(0, row.VibrZts);
    }

    [Theory]
    [InlineData(255, 63, BatStatus.Timeout, "Таймаут BAT")]
    [InlineData(254, 62, BatStatus.CrcError, "Ошибка CRC BAT")]
    public void ErrorCodes_AreStatusesInDisplayAndLogs(int battery, int vibration, BatStatus status, string text)
    {
        using var vm = new MainWindowViewModel(autoStart: false,
            stateFilePath: Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".json"));
        var changed = new List<string?>();
        vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        vm.BatteryPct = battery;
        vm.VibrZts = vibration;
        Assert.Equal(text, vm.BatteryDisplay);
        Assert.Equal(text, vm.VibrationDisplay);
        Assert.Contains(nameof(vm.BatteryDisplay), changed);
        Assert.Contains(nameof(vm.VibrationDisplay), changed);

        var stamp = DateTimeOffset.Parse("2026-12-17T10:00:00Z");
        var row = new TimeLogRecord { BatteryPct = battery, VibrZts = vibration,
            VoltZts = 22.3, TimestampUtc = stamp, DepthReceivedUtc = stamp };
        var doc = WitsmlXmlSerializer.SerializeTimeLog(new(), new(), "test", "test", [row]);
        var fields = doc.Descendants(WitsmlXmlSerializer.Ns + "data").Single().Value.Split(',');
        Assert.Equal("", fields[12]);
        Assert.Equal("", fields[13]);
        var decoded = Assert.Single(WitsmlXmlSerializer.DeserializeTimeLog(doc));
        Assert.True(double.IsNaN(decoded.BatteryPct));
        Assert.True(double.IsNaN(decoded.VibrZts));
        Assert.Equal(status, decoded.BatteryStatus);
        Assert.Equal(status, decoded.VibrStatus);
        Assert.Equal(22.3, decoded.VoltZts);
        Assert.Equal(stamp, decoded.DepthReceivedUtc);

        var depth = WitsmlXmlSerializer.SerializeDepthLog(new(), new(), "test", "test",
            [new DepthLogRecord { VibrZts = vibration, MdM = 10, TimestampUtc = stamp }]);
        var depthRow = Assert.Single(WitsmlXmlSerializer.DeserializeDepthLog(depth));
        Assert.True(double.IsNaN(depthRow.VibrZts));
        Assert.Equal(status, depthRow.VibrStatus);

        vm.BatteryPct = 87;
        vm.VibrZts = 0;
        Assert.Equal("(87%)", vm.BatteryDisplay);
        Assert.Equal("V:0", vm.VibrationDisplay);
        row.BatteryPct = 87;
        row.VibrZts = 0;
        Assert.Equal(BatStatus.Valid, row.BatteryStatus);
        Assert.Equal(BatStatus.Valid, row.VibrStatus);
        Assert.Equal(0, row.VibrZts);
    }

    [Theory]
    [InlineData(255, 63, BatStatus.Timeout)]
    [InlineData(254, 62, BatStatus.CrcError)]
    [InlineData(0, 0, BatStatus.Valid)]
    public void LegacyLog_InfersStatusWithoutStatusColumns(int battery, int vibration, BatStatus status)
    {
        XNamespace ns = WitsmlXmlSerializer.Ns;
        var doc = new XDocument(new XElement(ns + "logs", new XElement(ns + "log",
            new XElement(ns + "logData", new XElement(ns + "data",
                $"2026-12-17T10:00:00Z,1,0,0,0,0,0,0,0,0,22.3,0,{vibration},{battery},100")))));
        var row = Assert.Single(WitsmlXmlSerializer.DeserializeTimeLog(doc));
        Assert.Equal(status, row.BatteryStatus);
        Assert.Equal(status, row.VibrStatus);
        Assert.Equal(status != BatStatus.Valid, double.IsNaN(row.BatteryPct));
        Assert.Equal(status != BatStatus.Valid, double.IsNaN(row.VibrZts));
    }
}
