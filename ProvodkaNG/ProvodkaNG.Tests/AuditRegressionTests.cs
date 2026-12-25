using System.Net;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using System.Xml.Schema;
using ProvodkaNG.Core;
using ProvodkaNG.Core.Models;
using ProvodkaNG.Core.Native;
using ProvodkaNG.Core.Protocols.Wits;
using ProvodkaNG.Core.Transport;
using ProvodkaNG.Core.Witsml;
using ProvodkaNG.Desktop.ViewModels;
using Xunit;

namespace ProvodkaNG.Tests;

/// <summary>
/// Regression tests verifying fixes from CODE_AUDIT_FINDINGS.md, CODE_AUDIT_REVIEW.md,
/// and CODE_AUDIT_FIX_VERIFICATION.md (PNG-01, PNG-02, PNG-03, PNG-04).
/// </summary>
public sealed class AuditRegressionTests : IDisposable
{
    private readonly string _tempRoot;

    public AuditRegressionTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "ProvodkaNG_AuditTests_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
                Directory.Delete(_tempRoot, recursive: true);
        }
        catch
        {
            // Ignore Windows file cleanup timing
        }
    }

    [Fact]
    public async Task Png01_DeferredPersistence_HandlesConcurrentEventBursts_AndFlushesCleanlyOnDispose()
    {
        string stateFile = Path.Combine(_tempRoot, "state_png01.json");
        string projectRoot;

        using (var vm = new MainWindowViewModel(
            engineFactory: _ => new ConfigurableStubEngine(),
            uiDispatcher: a => a(),
            usoScanner: () => new UsoProbeResult("COM1", false, 0, DspStatusCode.PortOpenError),
            autoStart: false,
            stateFilePath: stateFile))
        {
            vm.DeferProjectDiskFlushes = true;
            vm.WellFieldName = "AuditField";
            vm.WellPadName = "P1";
            vm.WellName = "W1";
            vm.WellboreName = "WB1";
            var ws = vm.CreateProjectInDirectory(_tempRoot, timeZone: "+05:00", createNamedSubfolder: true);
            projectRoot = ws.RootDirectory;

            var runDlg = vm.BuildCreateRunDialogViewModel();
            runDlg.ToolfaceOffsetText = "0";
            runDlg.ToolfaceOffsetConfirmed = true;
            Assert.True(runDlg.TryBuildResult(out var runRes));
            vm.CreateRunFromDialogResult(runRes!);

            // Blast 80 concurrent event log entries across 4 background threads
            var tasks = Enumerable.Range(0, 4).Select(workerId => Task.Run(() =>
            {
                for (int i = 0; i < 20; i++)
                {
                    vm.AppendEventLog("ПОТОК", $"worker={workerId} item={i}");
                }
            })).ToArray();
            await Task.WhenAll(tasks);

            Assert.Null(vm.LastProjectDiskError);
        } // Dispose() must drain all pending coalesced writes

        var reloaded = new WitsmlProjectStore().OpenProject(projectRoot);
        Assert.Single(reloaded.Runs);
        int matching = reloaded.Runs[0].Messages.Count(m => m.Category == "ПОТОК");
        Assert.Equal(80, matching);
    }

    [Fact]
    public void Png01_DiskError_PreservesDirtyFlag_RetriesAfterRecovery_AndDrainsBeforeReopen()
    {
        string stateFile = Path.Combine(_tempRoot, "state_png01_err.json");
        using var vm = new MainWindowViewModel(
            engineFactory: _ => new ConfigurableStubEngine(),
            uiDispatcher: a => a(),
            usoScanner: () => new UsoProbeResult("COM1", false, 0, DspStatusCode.PortOpenError),
            autoStart: false,
            stateFilePath: stateFile);

        vm.DeferProjectDiskFlushes = true;
        vm.WellName = "ErrWell";
        vm.WellboreName = "WB1";
        var ws = vm.CreateProjectInDirectory(_tempRoot, timeZone: "+05:00", createNamedSubfolder: true);
        var runDlg = vm.BuildCreateRunDialogViewModel();
        runDlg.ToolfaceOffsetText = "0";
        runDlg.ToolfaceOffsetConfirmed = true;
        Assert.True(runDlg.TryBuildResult(out var runRes));
        vm.CreateRunFromDialogResult(runRes!);

        // 1. Force deterministic atomic write failure on message_run01.xml
        string collidingTmpDir = Path.Combine(ws.Runs[0].RunDirectory, "message_run01.xml.tmp");
        Directory.CreateDirectory(collidingTmpDir);

        vm.AppendEventLog("ДИСК", "Сообщение при сбое диска");
        vm.DrainPendingProjectWrites();
        Assert.False(string.IsNullOrWhiteSpace(vm.LastProjectDiskError));
        Assert.Contains("Ошибка записи", vm.StatusBanner);

        // 2. A subsequent successful flush of another document must NOT clear LastProjectDiskError while messages remain dirty
        vm.ProjectStore.AppendTimeLog(ws, ws.Runs[0], new TimeLogRecord { FrameNumber = 1, BitMdM = 100.0 }, flushImmediately: true);
        vm.DrainPendingProjectWrites();
        Assert.False(string.IsNullOrWhiteSpace(vm.LastProjectDiskError));

        // 3. Remove collision and retry -> dirty flag must have been preserved, error clears, and message reaches disk!
        Directory.Delete(collidingTmpDir, recursive: true);
        vm.DrainPendingProjectWrites();
        Assert.Null(vm.LastProjectDiskError);

        // 4. Queue a new deferred event and immediately reopen same project directory -> must drain BEFORE reading!
        vm.AppendEventLog("REOPEN", "Должно сохраниться до повторного открытия");
        var reopened = vm.LoadProjectFromDirectory(ws.RootDirectory);
        Assert.Contains(reopened.Runs[0].Messages, m => m.Category == "ДИСК" && m.MessageText.Contains("сбое диска"));
        Assert.Contains(reopened.Runs[0].Messages, m => m.Category == "REOPEN");
    }

    [Fact]
    public async Task Png01_ReopenRetainsUnflushedFrames_RefusesReopenOnDiskError_IsolatesRuns_AndProtectsDetachedOutbox()
    {
        string stateFile = Path.Combine(_tempRoot, "state_png01_s7.json");
        using var vm = new MainWindowViewModel(
            engineFactory: _ => new ConfigurableStubEngine(),
            uiDispatcher: a => a(),
            usoScanner: () => new UsoProbeResult("COM1", false, 0, DspStatusCode.PortOpenError),
            autoStart: false,
            stateFilePath: stateFile);

        // 1. Reproduce §7.2 A (ReopenMustRetainUnflushedFrame):
        //    DeferProjectDiskFlushes = false, feed 2 static frames (frame 2 does not hit 10-frame threshold)
        //    and immediately reopen -> BOTH frames MUST be persisted and reloaded!
        vm.DeferProjectDiskFlushes = false;
        vm.WellName = "ReopenFramesWell";
        vm.WellboreName = "WB1";
        var ws = vm.CreateProjectInDirectory(_tempRoot, timeZone: "+05:00", createNamedSubfolder: true);
        var runDlg = vm.BuildCreateRunDialogViewModel();
        runDlg.ToolfaceOffsetText = "0";
        runDlg.ToolfaceOffsetConfirmed = true;
        Assert.True(runDlg.TryBuildResult(out var runRes));
        vm.CreateRunFromDialogResult(runRes!);

        vm.RecordFrameToProject(MakeStaticFrame(frameNumber: 1, zuDeg: 11.1));
        vm.RecordFrameToProject(MakeStaticFrame(frameNumber: 2, zuDeg: 12.2));
        Assert.Equal(2, ws.Runs[0].TimeLogs.Count);

        var reopenedFrames = vm.LoadProjectFromDirectory(ws.RootDirectory);
        Assert.Equal(2, reopenedFrames.Runs[0].TimeLogs.Count);
        Assert.Equal(1, reopenedFrames.Runs[0].TimeLogs[0].FrameNumber);
        Assert.Equal(2, reopenedFrames.Runs[0].TimeLogs[1].FrameNumber);

        // Create run 2 up front while disk is healthy so we can verify multi-run dirty isolation
        var run2Dlg = vm.BuildCreateRunDialogViewModel();
        run2Dlg.ToolfaceOffsetText = "0";
        run2Dlg.ToolfaceOffsetConfirmed = true;
        Assert.True(run2Dlg.TryBuildResult(out var run2Res));
        vm.CreateRunFromDialogResult(run2Res!);
        vm.ProjectRunChips.Single(c => c.RunNumber == 1).SelectCommand.Execute(null);

        // 2. Reproduce §7.2 B (ReopenDuringDiskErrorMustNotSilentlyDropMessage):
        //    Create colliding message_run01.xml.tmp, log MUST_KEEP, confirm LastProjectDiskError,
        //    attempt reopen WITHOUT clearing error -> MUST throw IOException and preserve old workspace in memory!
        string collidingTmp = Path.Combine(reopenedFrames.Runs[0].RunDirectory, "message_run01.xml.tmp");
        Directory.CreateDirectory(collidingTmp);

        vm.AppendEventLog("CRITICAL", "MUST_KEEP");
        Assert.False(string.IsNullOrWhiteSpace(vm.LastProjectDiskError));
        Assert.Throws<IOException>(() => vm.LoadProjectFromDirectory(reopenedFrames.RootDirectory));
        Assert.Contains(reopenedFrames.Runs[0].Messages, m => m.MessageText == "MUST_KEEP");

        // Multi-run dirty isolation: switching to run 2 and writing cleanly must NOT erase run 1's failed error/dirty state
        vm.ProjectRunChips.Single(c => c.RunNumber == 2).SelectCommand.Execute(null);
        vm.AppendEventLog("RUN2", "run2 ok");
        Assert.False(string.IsNullOrWhiteSpace(vm.LastProjectDiskError));

        // Once run 1's disk collision is cleared, reopen succeeds and BOTH run 1's MUST_KEEP and run 2's message are on disk!
        Directory.Delete(collidingTmp, recursive: true);
        var recovered = vm.LoadProjectFromDirectory(reopenedFrames.RootDirectory);
        Assert.Null(vm.LastProjectDiskError);
        Assert.Equal(2, recovered.Runs.Count);
        Assert.Contains(recovered.Runs[0].Messages, m => m.MessageText == "MUST_KEEP");
        Assert.Contains(recovered.Runs[1].Messages, m => m.MessageText == "run2 ok");

        // 3. Detached old workspace with in-flight Outbox sweep must NOT overwrite reopened workspace's outbox.json
        var store = new WitsmlProjectStore();
        var oldWs = store.OpenProject(recovered.RootDirectory);
        store.EnqueueOutboxItem(oldWs, "trajectory:summary:old", "trajectory", "WMLS_UpdateInStore", "<trajectorys xmlns=\"http://www.witsml.org/schemas/1series\" version=\"1.4.1.1\"><trajectory uidWell=\"w\" uidWellbore=\"wb\" uid=\"t\"><!--old/--></trajectory></trajectorys>");
        store.SaveOutbox(oldWs);

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var staleClient = new WitsmlSoapOutboxClient(new GatedSoapHandler(
            onRequest: _ => started.TrySetResult(),
            waitGate: ct => gate.Task.WaitAsync(ct),
            responseXml: "<soap:Envelope xmlns:soap='http://schemas.xmlsoap.org/soap/envelope/'><soap:Body><WMLS_UpdateInStoreResponse><Result>1</Result><SuppMsgOut>OK</SuppMsgOut></WMLS_UpdateInStoreResponse></soap:Body></soap:Envelope>"));

        var staleSweep = staleClient.FlushOutboxAsync(oldWs, store, "https://witsml.example.local/WMLS.asmx");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(3));

        // Detach old workspace and write fresh outbox from reopened workspace
        oldWs.IsOutboxDetached = true;
        var freshWs = store.OpenProject(recovered.RootDirectory);
        store.EnqueueOutboxItem(freshWs, "trajectory:summary:fresh", "trajectory", "WMLS_UpdateInStore", "<trajectorys xmlns=\"http://www.witsml.org/schemas/1series\" version=\"1.4.1.1\"><trajectory uidWell=\"w\" uidWellbore=\"wb\" uid=\"t\"><!--fresh/--></trajectory></trajectorys>");
        store.SaveOutbox(freshWs);

        gate.TrySetResult();
        await staleSweep;

        var diskOutbox = store.LoadOutbox(recovered.RootDirectory, recovered.Wellbore.UidWellbore);
        Assert.Contains(diskOutbox, i => i.DeduplicationKey == "trajectory:summary:fresh");
    }

    [Fact]
    public async Task Png01_FailedProjectSwitchOrCreate_MustNotDetachActiveOutbox_AndDisposeDuringFlushIsSafe()
    {
        var store = new WitsmlProjectStore();
        using var vm = new MainWindowViewModel(
            engineFactory: _ => new ConfigurableStubEngine(),
            uiDispatcher: a => a(),
            usoScanner: () => new UsoProbeResult("COM1", false, 0, DspStatusCode.PortOpenError),
            autoStart: false,
            stateFilePath: Path.Combine(_tempRoot, "state_failed_switch.json"));
        vm.DeferProjectDiskFlushes = false;

        string projectsRoot = Path.Combine(_tempRoot, "FailedSwitchProjects");
        Directory.CreateDirectory(projectsRoot);
        var activeWs = vm.CreateProjectInDirectory(projectsRoot, timeZone: "+05:00", createNamedSubfolder: true);
        var runDlg = vm.BuildCreateRunDialogViewModel();
        runDlg.ToolfaceOffsetText = "0";
        runDlg.ToolfaceOffsetConfirmed = true;
        Assert.True(runDlg.TryBuildResult(out var runRes));
        vm.CreateRunFromDialogResult(runRes!);

        // 1. Failed LoadProjectFromDirectory (missing directory) MUST keep active workspace attached & writable
        string missingDir = Path.Combine(_tempRoot, "DoesNotExist_ProjectDir");
        Assert.ThrowsAny<Exception>(() => vm.LoadProjectFromDirectory(missingDir));
        Assert.Same(activeWs, vm.ActiveProject);
        Assert.False(activeWs.IsOutboxDetached);

        const string keyAfterFailedOpen = "trajectory:summary:after-failed-open";
        store.EnqueueOutboxItem(activeWs, keyAfterFailedOpen, "trajectory", "WMLS_UpdateInStore", "<trajectorys xmlns=\"http://www.witsml.org/schemas/1series\" version=\"1.4.1.1\"><trajectory uidWell=\"w\" uidWellbore=\"wb\" uid=\"t\"><!--ok1/--></trajectory></trajectorys>");
        store.SaveOutbox(activeWs);
        var diskAfterFailedOpen = store.LoadOutbox(activeWs.RootDirectory, activeWs.Wellbore.UidWellbore);
        Assert.Contains(diskAfterFailedOpen, i => i.DeduplicationKey == keyAfterFailedOpen);

        // 2. Failed CreateProjectInDirectory (well.xml.tmp collision) MUST keep active workspace attached & writable
        string conflictDir = Path.Combine(_tempRoot, "ConflictTargetDir");
        Directory.CreateDirectory(Path.Combine(conflictDir, "well.xml.tmp"));
        Assert.ThrowsAny<Exception>(() => vm.CreateProjectInDirectory(conflictDir, timeZone: "+05:00", createNamedSubfolder: false));
        Assert.Same(activeWs, vm.ActiveProject);
        Assert.False(activeWs.IsOutboxDetached);

        const string keyAfterFailedCreate = "trajectory:summary:after-failed-create";
        store.EnqueueOutboxItem(activeWs, keyAfterFailedCreate, "trajectory", "WMLS_UpdateInStore", "<trajectorys xmlns=\"http://www.witsml.org/schemas/1series\" version=\"1.4.1.1\"><trajectory uidWell=\"w\" uidWellbore=\"wb\" uid=\"t\"><!--ok2/--></trajectory></trajectorys>");
        store.SaveOutbox(activeWs);
        var diskAfterFailedCreate = store.LoadOutbox(activeWs.RootDirectory, activeWs.Wellbore.UidWellbore);
        Assert.Contains(diskAfterFailedCreate, i => i.DeduplicationKey == keyAfterFailedCreate);

        // And FlushOutboxAsync must still deliver queued items for the still-active workspace
        using (var okClient = new WitsmlSoapOutboxClient(new GatedSoapHandler(
            onRequest: _ => { },
            waitGate: _ => Task.CompletedTask,
            responseXml: "<soap:Envelope xmlns:soap='http://schemas.xmlsoap.org/soap/envelope/'><soap:Body><WMLS_UpdateInStoreResponse><Result>1</Result><SuppMsgOut>OK</SuppMsgOut></WMLS_UpdateInStoreResponse></soap:Body></soap:Envelope>")))
        {
            var summary = await okClient.FlushOutboxAsync(activeWs, store, "https://witsml.example.local/WMLS.asmx");
            Assert.True(summary.SentCount >= 2);
            Assert.Equal(0, summary.RemainingCount);
        }

        // 3. Disposing WitsmlSoapOutboxClient while a flush is in-flight MUST NOT throw ObjectDisposedException from _flushGate.Release()
        store.EnqueueOutboxItem(activeWs, "trajectory:summary:dispose-race", "trajectory", "WMLS_UpdateInStore", "<trajectorys xmlns=\"http://www.witsml.org/schemas/1series\" version=\"1.4.1.1\"><trajectory uidWell=\"w\" uidWellbore=\"wb\" uid=\"t\"><!--ok3/--></trajectory></trajectorys>");
        store.SaveOutbox(activeWs);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var racingClient = new WitsmlSoapOutboxClient(new GatedSoapHandler(
            onRequest: _ => started.TrySetResult(),
            waitGate: ct => release.Task.WaitAsync(ct),
            responseXml: "<soap:Envelope xmlns:soap='http://schemas.xmlsoap.org/soap/envelope/'><soap:Body><WMLS_UpdateInStoreResponse><Result>1</Result><SuppMsgOut>OK</SuppMsgOut></WMLS_UpdateInStoreResponse></soap:Body></soap:Envelope>"));

        var flushTask = racingClient.FlushOutboxAsync(activeWs, store, "https://witsml.example.local/WMLS.asmx");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        racingClient.Dispose();
        release.TrySetResult();
        var ex = await Record.ExceptionAsync(async () => await flushTask);
        Assert.True(ex is null || ex is OperationCanceledException, $"Unexpected exception on concurrent Dispose: {ex}");
    }

    private static unsafe FrameSnapshot MakeStaticFrame(int frameNumber, double zuDeg)
    {
        var native = new DspFrameDataNative
        {
            FrameNumber = frameNumber, FormatId = DspFrameFormat.StdRetr, SyncCorrPct = 90,
            PhasePolarity = 1, IsStaticMode = 1, ZuDeg = zuDeg, AzRawDeg = 100, AzKorrDeg = 100,
            AzTrueDeg = 100, OtkGravDeg = 45, OtkMagDeg = 45, OtkStatDeg = 45, GkZts = 50,
            Gx = 0.1, Gy = 0.2, Gz = 0.97, Hx = 10000, Hy = -3000, Hz = 48000,
            TempZts = 40, VoltZts = 3.4, RpmZts = 0, VibrZts = 0, BatteryPct = 90,
            ZuNdmDeg = double.NaN, GkUpNdm = double.NaN, GkDnNdm = double.NaN,
            WobNdm = double.NaN, TorqueNdm = double.NaN, PressNdm = double.NaN,
            TempNdm = double.NaN, PeakNdm = double.NaN, DuNdm = double.NaN,
            CrcValid = 1, StepH = 1, LastPikDrift = 0
        };
        return FrameSnapshot.FromNative(in native) with
        { Vectors5Bit = new byte[33], Reliabilities = Enumerable.Repeat((byte)95, 33).ToArray() };
    }

    [Fact]
    public async Task Png01_Png04_OutboxConcurrentUpdateDuringFlush_PreservesNewVersion_AndHandlesFailAndCancel()
    {
        var store = new WitsmlProjectStore();
        var ws = store.CreateProject(
            _tempRoot,
            new WellPassport { Name = "WellRace", TimeZone = "+05:00" },
            new WellborePassport { Name = "WbRace" });

        const string key = "trajectory:summary:wb-race";
        const string oldXml = "<trajectorys xmlns=\"http://www.witsml.org/schemas/1series\" version=\"1.4.1.1\"><trajectory uidWell=\"w\" uidWellbore=\"wb\" uid=\"t\"><!--old/--></trajectory></trajectorys>";
        const string newXml = "<trajectorys xmlns=\"http://www.witsml.org/schemas/1series\" version=\"1.4.1.1\"><trajectory uidWell=\"w\" uidWellbore=\"wb\" uid=\"t\"><!--new/--></trajectory></trajectorys>";

        store.EnqueueOutboxItem(ws, key, "trajectory", "WMLS_UpdateInStore", oldXml);
        store.SaveOutbox(ws);

        // 1. Reproduce P1 #1: enqueue newXml with same key WHILE oldXml HTTP request is in flight!
        var requestStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseResponse = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sentBodies = new List<string>();

        using var racingClient = new WitsmlSoapOutboxClient(new GatedSoapHandler(
            onRequest: body =>
            {
                sentBodies.Add(body);
                requestStarted.TrySetResult();
            },
            waitGate: ct => releaseResponse.Task.WaitAsync(ct),
            responseXml: "<soap:Envelope xmlns:soap='http://schemas.xmlsoap.org/soap/envelope/'><soap:Body><WMLS_UpdateInStoreResponse><Result>1</Result><SuppMsgOut>OK</SuppMsgOut></WMLS_UpdateInStoreResponse></soap:Body></soap:Envelope>"));

        var flushTask = racingClient.FlushOutboxAsync(ws, store, "https://witsml.example.local/WMLS.asmx");
        await requestStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));

        // Enqueue newer version while old request is in flight
        store.EnqueueOutboxItem(ws, key, "trajectory", "WMLS_UpdateInStore", newXml);

        // Now complete old request with Result=1
        releaseResponse.TrySetResult();
        var sweep1 = await flushTask;

        Assert.Equal(1, sweep1.SentCount);
        Assert.Single(sentBodies);
        Assert.Contains("old/", sentBodies[0]);
        Assert.DoesNotContain("new/", sentBodies[0]);

        // CRITICAL: newXml MUST still be pending in Outbox and persisted in outbox.json!
        var remaining = Assert.Single(ws.Outbox);
        Assert.Equal(newXml, remaining.XmlIn);
        Assert.Equal(OutboxStatus.Pending, remaining.Status);
        var persisted = Assert.Single(store.LoadOutbox(ws.RootDirectory, ws.Wellbore.UidWellbore));
        Assert.Equal(newXml, persisted.XmlIn);

        // 2. If old request FAILS while an even newer version arrives, new version must stay Pending (not Failed)
        const string newestXml = "<trajectorys xmlns=\"http://www.witsml.org/schemas/1series\" version=\"1.4.1.1\"><trajectory uidWell=\"w\" uidWellbore=\"wb\" uid=\"t\"><!--newest/--></trajectory></trajectorys>";
        var failStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFail = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var failingClient = new WitsmlSoapOutboxClient(new GatedSoapHandler(
            onRequest: _ => failStarted.TrySetResult(),
            waitGate: ct => releaseFail.Task.WaitAsync(ct),
            responseXml: "<soap:Envelope xmlns:soap='http://schemas.xmlsoap.org/soap/envelope/'><soap:Body><WMLS_UpdateInStoreResponse><Result>-405</Result><SuppMsgOut>ERR</SuppMsgOut></WMLS_UpdateInStoreResponse></soap:Body></soap:Envelope>"));

        var failTask = failingClient.FlushOutboxAsync(ws, store, "https://witsml.example.local/WMLS.asmx");
        await failStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        store.EnqueueOutboxItem(ws, key, "trajectory", "WMLS_UpdateInStore", newestXml);
        releaseFail.TrySetResult();
        await failTask;

        var afterFail = Assert.Single(ws.Outbox);
        Assert.Equal(newestXml, afterFail.XmlIn);
        Assert.Equal(OutboxStatus.Pending, afterFail.Status);

        // 3. Cancellation mid-flight must NOT drop the item from queue or disk
        using var cts = new CancellationTokenSource();
        var cancelStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var neverFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancelClient = new WitsmlSoapOutboxClient(new GatedSoapHandler(
            onRequest: _ => cancelStarted.TrySetResult(),
            waitGate: ct => neverFinish.Task.WaitAsync(ct),
            responseXml: string.Empty));

        var cancelTask = cancelClient.FlushOutboxAsync(ws, store, "https://witsml.example.local/WMLS.asmx", ct: cts.Token);
        await cancelStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelTask);
        Assert.Equal(newestXml, Assert.Single(ws.Outbox).XmlIn);
        Assert.Equal(newestXml, Assert.Single(store.LoadOutbox(ws.RootDirectory, ws.Wellbore.UidWellbore)).XmlIn);

        // 4. Subsequent clean sweep delivers newestXml and empties Outbox
        string finalSent = string.Empty;
        using var okClient = new WitsmlSoapOutboxClient(new CaptureSoapHandler(body => finalSent = body));
        var finalSweep = await okClient.FlushOutboxAsync(ws, store, "https://witsml.example.local/WMLS.asmx");
        Assert.Equal(1, finalSweep.SentCount);
        Assert.Contains("newest/", finalSent);
        Assert.Empty(ws.Outbox);
        Assert.Empty(store.LoadOutbox(ws.RootDirectory, ws.Wellbore.UidWellbore));
    }

    [Fact]
    public void Png02_NativeSerialTransport_RejectsUnsupportedBaudRates()
    {
        Assert.Equal(13u, NativeSerialTransport.MapLinuxBaud(9600));
        Assert.Equal(4097u, NativeSerialTransport.MapLinuxBaud(57600));
        Assert.Equal(4098u, NativeSerialTransport.MapLinuxBaud(115200));
        Assert.Throws<ArgumentOutOfRangeException>(() => NativeSerialTransport.MapLinuxBaud(12345));

        Assert.Equal(57600UL, NativeSerialTransport.ValidateMacOsBaud(57600));
        Assert.Throws<ArgumentOutOfRangeException>(() => NativeSerialTransport.ValidateMacOsBaud(12345));
    }

    [Fact]
    public async Task Png03_DspEngineClient_IsRunningSafeAfterDispose_ConcurrentBarrier_AndWitsGatewaySingleDispose()
    {
        // 1. Barrier-synchronized concurrent calls against real DspEngineClient while Dispose() fires
        for (int iter = 0; iter < 5; iter++)
        {
            var client = new DspEngineClient();
            Assert.False(client.IsRunning);
            using var barrier = new Barrier(4);
            var t1 = Task.Run(() =>
            {
                barrier.SignalAndWait();
                for (int i = 0; i < 100; i++) _ = client.IsRunning;
            });
            var t2 = Task.Run(() =>
            {
                barrier.SignalAndWait();
                for (int i = 0; i < 100; i++)
                {
                    try { _ = client.CurrentStepH; }
                    catch (ObjectDisposedException) { break; }
                }
            });
            var t3 = Task.Run(() =>
            {
                barrier.SignalAndWait();
                for (int i = 0; i < 50; i++)
                {
                    try { _ = client.SetPcFilterMode(0); }
                    catch (ObjectDisposedException) { break; }
                }
            });
            var t4 = Task.Run(() =>
            {
                barrier.SignalAndWait();
                client.Stop();
                client.Dispose();
                client.Dispose(); // idempotent
            });
            await Task.WhenAll(t1, t2, t3, t4);
            Assert.False(client.IsRunning);
        }

        // 2. WitsGatewayService.StopAsync must never double-dispose its active transport
        var createdTransports = new List<SingleDisposeGuardTransport>();
        using var gateway = new WitsGatewayService(
            customTransportFactory: _ =>
            {
                var t = new SingleDisposeGuardTransport();
                createdTransports.Add(t);
                return t;
            });

        await gateway.StartAsync(new WitsGatewayConfig
        {
            Mode = WitsTransportMode.TcpClient,
            Host = "127.0.0.1",
            Port = 5000,
            WatchdogTimeoutSec = 0,
            ReconnectDelayMs = 50
        });
        await Task.Delay(80);
        await gateway.StopAsync();

        Assert.NotEmpty(createdTransports);
        Assert.All(createdTransports, t => Assert.Equal(1, t.DisposeCount));
    }

    [Fact]
    public async Task Png03_MainWindowViewModel_DisposesEngineImmediatelyWhenSetUsoV2OptionsFails()
    {
        string stateFile = Path.Combine(_tempRoot, "state_png03_v2fail.json");
        var created = new List<ConfigurableStubEngine>();
        var openedSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using var vm = new MainWindowViewModel(
            engineFactory: _ =>
            {
                var eng = new ConfigurableStubEngine { SetV2Result = DspStatusCode.InvalidArg };
                created.Add(eng);
                openedSignal.TrySetResult();
                return eng;
            },
            uiDispatcher: a => a(),
            usoScanner: () => new UsoProbeResult("COM9", true, 5, DspStatusCode.Ok),
            autoStart: true,
            stateFilePath: stateFile);

        await openedSignal.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await Task.Delay(120);

        Assert.NotEmpty(created);
        Assert.All(created, e => Assert.True(e.Disposed));
    }

    [Fact]
    public async Task Png04_WitsmlTrajectoryRealXsdValidation_LegacyCompat_StationSync_AndOutboxMigration()
    {
        var ns = WitsmlXmlSerializer.Ns;
        var schemas = BuildStrictWitsml1411TrajectorySchemaSet();
        var store = new WitsmlProjectStore();
        var ws = store.CreateProject(
            _tempRoot,
            new WellPassport { Name = "WellXsd", TimeZone = "+05:00" },
            new WellborePassport { Name = "WbXsd" });
        var run1 = store.CreateNextRun(ws);

        var st1 = store.AddOrUpdateStation(ws, run1, new TrajectoryStationRecord
        {
            Uid = "st-approved-1",
            MdM = 500.0,
            BitMdM = 512.0,
            InclinationDeg = 15.0,
            AzimuthTrueDeg = 110.0,
            GTotal = 1.0025,
            HTotal = 51234.5,
            DipCalcDeg = 72.35,
            Gx = 0.2,
            Gy = -0.1,
            Gz = 0.9747,
            Hx = 12000,
            Hy = -4000,
            Hz = 49600,
            IsApproved = true
        });

        // 1. REAL XSD validation against WITSML 1.4.1.1 trajectory/station/extensionNameValue schema
        var trajDoc = XDocument.Load(Path.Combine(run1.RunDirectory, "trajectory_run01.xml"));
        var xsdErrors = ValidateAgainstSchema(trajDoc, schemas);
        Assert.Empty(xsdErrors);

        var stEl = trajDoc.Descendants(ns + "trajectoryStation").Single();
        Assert.Equal("magnetic MWD", stEl.Element(ns + "typeTrajStation")?.Value);
        Assert.Null(stEl.Element(ns + "gravTotalUncert"));
        Assert.Null(stEl.Element(ns + "magTotalUncert"));
        Assert.Null(stEl.Element(ns + "dipAngleUncert"));
        var stChildNames = stEl.Elements().Select(e => e.Name.LocalName).ToList();
        Assert.True(stChildNames.IndexOf("statusTrajStation") < stChildNames.IndexOf("rawData"),
            "<statusTrajStation> must precede <rawData> in WITSML 1.4.1.1 cs_trajectoryStation");
        Assert.All(trajDoc.Descendants(ns + "extensionNameValue"),
            ext => Assert.False(string.IsNullOrWhiteSpace(ext.Element(ns + "dataType")?.Value)));

        // Negative controls: our strict WITSML 1.4.1.1 XSD validator MUST reject invalid 'MWD',
        // invalid PrimitiveType values ('long', 'integer', 'int', 'date time'), invalid AccelerationLinearUom 'g',
        // wrong element order, and missing dataType
        var badTypeDoc = new XDocument(trajDoc);
        badTypeDoc.Descendants(ns + "typeTrajStation").Single().Value = "MWD";
        Assert.NotEmpty(ValidateAgainstSchema(badTypeDoc, schemas));

        foreach (string badPrimitive in new[] { "long", "integer", "int", "date time", "hexBinary" })
        {
            var badDataTypeDoc = new XDocument(trajDoc);
            badDataTypeDoc.Descendants(ns + "extensionNameValue").First().Element(ns + "dataType")!.Value = badPrimitive;
            Assert.NotEmpty(ValidateAgainstSchema(badDataTypeDoc, schemas));
        }

        // Removing mandatory Update-schema uom from extensionNameValue/value must also fail validation
        var missingUomDoc = new XDocument(trajDoc);
        missingUomDoc.Descendants(ns + "extensionNameValue").First().Element(ns + "value")!.Attribute("uom")!.Remove();
        Assert.NotEmpty(ValidateAgainstSchema(missingUomDoc, schemas));

        var badGravUomDoc = new XDocument(trajDoc);
        badGravUomDoc.Descendants(ns + "gravAxialRaw").Single().SetAttributeValue("uom", "g");
        Assert.NotEmpty(ValidateAgainstSchema(badGravUomDoc, schemas));

        var badExtDoc = new XDocument(trajDoc);
        badExtDoc.Descendants(ns + "extensionNameValue").First().Element(ns + "dataType")!.Remove();
        Assert.NotEmpty(ValidateAgainstSchema(badExtDoc, schemas));

        // Round-trip check
        var roundTripped = WitsmlXmlSerializer.DeserializeTrajectory(trajDoc).Single();
        Assert.Equal(1.0025, roundTripped.GTotal, 4);
        Assert.Equal(51234.5, roundTripped.HTotal, 1);
        Assert.Equal(72.35, roundTripped.DipCalcDeg, 2);

        // 2. Backward-compatible read of legacy ProvodkaNG XML (uidBhaRun extension & old *Uncert fields)
        var legacyDoc = XDocument.Parse("""
            <trajectorys xmlns="http://www.witsml.org/schemas/1series" version="1.4.1.1">
              <trajectory uidWell="w1" uidWellbore="wb1" uid="t1">
                <trajectoryStation uid="leg1">
                  <dTimStn>2026-12-01T10:00:00.000Z</dTimStn>
                  <md uom="m">400.00</md>
                  <incl uom="dega">10.00</incl>
                  <azi uom="dega">85.00</azi>
                  <gravTotalUncert uom="g">1.0031</gravTotalUncert>
                  <magTotalUncert uom="nT">50810.0</magTotalUncert>
                  <dipAngleUncert uom="dega">71.80</dipAngleUncert>
                  <commonData>
                    <extensionNameValue uid="ext-uidBhaRun"><name>uidBhaRun</name><value>bha-1</value></extensionNameValue>
                  </commonData>
                </trajectoryStation>
              </trajectory>
            </trajectorys>
            """);
        var legacySt = WitsmlXmlSerializer.DeserializeTrajectory(legacyDoc).Single();
        Assert.Equal(1.0031, legacySt.GTotal, 4);
        Assert.Equal(50810.0, legacySt.HTotal, 1);
        Assert.Equal(71.80, legacySt.DipCalcDeg, 2);

        // 3. External WITSML XML (real small uncertainties, NO ProvodkaNG extensions) must NOT misread *Uncert
        var externalDoc = XDocument.Parse("""
            <trajectorys xmlns="http://www.witsml.org/schemas/1series" version="1.4.1.1">
              <trajectory uidWell="ext-w" uidWellbore="ext-wb" uid="ext-t">
                <trajectoryStation uid="ext1">
                  <dTimStn>2026-12-01T10:00:00.000Z</dTimStn>
                  <md uom="m">400.00</md>
                  <incl uom="dega">10.00</incl>
                  <azi uom="dega">85.00</azi>
                  <gravTotalUncert uom="g">0.0020</gravTotalUncert>
                  <dipAngleUncert uom="dega">0.15</dipAngleUncert>
                  <magTotalUncert uom="nT">45.0</magTotalUncert>
                  <rawData>
                    <gravAxialRaw uom="g">1.0000</gravAxialRaw>
                    <gravTran1Raw uom="g">0.0000</gravTran1Raw>
                    <gravTran2Raw uom="g">0.0000</gravTran2Raw>
                    <magAxialRaw uom="nT">48000.0</magAxialRaw>
                    <magTran1Raw uom="nT">0.0</magTran1Raw>
                    <magTran2Raw uom="nT">0.0</magTran2Raw>
                  </rawData>
                </trajectoryStation>
              </trajectory>
            </trajectorys>
            """);
        var extSt = WitsmlXmlSerializer.DeserializeTrajectory(externalDoc).Single();
        Assert.Equal(1.0, extSt.GTotal, 3);
        Assert.Equal(48000.0, extSt.HTotal, 1);
        Assert.Equal(0.0, extSt.DipCalcDeg, 2);

        // 4. Multi-run overlap + unapprove + delete sync:
        //    Add st2 (600m) in run1, plus run2 station st1_overlap (500m) overlapping st1!
        var st2 = store.AddOrUpdateStation(ws, run1, new TrajectoryStationRecord
        {
            Uid = "st-approved-2", MdM = 600.0, BitMdM = 612.0, InclinationDeg = 20.0, AzimuthTrueDeg = 115.0, IsApproved = true
        });
        var run2 = store.CreateNextRun(ws);
        ws.Outbox.Clear();
        var st1Overlap = store.AddOrUpdateStation(ws, run2, new TrajectoryStationRecord
        {
            Uid = "st-run2-overlap", MdM = 500.0, BitMdM = 512.0, InclinationDeg = 16.0, AzimuthTrueDeg = 111.0, IsApproved = true
        });
        // st1 was superseded by st1Overlap -> Delete(st1) + Update(summary with st1Overlap + st2)
        Assert.Contains(ws.Outbox, i => i.SoapMethod == "WMLS_DeleteFromStore" && i.XmlIn.Contains(st1.Uid));
        Assert.Contains(ws.Outbox, i => i.SoapMethod == "WMLS_UpdateInStore" && i.XmlIn.Contains(st1Overlap.Uid));

        // Unapprove st1Overlap -> Delete(st1Overlap) + Update(summary restoring st1 and recalculating st2!)
        ws.Outbox.Clear();
        Assert.True(store.SetStationApproved(ws, st1Overlap.Uid, false));
        Assert.Equal(2, ws.Outbox.Count);
        Assert.Equal("WMLS_DeleteFromStore", ws.Outbox[0].SoapMethod);
        Assert.Contains(st1Overlap.Uid, ws.Outbox[0].XmlIn);
        Assert.Equal("WMLS_UpdateInStore", ws.Outbox[1].SoapMethod);
        Assert.Contains(st1.Uid, ws.Outbox[1].XmlIn);
        Assert.Contains(st2.Uid, ws.Outbox[1].XmlIn);

        // Re-approving st1Overlap before flush cancels its pending Delete
        Assert.True(store.SetStationApproved(ws, st1Overlap.Uid, true));
        Assert.DoesNotContain(ws.Outbox, i => i.SoapMethod == "WMLS_DeleteFromStore" && i.XmlIn.Contains(st1Overlap.Uid));

        // Delete remaining stations down to empty -> WMLS_DeleteFromStore with <QueryIn>
        ws.Outbox.Clear();
        Assert.True(store.DeleteStation(ws, st1Overlap.Uid));
        Assert.True(store.DeleteStation(ws, st1.Uid));
        ws.Outbox.Clear();
        Assert.True(store.DeleteStation(ws, st2.Uid));
        var delItem = Assert.Single(ws.Outbox);
        Assert.Equal("WMLS_DeleteFromStore", delItem.SoapMethod);
        Assert.Contains(st2.Uid, delItem.XmlIn);

        string capturedSoap = string.Empty;
        using var client = new WitsmlSoapOutboxClient(new CaptureSoapHandler(body => capturedSoap = body));
        var summary = await client.FlushOutboxAsync(ws, store, "https://witsml.example.local/WMLS.asmx");
        Assert.Equal(1, summary.SentCount);
        Assert.Empty(ws.Outbox);
        Assert.Contains("WMLS_DeleteFromStore", capturedSoap);
        Assert.Contains("<QueryIn>", capturedSoap);
        Assert.DoesNotContain("<XMLin>", capturedSoap);

        // 5. Multi-run depth log summary Outbox dedup + legacy outbox.json key migration on LoadOutbox
        ws.Outbox.Clear();
        store.AppendDepthLog(ws, run1, new DepthLogRecord { MdM = 500.0, BitMdM = 512.0, GkZts = 40.0 });
        store.AppendDepthLog(ws, run2, new DepthLogRecord { MdM = 600.0, BitMdM = 612.0, GkZts = 55.0 });
        Assert.Single(ws.Outbox);
        Assert.Equal($"log:depth:summary:{ws.Wellbore.UidWellbore}", ws.Outbox[0].DeduplicationKey);

        // Write legacy outbox.json with two old per-run keys for log-summary-depth -> LoadOutbox must collapse them to 1 wellbore key
        string legacyOutboxJson = $$"""
            [
              {
                "Id": "old1",
                "DeduplicationKey": "log:depth:{{run1.BhaRun.UidBhaRun}}",
                "WmlTypeIn": "log",
                "SoapMethod": "WMLS_UpdateInStore",
                "XmlIn": "<logs version=\"1.4.1.1\"><log uidWellbore=\"{{ws.Wellbore.UidWellbore}}\" uid=\"log-summary-depth-{{ws.Wellbore.UidWellbore}}\"><logData><data>100</data></logData></log></logs>",
                "CreatedUtc": "2026-12-20T10:00:00Z",
                "Status": 0
              },
              {
                "Id": "old2",
                "DeduplicationKey": "log:depth:{{run2.BhaRun.UidBhaRun}}",
                "WmlTypeIn": "log",
                "SoapMethod": "WMLS_UpdateInStore",
                "XmlIn": "<logs version=\"1.4.1.1\"><log uidWellbore=\"{{ws.Wellbore.UidWellbore}}\" uid=\"log-summary-depth-{{ws.Wellbore.UidWellbore}}\"><logData><data>200</data></logData></log></logs>",
                "CreatedUtc": "2026-12-20T11:00:00Z",
                "Status": 0
              }
            ]
            """;
        File.WriteAllText(Path.Combine(ws.RootDirectory, WitsmlProjectStore.OutboxFileName), legacyOutboxJson);
        var migrated = store.LoadOutbox(ws.RootDirectory, ws.Wellbore.UidWellbore);
        var singleMigrated = Assert.Single(migrated);
        Assert.Equal($"log:depth:summary:{ws.Wellbore.UidWellbore}", singleMigrated.DeduplicationKey);
        Assert.Equal("old2", singleMigrated.Id);
        Assert.Equal(1, singleMigrated.Version);
    }

    private static List<string> ValidateAgainstSchema(XDocument doc, XmlSchemaSet schemas)
    {
        var errors = new List<string>();
        doc.Validate(schemas, (_, e) => errors.Add(e.Message));
        return errors;
    }

    /// <summary>
    /// Strict Energistics WITSML 1.4.1.1 XSD subset for obj_trajectory / cs_trajectoryStation /
    /// cs_extensionNameValue / TrajStationType / TrajStationStatus / PrimitiveType.
    /// </summary>
    private static XmlSchemaSet BuildStrictWitsml1411TrajectorySchemaSet()
    {
        const string xsd = """
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema"
                       targetNamespace="http://www.witsml.org/schemas/1series"
                       xmlns:w="http://www.witsml.org/schemas/1series"
                       elementFormDefault="qualified">
              <xs:simpleType name="LengthUom">
                <xs:restriction base="xs:string">
                  <xs:enumeration value="m"/>
                  <xs:enumeration value="ft"/>
                  <xs:enumeration value="cm"/>
                  <xs:enumeration value="mm"/>
                  <xs:enumeration value="km"/>
                  <xs:enumeration value="in"/>
                  <xs:enumeration value="yd"/>
                </xs:restriction>
              </xs:simpleType>

              <xs:simpleType name="PlaneAngleUom">
                <xs:restriction base="xs:string">
                  <xs:enumeration value="dega"/>
                  <xs:enumeration value="rad"/>
                  <xs:enumeration value="seca"/>
                  <xs:enumeration value="mina"/>
                  <xs:enumeration value="ccgr"/>
                  <xs:enumeration value="cgr"/>
                  <xs:enumeration value="gon"/>
                </xs:restriction>
              </xs:simpleType>

              <xs:simpleType name="AnglePerLengthUom">
                <xs:restriction base="xs:string">
                  <xs:enumeration value="dega/30m"/>
                  <xs:enumeration value="dega/100ft"/>
                  <xs:enumeration value="dega/m"/>
                  <xs:enumeration value="dega/ft"/>
                  <xs:enumeration value="rad/m"/>
                </xs:restriction>
              </xs:simpleType>

              <xs:simpleType name="AccelerationLinearUom">
                <xs:restriction base="xs:string">
                  <xs:enumeration value="gn"/>
                  <xs:enumeration value="m/s2"/>
                  <xs:enumeration value="ft/s2"/>
                  <xs:enumeration value="cm/s2"/>
                  <xs:enumeration value="Gal"/>
                  <xs:enumeration value="mGal"/>
                  <xs:enumeration value="uGal"/>
                </xs:restriction>
              </xs:simpleType>

              <xs:simpleType name="MagneticFluxDensityUom">
                <xs:restriction base="xs:string">
                  <xs:enumeration value="nT"/>
                  <xs:enumeration value="T"/>
                  <xs:enumeration value="mT"/>
                  <xs:enumeration value="uT"/>
                  <xs:enumeration value="G"/>
                  <xs:enumeration value="mG"/>
                </xs:restriction>
              </xs:simpleType>

              <xs:complexType name="lengthMeasure">
                <xs:simpleContent>
                  <xs:extension base="xs:double">
                    <xs:attribute name="uom" type="w:LengthUom" use="required"/>
                  </xs:extension>
                </xs:simpleContent>
              </xs:complexType>

              <xs:complexType name="planeAngleMeasure">
                <xs:simpleContent>
                  <xs:extension base="xs:double">
                    <xs:attribute name="uom" type="w:PlaneAngleUom" use="required"/>
                  </xs:extension>
                </xs:simpleContent>
              </xs:complexType>

              <xs:complexType name="anglePerLengthMeasure">
                <xs:simpleContent>
                  <xs:extension base="xs:double">
                    <xs:attribute name="uom" type="w:AnglePerLengthUom" use="required"/>
                  </xs:extension>
                </xs:simpleContent>
              </xs:complexType>

              <xs:complexType name="accelerationLinearMeasure">
                <xs:simpleContent>
                  <xs:extension base="xs:double">
                    <xs:attribute name="uom" type="w:AccelerationLinearUom" use="required"/>
                  </xs:extension>
                </xs:simpleContent>
              </xs:complexType>

              <xs:complexType name="magneticFluxDensityMeasure">
                <xs:simpleContent>
                  <xs:extension base="xs:double">
                    <xs:attribute name="uom" type="w:MagneticFluxDensityUom" use="required"/>
                  </xs:extension>
                </xs:simpleContent>
              </xs:complexType>

              <xs:simpleType name="TrajStationType">
                <xs:restriction base="xs:string">
                  <xs:enumeration value="azimuth on plane"/>
                  <xs:enumeration value="build/turn rate to target"/>
                  <xs:enumeration value="casing seat"/>
                  <xs:enumeration value="casing shoe"/>
                  <xs:enumeration value="gyro inertial"/>
                  <xs:enumeration value="gyro MWD"/>
                  <xs:enumeration value="gyro north seeking"/>
                  <xs:enumeration value="magnetic MWD"/>
                  <xs:enumeration value="magnetic multi-shot"/>
                  <xs:enumeration value="magnetic single-shot"/>
                  <xs:enumeration value="tie in point"/>
                  <xs:enumeration value="unknown"/>
                </xs:restriction>
              </xs:simpleType>

              <xs:simpleType name="TrajStationStatus">
                <xs:restriction base="xs:string">
                  <xs:enumeration value="open"/>
                  <xs:enumeration value="position"/>
                  <xs:enumeration value="rejected"/>
                </xs:restriction>
              </xs:simpleType>

              <xs:simpleType name="PrimitiveType">
                <xs:restriction base="xs:string">
                  <xs:enumeration value="anyURI"/>
                  <xs:enumeration value="base64Binary"/>
                  <xs:enumeration value="boolean"/>
                  <xs:enumeration value="date"/>
                  <xs:enumeration value="dateTime"/>
                  <xs:enumeration value="double"/>
                  <xs:enumeration value="duration"/>
                  <xs:enumeration value="float"/>
                  <xs:enumeration value="gDay"/>
                  <xs:enumeration value="gMonth"/>
                  <xs:enumeration value="gMonthDay"/>
                  <xs:enumeration value="gYear"/>
                  <xs:enumeration value="gYearMonth"/>
                  <xs:enumeration value="string"/>
                  <xs:enumeration value="time"/>
                  <xs:enumeration value="unknown"/>
                </xs:restriction>
              </xs:simpleType>

              <xs:complexType name="extensionvalue">
                <xs:simpleContent>
                  <xs:extension base="xs:string">
                    <xs:attribute name="uom" use="required">
                      <xs:simpleType>
                        <xs:restriction base="xs:string">
                          <xs:minLength value="1"/>
                          <xs:maxLength value="24"/>
                        </xs:restriction>
                      </xs:simpleType>
                    </xs:attribute>
                  </xs:extension>
                </xs:simpleContent>
              </xs:complexType>

              <xs:complexType name="cs_extensionAny">
                <xs:sequence>
                  <xs:any namespace="##any" processContents="lax" minOccurs="0" maxOccurs="unbounded"/>
                </xs:sequence>
              </xs:complexType>

              <xs:complexType name="cs_extensionNameValue">
                <xs:sequence>
                  <xs:element name="name" type="xs:string"/>
                  <xs:element name="value" type="w:extensionvalue"/>
                  <xs:element name="dataType" type="w:PrimitiveType"/>
                </xs:sequence>
                <xs:attribute name="uid" type="xs:string" use="required"/>
              </xs:complexType>

              <xs:complexType name="cs_commonData">
                <xs:sequence>
                  <xs:element name="dTimCreation" type="xs:dateTime" minOccurs="0"/>
                  <xs:element name="dTimLastChange" type="xs:dateTime" minOccurs="0"/>
                  <xs:element name="extensionAny" type="w:cs_extensionAny" minOccurs="0"/>
                  <xs:element name="extensionNameValue" type="w:cs_extensionNameValue" minOccurs="0" maxOccurs="unbounded"/>
                </xs:sequence>
              </xs:complexType>

              <xs:complexType name="cs_stnTrajRawData">
                <xs:sequence>
                  <xs:element name="gravAxialRaw" type="w:accelerationLinearMeasure" minOccurs="0"/>
                  <xs:element name="gravTran1Raw" type="w:accelerationLinearMeasure" minOccurs="0"/>
                  <xs:element name="gravTran2Raw" type="w:accelerationLinearMeasure" minOccurs="0"/>
                  <xs:element name="magAxialRaw" type="w:magneticFluxDensityMeasure" minOccurs="0"/>
                  <xs:element name="magTran1Raw" type="w:magneticFluxDensityMeasure" minOccurs="0"/>
                  <xs:element name="magTran2Raw" type="w:magneticFluxDensityMeasure" minOccurs="0"/>
                </xs:sequence>
              </xs:complexType>

              <xs:complexType name="cs_trajectoryStation">
                <xs:sequence>
                  <xs:element name="dTimStn" type="xs:dateTime" minOccurs="0"/>
                  <xs:element name="typeTrajStation" type="w:TrajStationType"/>
                  <xs:element name="md" type="w:lengthMeasure"/>
                  <xs:element name="tvd" type="w:lengthMeasure" minOccurs="0"/>
                  <xs:element name="incl" type="w:planeAngleMeasure" minOccurs="0"/>
                  <xs:element name="azi" type="w:planeAngleMeasure" minOccurs="0"/>
                  <xs:element name="mtf" type="w:planeAngleMeasure" minOccurs="0"/>
                  <xs:element name="gtf" type="w:planeAngleMeasure" minOccurs="0"/>
                  <xs:element name="dispNs" type="w:lengthMeasure" minOccurs="0"/>
                  <xs:element name="dispEw" type="w:lengthMeasure" minOccurs="0"/>
                  <xs:element name="vertSect" type="w:lengthMeasure" minOccurs="0"/>
                  <xs:element name="dls" type="w:anglePerLengthMeasure" minOccurs="0"/>
                  <xs:element name="gravTotalUncert" type="w:accelerationLinearMeasure" minOccurs="0"/>
                  <xs:element name="dipAngleUncert" type="w:planeAngleMeasure" minOccurs="0"/>
                  <xs:element name="magTotalUncert" type="w:magneticFluxDensityMeasure" minOccurs="0"/>
                  <xs:element name="statusTrajStation" type="w:TrajStationStatus" minOccurs="0"/>
                  <xs:element name="rawData" type="w:cs_stnTrajRawData" minOccurs="0"/>
                  <xs:element name="commonData" type="w:cs_commonData" minOccurs="0"/>
                </xs:sequence>
                <xs:attribute name="uid" type="xs:string" use="required"/>
              </xs:complexType>

              <xs:element name="trajectorys">
                <xs:complexType>
                  <xs:sequence>
                    <xs:element name="trajectory" minOccurs="0" maxOccurs="unbounded">
                      <xs:complexType>
                        <xs:sequence>
                          <xs:element name="nameWell" type="xs:string"/>
                          <xs:element name="nameWellbore" type="xs:string"/>
                          <xs:element name="name" type="xs:string"/>
                          <xs:element name="mdMn" type="w:lengthMeasure" minOccurs="0"/>
                          <xs:element name="mdMx" type="w:lengthMeasure" minOccurs="0"/>
                          <xs:element name="magDeclUsed" type="w:planeAngleMeasure" minOccurs="0"/>
                          <xs:element name="gridCorUsed" type="w:planeAngleMeasure" minOccurs="0"/>
                          <xs:element name="aziRef" type="xs:string" minOccurs="0"/>
                          <xs:element name="trajectoryStation" type="w:cs_trajectoryStation" minOccurs="0" maxOccurs="unbounded"/>
                        </xs:sequence>
                        <xs:attribute name="uidWell" type="xs:string" use="required"/>
                        <xs:attribute name="uidWellbore" type="xs:string" use="required"/>
                        <xs:attribute name="uid" type="xs:string" use="required"/>
                      </xs:complexType>
                    </xs:element>
                  </xs:sequence>
                  <xs:attribute name="version" type="xs:string" use="required"/>
                </xs:complexType>
              </xs:element>
            </xs:schema>
            """;
        var set = new XmlSchemaSet();
        using var reader = XmlReader.Create(new StringReader(xsd));
        set.Add("http://www.witsml.org/schemas/1series", reader);
        set.Compile();
        return set;
    }

    private sealed class GatedSoapHandler(
        Action<string> onRequest,
        Func<CancellationToken, Task> waitGate,
        string responseXml) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string reqBody = request.Content is not null
                ? await request.Content.ReadAsStringAsync(cancellationToken)
                : string.Empty;
            onRequest(reqBody);
            await waitGate(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(responseXml, Encoding.UTF8, "text/xml")
            };
        }
    }

    private sealed class CaptureSoapHandler(Action<string> onRequest) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string reqBody = request.Content is not null
                ? await request.Content.ReadAsStringAsync(cancellationToken)
                : string.Empty;
            onRequest(reqBody);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "<soap:Envelope xmlns:soap='http://schemas.xmlsoap.org/soap/envelope/'><soap:Body><WMLS_DeleteFromStoreResponse><Result>1</Result><SuppMsgOut>OK</SuppMsgOut></WMLS_DeleteFromStoreResponse></soap:Body></soap:Envelope>",
                    Encoding.UTF8,
                    "text/xml")
            };
        }
    }

    private sealed class SingleDisposeGuardTransport : IByteTransport
    {
        private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _disposeCount;

        public int DisposeCount => Volatile.Read(ref _disposeCount);
        public bool IsConnected { get; private set; }
        public string EndpointLabel => "guard://test";

        public Task OpenAsync(CancellationToken ct = default)
        {
            IsConnected = true;
            return Task.CompletedTask;
        }

        public async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct = default)
        {
            using var reg = ct.Register(() => _closed.TrySetResult());
            await _closed.Task.ConfigureAwait(false);
            return 0;
        }

        public Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct = default) => Task.CompletedTask;

        public Task CloseAsync()
        {
            IsConnected = false;
            _closed.TrySetResult();
            return Task.CompletedTask;
        }

        public void Dispose()
        {
            int count = Interlocked.Increment(ref _disposeCount);
            if (count > 1)
                throw new ObjectDisposedException(nameof(SingleDisposeGuardTransport));
            IsConnected = false;
            _closed.TrySetResult();
        }
    }

    private sealed class ConfigurableStubEngine : IDspEngineClient
    {
        public DspStatusCode SetV2Result { get; init; } = DspStatusCode.Ok;
        public bool Disposed { get; private set; }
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
        public DspStatusCode SetUsoV2Options(UsoV2Options options) => SetV2Result;
        public DspStatusCode SetFrameMaxMode(bool enabled) => DspStatusCode.Ok;
        public void Dispose() => Disposed = true;
    }
}
