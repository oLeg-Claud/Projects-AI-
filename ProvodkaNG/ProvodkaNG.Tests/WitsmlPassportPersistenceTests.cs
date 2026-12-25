using System.Net;
using System.Text;
using System.Xml.Linq;
using ProvodkaNG.Core;
using ProvodkaNG.Core.Models;
using ProvodkaNG.Core.Native;
using ProvodkaNG.Core.Witsml;
using ProvodkaNG.Desktop.ViewModels;
using Xunit;

namespace ProvodkaNG.Tests;

public sealed class WitsmlPassportPersistenceTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("ProvodkaPassportPersistence_").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch { }
    }

    private MainWindowViewModel MakeVm() =>
        new(engineFactory: _ => new StubEngine(), uiDispatcher: a => a(),
            usoScanner: () => new UsoProbeResult("mock", false, 0, DspStatusCode.PortOpenError),
            autoStart: false, stateFilePath: Path.Combine(_root, "ui.json"));

    private string SetupProject(bool legacy)
    {
        var store = new WitsmlProjectStore();
        var ws = store.CreateProject(Path.Combine(_root, "project"),
            new WellPassport { Field = "Audit", Name = "WELL", TimeZone = "+05:00" },
            new WellborePassport { Name = "WB" },
            new BhaRunPassport { RunNumber = 7, ToolfaceOffsetDeg = -15.125, StartMdM = 1200, EndMdM = 1300 },
            createNamedSubfolder: false);
        var run = ws.GetActiveRun()!;
        store.AddOrUpdateStation(ws, run, new TrajectoryStationRecord
        {
            Uid="st-test", MdM=1250, BitMdM=1263, InclinationDeg=10, AzimuthTrueDeg=90,
            RunNumber=7, UidBhaRun=run.BhaRun.UidBhaRun, IsApproved=true, Comment="test station"
        });
        store.AppendDepthLog(ws, run, new DepthLogRecord { MdM = 1250, BitMdM = 1263, GkZts = 58.2 });
        if (legacy)
        {
            var path = Path.Combine(ws.RootDirectory, "well.xml");
            var doc = XDocument.Load(path);
            doc.Descendants(WitsmlXmlSerializer.Ns + "timeZone").Single().Remove();
            doc.Save(path);
        }
        return ws.RootDirectory;
    }

    private static CreateRunDialogResult Next(MainWindowViewModel vm)
    {
        var dlg = vm.BuildCreateRunDialogViewModel();
        dlg.ToolfaceOffsetText = "12.5";
        dlg.ToolfaceOffsetConfirmed = true;
        Assert.True(dlg.TryBuildResult(out var result));
        return result!;
    }

    [Theory]
    [InlineData(true, "well.xml")]
    [InlineData(true, "wellbore.xml")]
    [InlineData(false, "well.xml")]
    [InlineData(false, "wellbore.xml")]
    public async Task FailedPassportWrite_BlocksRunAndSoap_PreservesDataAndAllowsExplicitRetry(bool legacy, string collisionFile)
    {
        using var vm = MakeVm();
        string dir = SetupProject(legacy);
        var ws = vm.LoadProjectFromDirectory(dir);
        var oldZone = ws.Well.TimeZone;
        var oldPassport = ws.Well;
        string original = File.ReadAllText(Path.Combine(dir, "well.xml"));
        string rawPath = Path.Combine(ws.GetActiveRun()!.RawDirectory, "keep.raw");
        File.WriteAllBytes(rawPath, new byte[] { 1, 2, 3 });
        int pendingBefore = vm.ProjectStore.GetOutboxCount(ws);
        Assert.True(pendingBefore > 0);
        Assert.Equal(!legacy, vm.ProjectStore.HasPersistedWellTimeZone(ws));

        vm.WellTimeZone = "+06:30";
        vm.WellPadName = "new-pad";
        var next = Next(vm);
        Assert.Throws<InvalidOperationException>(() => vm.CreateRunFromDialogResult(next));

        // Cross-platform deterministic failure of the actual atomic file writer.
        string collision = Path.Combine(dir, collisionFile + ".tmp");
        Directory.CreateDirectory(collision);
        vm.SaveProjectDocumentsCommand.Execute(null);

        Assert.Contains("Не удалось сохранить", vm.StatusBanner);
        Assert.True(vm.WellTimeZoneMissing);
        Assert.True(vm.CanSaveProjectDocuments);
        Assert.True(vm.HasUnsavedProjectChanges);
        Assert.True(ws.HasPassportSaveFailure);
        Assert.True(ws.IsProjectSaveIncomplete);
        Assert.False(vm.ProjectStore.HasPersistedWellTimeZone(ws));
        Assert.Same(ws, vm.ActiveProject);
        Assert.Same(oldPassport, ws.Well);
        Assert.Equal(oldZone, ws.Well.TimeZone);
        Assert.Equal(original, File.ReadAllText(Path.Combine(dir, "well.xml")));
        Assert.Equal("+06:30", vm.WellTimeZone);
        Assert.Equal("new-pad", vm.WellPadName);
        Assert.Single(ws.Runs);
        Assert.False(Directory.Exists(Path.Combine(dir, WitsmlProjectStore.FormatRunFolderName(8))));
        Assert.Equal(new byte[] {1,2,3}, File.ReadAllBytes(rawPath));

        Assert.Throws<InvalidOperationException>(() => vm.CreateRunFromDialogResult(next));
        Assert.Throws<InvalidOperationException>(() => vm.ProjectStore.CreateNextRun(ws));
        using var handler = new MockSoap();
        using var client = new WitsmlSoapOutboxClient(handler);
        var blocked = await client.FlushOutboxAsync(ws, vm.ProjectStore, "http://example.invalid/mock");
        Assert.Equal(0, handler.Sends);
        Assert.Equal(0, blocked.SentCount);
        Assert.Equal(pendingBefore, vm.ProjectStore.GetOutboxCount(ws));

        Directory.Delete(collision);
        vm.SaveProjectDocumentsCommand.Execute(null);
        Assert.False(ws.HasPassportSaveFailure);
        Assert.False(ws.IsProjectSaveIncomplete);
        Assert.False(vm.WellTimeZoneMissing);
        Assert.False(vm.HasUnsavedProjectChanges);
        Assert.Equal("+06:30", ws.Well.TimeZone);
        Assert.True(vm.ProjectStore.HasPersistedWellTimeZone(ws));
        Assert.Equal("+06:30", vm.ProjectStore.OpenProject(dir).Well.TimeZone);
        Assert.Equal("new-pad", vm.ProjectStore.OpenProject(dir).Well.Pad);
        Assert.Single(ws.Runs);

        var sent = await client.FlushOutboxAsync(ws, vm.ProjectStore, "http://example.invalid/mock");
        Assert.Equal(pendingBefore, sent.SentCount);
        Assert.Equal(pendingBefore, handler.Sends);
        Assert.Equal(0, vm.ProjectStore.GetOutboxCount(ws));
        vm.CreateRunFromDialogResult(next);
        var reopened = vm.ProjectStore.OpenProject(dir);
        Assert.Equal(2, reopened.Runs.Count);
        Assert.Equal(-15.125, reopened.Runs[0].BhaRun.ToolfaceOffsetDeg, 6);
        Assert.Equal(12.5, reopened.Runs[1].BhaRun.ToolfaceOffsetDeg, 6);
        Assert.Equal("st-test", Assert.Single(reopened.Runs[0].Stations).Uid);
        Assert.Equal(58.2, Assert.Single(reopened.Runs[0].DepthLogs).GkZts, 3);
        Assert.Equal(new byte[] {1,2,3}, File.ReadAllBytes(rawPath));
    }

    [Fact]
    public async Task MissingZone_CannotBeInventedByFolderFallbackOrInMemoryEdit()
    {
        using var vm = MakeVm();
        var dest = Path.Combine(_root, "implicit");
        Assert.Empty(vm.WellTimeZone);
        Assert.Throws<InvalidOperationException>(() => vm.CreateProjectInDirectory(dest, timeZone: "", createNamedSubfolder: false));
        Assert.False(Directory.Exists(dest));
        vm.PickProjectFolderAsync = _ => Task.FromResult<string?>(dest);
        await vm.CreateProjectCommand.ExecuteAsync(null);
        Assert.False(Directory.Exists(dest));

        string dir = SetupProject(legacy: true);
        var old = vm.LoadProjectFromDirectory(dir);
        Assert.Throws<InvalidOperationException>(() => vm.ProjectStore.CreateNextRun(old));
        old.Well.TimeZone = "+05:00"; // direct caller changes a public model, but not the saved passport
        Assert.False(vm.ProjectStore.HasPersistedWellTimeZone(old));
        Assert.Throws<InvalidOperationException>(() => vm.ProjectStore.CreateNextRun(old));

        using var handler = new MockSoap();
        using var client = new WitsmlSoapOutboxClient(handler);
        var blocked = await client.FlushOutboxAsync(old, vm.ProjectStore, "http://example.invalid/mock");
        Assert.Equal(0, blocked.SentCount);
        Assert.Equal(0, handler.Sends);

        // An explicitly provided UTC zone is legal (and need not be the same as the
        // old editable well's timezone).
        var valid = vm.CreateProjectInDirectory(dest, timeZone: "Z", createNamedSubfolder:false);
        Assert.Equal("Z", valid.Well.TimeZone);
        Assert.Equal("Z", vm.WellTimeZone);
        Assert.True(vm.ProjectStore.HasPersistedWellTimeZone(valid));

        // Even with a previous valid well loaded and its timezone shown, a missing
        // dialog must not silently reuse the previous well's zone or call the folder picker.
        string nextDir = Path.Combine(_root, "implicit-next");
        int folderPickCalls = 0;
        vm.PickProjectFolderAsync = _ => { folderPickCalls++; return Task.FromResult<string?>(nextDir); };
        await vm.CreateProjectCommand.ExecuteAsync(null);
        Assert.Equal(0, folderPickCalls);
        Assert.Contains("диалог", vm.StatusBanner);
        Assert.Same(valid, vm.ActiveProject);
        Assert.False(Directory.Exists(nextDir));
        Assert.Throws<InvalidOperationException>(() =>
            vm.CreateProjectInDirectory(nextDir, timeZone: "", createNamedSubfolder: false));
        Assert.False(Directory.Exists(nextDir));
    }

    [Fact]
    public async Task FailedRunDocumentWrite_FencesSubsequentRunCreationAndDispatchUntilRetry()
    {
        using var vm = MakeVm();
        var dir = SetupProject(false);
        var ws = vm.LoadProjectFromDirectory(dir);
        var next = Next(vm);
        string collision = Path.Combine(ws.GetActiveRun()!.RunDirectory, "bharun.xml.tmp");
        Directory.CreateDirectory(collision);
        Assert.Throws<InvalidOperationException>(() => vm.CreateRunFromDialogResult(next));
        Assert.True(ws.IsProjectSaveIncomplete);
        Assert.True(vm.CanSaveProjectDocuments);
        Assert.Single(ws.Runs);
        using var handler = new MockSoap();
        using var client = new WitsmlSoapOutboxClient(handler);
        Assert.Equal(0, (await client.FlushOutboxAsync(ws, vm.ProjectStore, "http://example.invalid/mock")).SentCount);
        Assert.Equal(0, handler.Sends);
        Directory.Delete(collision);
        vm.SaveProjectDocumentsCommand.Execute(null);
        Assert.True(vm.ProjectStore.HasPersistedWellTimeZone(ws));
        Assert.False(ws.IsProjectSaveIncomplete);
        vm.CreateRunFromDialogResult(next);
        Assert.Equal(2,ws.Runs.Count);
    }

    [Fact]
    public async Task ConcurrentWaitingFlush_StopsAfterFirstInFlightRequestIfSaveFails()
    {
        using var vm = MakeVm();
        string dir = SetupProject(false);
        var ws = vm.LoadProjectFromDirectory(dir);
        int pending = vm.ProjectStore.GetOutboxCount(ws);
        Assert.True(pending >= 2);
        using var handler = new MockSoap(holdFirst: true);
        using var client = new WitsmlSoapOutboxClient(handler);
        var first = client.FlushOutboxAsync(ws, vm.ProjectStore, "http://example.invalid/mock");
        await handler.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var second = client.FlushOutboxAsync(ws, vm.ProjectStore, "http://example.invalid/mock");

        string collision = Path.Combine(dir, "well.xml.tmp");
        Directory.CreateDirectory(collision);
        try
        {
            vm.WellTimeZone = "+06:30";
            vm.SaveProjectDocumentsCommand.Execute(null);
            Assert.False(vm.ProjectStore.HasPersistedWellTimeZone(ws));
        }
        finally { handler.Release.TrySetResult(); }
        var a = await first.WaitAsync(TimeSpan.FromSeconds(5));
        var b = await second.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, a.SentCount);
        Assert.Equal(0, b.SentCount);
        Assert.Equal(1, handler.Sends);
        Assert.Equal(pending - 1, vm.ProjectStore.GetOutboxCount(ws));
        Directory.Delete(collision);

        vm.SaveProjectDocumentsCommand.Execute(null);
        var c = await client.FlushOutboxAsync(ws, vm.ProjectStore, "http://example.invalid/mock");
        Assert.Equal(pending - 1, c.SentCount);
    }

    private sealed class MockSoap(bool holdFirst = false) : HttpMessageHandler
    {
        public int Sends { get; private set; }
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            Sends++;
            if (holdFirst && Sends == 1) { Entered.TrySetResult(); await Release.Task.WaitAsync(ct); }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("<Envelope><Body><Response><Result>1</Result><SuppMsgOut>OK</SuppMsgOut></Response></Body></Envelope>", Encoding.UTF8, "text/xml")
            };
        }
    }

    private sealed class StubEngine : IDspEngineClient
    {
        public bool IsRunning => false;
        public string SimdIsa => "Stub";
        public double CurrentStepH => 1.0;
        public event EventHandler<ToolfaceReading>? ToolfaceReceived { add { } remove { } }
        public event EventHandler<VectorReading>? VectorDecoded { add { } remove { } }
        public event EventHandler<FrameSnapshot>? FrameCompleted { add { } remove { } }
        public event EventHandler<SignalSnapshot>? SignalBlockReceived { add { } remove { } }
        public DspStatusCode Configure(DspSettings settings) => DspStatusCode.Ok;
        public int LoadFirFile(string path) => 0;
        public DspStatusCode Start() => DspStatusCode.Ok;
        public void Stop() { }
        public DspStatusCode PushSamples(ReadOnlySpan<double> samples, bool overflowFlag = false) => DspStatusCode.Ok;
        public FrameSnapshot? GetLastFrame() => null;
        public DspStatusCode SetUsoV2Options(UsoV2Options options) => DspStatusCode.Ok;
        public DspStatusCode SetFrameMaxMode(bool enabled) => DspStatusCode.Ok;
        public void Dispose() { }
    }
}
