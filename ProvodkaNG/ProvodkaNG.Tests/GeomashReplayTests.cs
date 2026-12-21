using ProvodkaNG.Core.Protocols.Geomash;
using ProvodkaNG.Desktop.ViewModels;
using Xunit;

namespace ProvodkaNG.Tests;

public sealed class GeomashReplayTests
{
    private static string Reference => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "geomash-5hz.txt"));

    [Fact]
    public void ReplayReference_ReportsCrcChannelsRepeatsAndComparison()
    {
        var replay = new GeomashTextReplay();
        var messages = Reference.Split('\n').SelectMany(replay.ProcessLine).ToArray();
        Assert.Equal(50, replay.NetworkPackets);
        Assert.Equal(29, replay.TelemetryPackets);
        Assert.Equal(29, replay.ReferenceMatches);
        Assert.Equal(2, replay.RepeatedBlocks);
        Assert.Equal(0, replay.ReferenceMismatches);
        Assert.Equal(0, replay.NetworkCrcErrors);
        Assert.Equal(0, replay.TelemetryCrcErrors);
        Assert.Equal(0, replay.ParseErrors);
        Assert.Contains(messages, m => m.Contains("Ch1=15, Ch2=30") && m.Contains("CRC16 OK"));
        Assert.Contains(messages, m => m.Contains("Повтор начального блока"));
    }

    [Fact]
    public void Replay_CorruptionIsCalculated_NotTrustedFromCrcOkText()
    {
        var replay = new GeomashTextReplay();
        string line = Reference.Split('\n')[0];
        var messages = replay.ProcessLine(line.Replace("60:3c:1e", "60:3c:1f")).ToArray();
        Assert.Equal(1, replay.NetworkCrcErrors);
        Assert.Equal(1, replay.TelemetryCrcErrors);
        Assert.Contains(messages, m => m.Contains("Ошибка CRC16"));
        Assert.Contains(messages, m => m.Contains("CRC32 ОШИБКА"));
        replay.ProcessLine("Net packet: ff:02 CRC OK").ToArray();
        Assert.Equal(1, replay.ParseErrors);
        Assert.Contains(replay.ProcessLine(line), m => m.Contains("Повтор сетевого счётчика"));
    }

    [Fact]
    public async Task ReplayViewModel_CancelRestartAndEmbeddedResource_WithoutEngine()
    {
        string folder = Path.Combine(Path.GetTempPath(), "GeomashReplay_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        int engines = 0;
        try
        {
            using var vm = new MainWindowViewModel(autoStart: false,
                stateFilePath: Path.Combine(folder, "state.json"), uiDispatcher: a => a(),
                engineFactory: _ => { engines++; throw new InvalidOperationException("Replay must not create an engine"); });
            using var resource = typeof(MainWindowViewModel).Assembly.GetManifestResourceStream("ProvodkaNG.Desktop.GeomashReference.txt");
            Assert.NotNull(resource);
            using var embedded = new StreamReader(resource!);
            Assert.Equal(Reference, await embedded.ReadToEndAsync());
            using var first = new StringReader(Reference);
            var pending = vm.ReplayGeomashTextAsync(first, "test", 100);
            Assert.True(vm.IsGeomashReplayRunning);
            vm.StopGeomashReplayCommand.Execute(null);
            await pending;
            Assert.False(vm.IsGeomashReplayRunning);
            Assert.Contains(vm.EventLogEntries, e => e.Category == "ТЕСТ ГЕОМАШ" && e.Message.StartsWith("Остановлено."));
            using var second = new StringReader(Reference);
            await vm.ReplayGeomashTextAsync(second, "test", 0);
            Assert.False(vm.IsGeomashReplayRunning);
            Assert.Contains(vm.EventLogEntries, e => e.Category == "ТЕСТ ГЕОМАШ" && e.Message.Contains("29 совпадений, 0 расхождений"));
            Assert.Equal(9, vm.Fid1.Samples.Length);
            Assert.Equal(10, vm.Fid3.Samples.Length);
            Assert.Equal(2, vm.Fid3.Samples.Sum(s => s.Repeats));
            Assert.Equal(10, vm.Fid6.Samples.Length);
            Assert.All(vm.Fid6.Samples, s => Assert.Equal(new[] { 15, 30, 22 }, s.Values));
            vm.Fid6.SourceIndex = 0;
            Assert.Empty(vm.Fid6.Samples);
            vm.Fid6.SourceIndex = 1;
            Assert.Equal(10, vm.Fid6.Samples.Length);
            Assert.Equal(0, engines);
        }
        finally { Directory.Delete(folder, true); }
    }
}
