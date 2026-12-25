using System.Buffers.Binary;
using System.Net;
using System.Text;
using System.Xml.Linq;
using ProvodkaNG.Core;
using ProvodkaNG.Core.Depth;
using ProvodkaNG.Core.Export;
using ProvodkaNG.Core.Models;
using ProvodkaNG.Core.Native;
using ProvodkaNG.Core.Witsml;
using ProvodkaNG.Desktop.ViewModels;
using Xunit;

namespace ProvodkaNG.Tests;

public sealed class WitsmlDepthExportTests : IDisposable
{
    private readonly string _tempRoot;

    public WitsmlDepthExportTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "ProvodkaNG_Phase2Tests_" + Guid.NewGuid().ToString("N")[..8]);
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
            // Ignore cleanup lock on Windows
        }
    }

    [Fact]
    public void WitsmlProjectStore_CreateAndReopen_PreservesHierarchyUidsAndPassports()
    {
        var store = new WitsmlProjectStore();
        var well = new WellPassport
        {
            Field = "Приобское",
            Pad = "Куст 12",
            Name = "Скв 1205",
            OperatorName = "Газпромнефть",
            TimeZone = "+05:00",
            AltitudeM = 74.5
        };
        var wb = new WellborePassport
        {
            Name = "Ствол 1",
            RefHopNt = 54200.0,
            RefDipDeg = 74.25,
            RefDecDeg = 12.4,
            MeridianConvergenceDeg = -1.15,
            RefAzOpDeg = 45.0,
            PlannedMdM = 3450.0
        };
        var run1 = new BhaRunPassport
        {
            BhaDescription = "КНБК 215.9 ЗТС+НДМ",
            BitDiameterMm = 215.9,
            Offsets = new SensorOffsets { MkonecZtsM = 13.2, MkonecGkZtsM = 15.1, MkonecNdmM = 2.4 }
        };

        var created = store.CreateProject(_tempRoot, well, wb, run1, createNamedSubfolder: true);

        Assert.True(Directory.Exists(created.RootDirectory));
        Assert.Contains("Заезд_Приобское_Куст_12_Скв_1205_Ствол_1", Path.GetFileName(created.RootDirectory));
        Assert.True(File.Exists(Path.Combine(created.RootDirectory, "well.xml")));
        Assert.True(File.Exists(Path.Combine(created.RootDirectory, "wellbore.xml")));
        Assert.True(File.Exists(Path.Combine(created.RootDirectory, "trajectory_survey.xml")));
        Assert.True(File.Exists(Path.Combine(created.RootDirectory, "log_summary_depth.xml")));
        Assert.True(File.Exists(Path.Combine(created.RootDirectory, "Рейс_01", "bharun.xml")));
        Assert.True(File.Exists(Path.Combine(created.RootDirectory, "Рейс_01", "trajectory_run01.xml")));
        Assert.True(File.Exists(Path.Combine(created.RootDirectory, "Рейс_01", "log_depth_run01.xml")));
        Assert.True(File.Exists(Path.Combine(created.RootDirectory, "Рейс_01", "log_time_run01.xml")));
        Assert.False(File.Exists(Path.Combine(created.RootDirectory, "Рейс_01", "message_run01.xml"))); // created lazily after the first real message
        Assert.True(Directory.Exists(Path.Combine(created.RootDirectory, "Рейс_01", "raw")));

        // Verify strict WITSML 1.4.1.1 namespace & version
        var wellXml = XDocument.Load(Path.Combine(created.RootDirectory, "well.xml"));
        Assert.Equal("http://www.witsml.org/schemas/1series", wellXml.Root?.Name.NamespaceName);
        Assert.Equal("1.4.1.1", wellXml.Root?.Attribute("version")?.Value);

        var reopened = store.OpenProject(created.RootDirectory);
        Assert.Equal(created.Well.UidWell, reopened.Well.UidWell);
        Assert.Equal(created.Wellbore.UidWellbore, reopened.Wellbore.UidWellbore);
        Assert.Equal(54200.0, reopened.Wellbore.RefHopNt, 2);
        Assert.Equal(74.25, reopened.Wellbore.RefDipDeg, 2);
        Assert.Equal(12.4, reopened.Wellbore.RefDecDeg, 2);
        Assert.Single(reopened.Runs);
        Assert.Equal(13.2, reopened.Runs[0].BhaRun.Offsets.MkonecZtsM, 3);
        Assert.Equal(15.1, reopened.Runs[0].BhaRun.Offsets.MkonecGkZtsM, 3);
        Assert.Equal(2.4, reopened.Runs[0].BhaRun.Offsets.MkonecNdmM, 3);
    }

    [Fact]
    public async Task RunCreationCommand_RequiresMeasuredOffsetForEveryRun_AndRetainsItOnReopen()
    {
        using var vm = new MainWindowViewModel(
            engineFactory: _ => new StubEngineClient(), uiDispatcher: a => a(),
            usoScanner: () => new UsoProbeResult("COM1", false, 0, DspStatusCode.PortOpenError),
            autoStart: false, stateFilePath: Path.Combine(_tempRoot, "dialog-state.json"));
        var project = vm.CreateProjectInDirectory(_tempRoot, timeZone: "+05:00", createNamedSubfolder: true);

        // No modal or user cancellation must never create a zero-offset run.
        await vm.CreateNewRunCommand.ExecuteAsync(null);
        Assert.Empty(project.Runs);
        vm.ShowCreateRunDialogAsync = _ => Task.FromResult<CreateRunDialogResult?>(null);
        await vm.CreateNewRunCommand.ExecuteAsync(null);
        Assert.Empty(project.Runs);

        int calls = 0;
        vm.ShowCreateRunDialogAsync = dlg =>
        {
            calls++;
            Assert.Equal(calls, dlg.NextRunNumber);
            Assert.Empty(dlg.ToolfaceOffsetText);
            Assert.False(dlg.CanCreate);
            dlg.ToolfaceOffsetText = "NaN";
            dlg.ToolfaceOffsetConfirmed = true;
            Assert.False(dlg.TryBuildResult(out _));
            dlg.ToolfaceOffsetText = calls == 1 ? "-3,123456789012345" : "0";
            Assert.False(dlg.ToolfaceOffsetConfirmed); // editing the sign/value invalidates confirmation
            Assert.False(dlg.TryBuildResult(out _));
            dlg.ToolfaceOffsetConfirmed = true;
            Assert.True(dlg.TryBuildResult(out var result));
            return Task.FromResult(result);
        };
        await vm.CreateNewRunCommand.ExecuteAsync(null);
        await vm.CreateNewRunCommand.ExecuteAsync(null);
        Assert.Equal(2, calls);
        var reopened = vm.ProjectStore.OpenProject(project.RootDirectory);
        Assert.Collection(reopened.Runs,
            r => Assert.Equal(-3.123456789012345, r.BhaRun.ToolfaceOffsetDeg),
            r => Assert.Equal(0.0, r.BhaRun.ToolfaceOffsetDeg));
    }

    [Fact]
    public void BhaRunOffset_LegacyAbsentIsZero_ButMalformedValueDoesNotSilentlyBecomeZero()
    {
        var doc = WitsmlXmlSerializer.SerializeBhaRun(new BhaRunPassport { ToolfaceOffsetDeg = -23.5 }, "W", "B");
        var field = doc.Descendants().Single(e => e.Name.LocalName == "toolfaceOffsetDeg");
        Assert.Equal("dega", (string?)field.Attribute("uom"));
        foreach (var invalid in new[] { "", "bad", "NaN", "Infinity" })
        {
            field.Value = invalid;
            Assert.Throws<InvalidDataException>(() => WitsmlXmlSerializer.DeserializeBhaRun(doc));
        }
        field.Value = "25";
        field.SetAttributeValue("uom", "rad");
        Assert.Throws<InvalidDataException>(() => WitsmlXmlSerializer.DeserializeBhaRun(doc));
        field.Remove();
        Assert.Equal(0.0, WitsmlXmlSerializer.DeserializeBhaRun(doc).ToolfaceOffsetDeg);
    }

    [Fact]
    public void WitsmlXmlSerializer_ConformsToWitsml1411XsdRules_AndBlocksEmptyLogOutbox()
    {
        var ns = WitsmlXmlSerializer.Ns;
        var store = new WitsmlProjectStore();
        var well = new WellPassport
        {
            Field = "Приобское",
            Pad = "Куст 12",
            Name = "Скв 1205",
            OperatorName = "", // empty str32 -> MUST be omitted
            Region = "   ",    // whitespace str32 -> MUST be omitted
            TimeZone = "+05:00",
            AltitudeM = 74.5
        };
        var wb = new WellborePassport { Name = "Ствол 1" };
        var ws = store.CreateProject(_tempRoot, well, wb);
        Assert.Empty(ws.Runs);
        store.CreateNextRun(ws);

        // 1. well.xml: no empty <operator>/<region>, mandatory <timeZone>, <wellheadElevation> BEFORE <wellLocation>, pad in <extensionAny>
        var wellDoc = XDocument.Load(Path.Combine(ws.RootDirectory, "well.xml"));
        var wellEl = wellDoc.Root!.Element(ns + "well")!;
        Assert.Null(wellEl.Element(ns + "operator"));
        Assert.Null(wellEl.Element(ns + "region"));
        Assert.Equal("+05:00", wellEl.Element(ns + "timeZone")?.Value);
        var wellChildNames = wellEl.Elements().Select(e => e.Name.LocalName).ToList();
        int tzIdx = wellChildNames.IndexOf("timeZone");
        int elevIdx = wellChildNames.IndexOf("wellheadElevation");
        int locIdx = wellChildNames.IndexOf("wellLocation");
        Assert.True(tzIdx >= 0 && elevIdx > tzIdx && locIdx > elevIdx, "<timeZone> -> <wellheadElevation> -> <wellLocation> required by grp_well.xsd");
        foreach (var ext in wellDoc.Descendants(ns + "extensionNameValue"))
            Assert.False(string.IsNullOrWhiteSpace((string?)ext.Attribute("uid")));

        // 1b. bharun.xml: <numBitRun> BEFORE <reasonTrip> per grp_bhaRun.xsd
        var bhaDoc = XDocument.Load(Path.Combine(ws.RootDirectory, "Рейс_01", "bharun.xml"));
        var bhaChildNames = bhaDoc.Root!.Element(ns + "bhaRun")!.Elements().Select(e => e.Name.LocalName).ToList();
        int numBitIdx = bhaChildNames.IndexOf("numBitRun");
        int reasonIdx = bhaChildNames.IndexOf("reasonTrip");
        Assert.True(numBitIdx >= 0 && reasonIdx > numBitIdx, "<numBitRun> must precede <reasonTrip> per grp_bhaRun.xsd");

        // 2. wellbore.xml: mandatory uid on every <extensionNameValue>
        var wbDoc = XDocument.Load(Path.Combine(ws.RootDirectory, "wellbore.xml"));
        var wbExts = wbDoc.Descendants(ns + "extensionNameValue").ToList();
        Assert.NotEmpty(wbExts);
        Assert.All(wbExts, ext => Assert.False(string.IsNullOrWhiteSpace((string?)ext.Attribute("uid"))));

        // 3. log_summary_depth.xml & log_time_run01.xml: uR/hr (never uR/h), no <unit> on date time curves, empty slot in <unitList>
        var depthDoc = XDocument.Load(Path.Combine(ws.RootDirectory, "log_summary_depth.xml"));
        string depthXml = depthDoc.ToString();
        Assert.Contains("uR/hr", depthXml);
        Assert.DoesNotContain(">uR/h<", depthXml);
        Assert.DoesNotContain(",uR/h,", depthXml);
        var timeUtcCurve = depthDoc.Descendants(ns + "logCurveInfo").Single(e => (string?)e.Attribute("uid") == "TIME_UTC");
        Assert.Null(timeUtcCurve.Element(ns + "unit"));
        Assert.Equal("date time", timeUtcCurve.Element(ns + "typeLogData")?.Value);
        string depthUnits = depthDoc.Descendants(ns + "unitList").Single().Value;
        var depthNames = depthDoc.Descendants(ns + "mnemonicList").Single().Value.Split(',');
        Assert.Equal("", depthUnits.Split(',')[Array.IndexOf(depthNames, "TIME_UTC")]);
        Assert.Equal("", depthUnits.Split(',')[Array.IndexOf(depthNames, "VIBR_BAT_STATUS")]);

        var timeDoc = XDocument.Load(Path.Combine(ws.RootDirectory, "Рейс_01", "log_time_run01.xml"));
        string timeXml = timeDoc.ToString();
        Assert.Contains("uR/hr", timeXml);
        Assert.DoesNotContain(">uR/h<", timeXml);
        var timeCurve = timeDoc.Descendants(ns + "logCurveInfo").Single(e => (string?)e.Attribute("uid") == "TIME");
        Assert.Null(timeCurve.Element(ns + "unit"));
        string timeUnits = timeDoc.Descendants(ns + "unitList").Single().Value;
        Assert.StartsWith(",unitless,", timeUnits);

        // 4. Empty logData (no <data> rows) MUST NOT be enqueued to WITSML SOAP Outbox
        store.EnqueueOutboxItem(ws, "log:empty", "log", "WMLS_UpdateInStore", WitsmlXmlSerializer.ToXmlString(depthDoc));
        Assert.Empty(ws.Outbox);
    }

    [Fact]
    public async Task CreateVisitDialogViewModel_EnforcesRequiredWellAndWellboreFields_AndCreatesProject()
    {
        var dlg = new CreateVisitDialogViewModel(recentWorkDirs: [_tempRoot]);

        // Initially Field / Pad / WellName / WellboreName are empty -> CanCreate is false
        Assert.False(dlg.AreRequiredFieldsValid);
        Assert.False(dlg.CanCreate);
        Assert.False(dlg.TryBuildResult(out _));

        // Fill well.xml required fields except TimeZone, leave wellbore.xml name empty -> still invalid
        dlg.Field = "Приобское";
        dlg.Pad = "Куст 24";
        dlg.WellName = "Скв 2401";
        Assert.Equal(string.Empty, dlg.TimeZone);
        Assert.False(dlg.AreRequiredFieldsValid);

        // Fill wellbore name, enter invalid geomagnetic H_op and invalid TimeZone -> still invalid
        dlg.WellboreName = "Ствол 1";
        dlg.TimeZone = "UTC+5";
        Assert.False(string.IsNullOrEmpty(dlg.TimeZoneError));
        dlg.RefHopNtText = "100";
        Assert.False(dlg.AreRequiredFieldsValid);
        Assert.False(string.IsNullOrEmpty(dlg.RefHopNtError));

        // Fix TimeZone and H_op -> all required well.xml + wellbore.xml fields valid
        dlg.TimeZone = "+05:00";
        dlg.RefHopNtText = "53400";
        dlg.RefDipDegText = "73.5";
        dlg.RefDecDegText = "11.2";
        dlg.PlannedMdText = "3650";
        Assert.True(dlg.AreRequiredFieldsValid);
        Assert.True(dlg.CanCreate);
        Assert.True(dlg.TryBuildResult(out var result));
        Assert.NotNull(result);
        Assert.Contains("Заезд_Приобское_Куст_24_Скв_2401_Ствол_1", result!.FullProjectDirectory);

        // End-to-end creation through MainWindowViewModel -> MUST start with 0 runs
        string stateFile = Path.Combine(_tempRoot, "state_visit.json");
        using var vm = new MainWindowViewModel(
            engineFactory: _ => new StubEngineClient(),
            uiDispatcher: a => a(),
            usoScanner: () => new UsoProbeResult("COM1", false, 0, DspStatusCode.PortOpenError),
            autoStart: false,
            stateFilePath: stateFile);

        var ws = vm.CreateProjectFromDialogResult(result);
        Assert.True(File.Exists(Path.Combine(ws.RootDirectory, "well.xml")));
        Assert.True(File.Exists(Path.Combine(ws.RootDirectory, "wellbore.xml")));
        Assert.Empty(ws.Runs);
        Assert.False(vm.HasActiveRun);
        Assert.False(Directory.Exists(Path.Combine(ws.RootDirectory, "Рейс_01")));
        Assert.Empty(vm.ProjectStore.OpenProject(ws.RootDirectory).Runs);
        Assert.Equal("Приобское", ws.Well.Field);
        Assert.Equal("Куст 24", ws.Well.Pad);
        Assert.Equal("Скв 2401", ws.Well.Name);
        Assert.Equal("Ствол 1", ws.Wellbore.Name);
        Assert.Equal(53400.0, ws.Wellbore.RefHopNt, 2);
        Assert.Equal(3650.0, ws.Wellbore.PlannedMdM, 2);

        // Re-validating against now-occupied folder warns & blocks until ConfirmOverwrite is checked
        dlg.Revalidate();
        Assert.True(dlg.IsTargetOccupied);
        Assert.False(dlg.CanCreate);
        dlg.ConfirmOverwrite = true;
        Assert.True(dlg.CanCreate);

        // Create Run 1 via CreateRunDialogViewModel -> validates bharun.xml required fields & persists XML
        var runDlg = vm.BuildCreateRunDialogViewModel();
        Assert.Equal(1, runDlg.NextRunNumber);
        Assert.False(runDlg.CanCreate);
        runDlg.ToolfaceOffsetText = "−12,3456789012345";
        Assert.False(runDlg.CanCreate);
        runDlg.ToolfaceOffsetConfirmed = true;
        Assert.True(runDlg.CanCreate);

        runDlg.BhaDescription = "";
        Assert.False(runDlg.CanCreate);
        Assert.False(runDlg.TryBuildResult(out _));

        runDlg.BhaDescription = "КНБК 155.6 ЗТС+НДМ (Рейс 1)";
        runDlg.BitDiameterMmText = "0";
        Assert.False(runDlg.CanCreate);

        runDlg.BitDiameterMmText = "155.6";
        runDlg.ReasonTrip = "Смена долота";
        runDlg.StartMdText = "1450.5";
        runDlg.MkonecZtsText = "11.8";
        runDlg.MkonecGkZtsText = "13.4";
        runDlg.MkonecNdmText = "1.9";
        Assert.True(runDlg.CanCreate);
        Assert.True(runDlg.TryBuildResult(out var runResult));
        Assert.NotNull(runResult);

        var run1 = vm.CreateRunFromDialogResult(runResult!);
        Assert.True(vm.HasActiveRun);
        Assert.False(vm.CanSaveProjectDocuments);
        Assert.False(vm.SaveProjectDocumentsCommand.CanExecute(null));

        // Editing a passport/BHA field activates "Сохранить XML"; reverting disables it again
        vm.WellOperatorName = "Газпромнефть";
        Assert.True(vm.CanSaveProjectDocuments);
        Assert.True(vm.SaveProjectDocumentsCommand.CanExecute(null));
        vm.WellOperatorName = string.Empty;
        Assert.False(vm.CanSaveProjectDocuments);

        vm.OffsetMkonecZtsM = 12.25;
        Assert.True(vm.CanSaveProjectDocuments);
        vm.SaveProjectDocumentsCommand.Execute(null);
        Assert.False(vm.CanSaveProjectDocuments);
        vm.OffsetMkonecZtsM = 11.8;
        vm.SaveProjectDocumentsCommand.Execute(null);
        Assert.False(vm.CanSaveProjectDocuments);

        Assert.Equal(1, run1.BhaRun.RunNumber);
        Assert.Equal("Смена долота", run1.BhaRun.ReasonTrip);
        Assert.Equal(155.6, run1.BhaRun.BitDiameterMm, 2);
        Assert.Equal(1450.5, run1.BhaRun.StartMdM, 2);
        Assert.Equal(11.8, run1.BhaRun.Offsets.MkonecZtsM, 3);
        Assert.Equal(11.8, vm.OffsetMkonecZtsM, 3);
        string bhaXmlPath = Path.Combine(ws.RootDirectory, "Рейс_01", "bharun.xml");
        Assert.True(File.Exists(bhaXmlPath));

        var reopenedWithRun = vm.ProjectStore.OpenProject(ws.RootDirectory);
        Assert.Single(reopenedWithRun.Runs);
        Assert.Equal("Смена долота", reopenedWithRun.Runs[0].BhaRun.ReasonTrip);
        Assert.Equal(-12.3456789012345, reopenedWithRun.Runs[0].BhaRun.ToolfaceOffsetDeg);
        Assert.Equal(155.6, reopenedWithRun.Runs[0].BhaRun.BitDiameterMm, 2);
        Assert.Equal(1450.5, reopenedWithRun.Runs[0].BhaRun.StartMdM, 2);
        Assert.Equal(11.8, reopenedWithRun.Runs[0].BhaRun.Offsets.MkonecZtsM, 3);

        // Simulate closing the app, deleting the active visit folder on disk, and relaunching
        vm.SaveWorkspaceStateOnClosing();
        Directory.Delete(ws.RootDirectory, recursive: true);

        using var vmAfterDelete = new MainWindowViewModel(
            engineFactory: _ => new StubEngineClient(),
            uiDispatcher: a => a(),
            usoScanner: () => new UsoProbeResult("COM1", false, 0, DspStatusCode.PortOpenError),
            autoStart: false,
            stateFilePath: stateFile);

        Assert.False(vmAfterDelete.HasActiveProject);
        Assert.False(vmAfterDelete.HasActiveRun);
        Assert.True(vmAfterDelete.HasPendingMissingProjectPrompt);
        Assert.Contains("не найден", vmAfterDelete.StatusBanner, StringComparison.OrdinalIgnoreCase);

        CreateVisitDialogViewModel? promptedDlg = null;
        vmAfterDelete.ShowCreateVisitDialogAsync = d =>
        {
            promptedDlg = d;
            return Task.FromResult<CreateVisitDialogResult?>(null); // Cancel allowed
        };

        await vmAfterDelete.HandleStartupProjectPromptAsync();
        Assert.NotNull(promptedDlg);
        Assert.Contains(ws.RootDirectory, promptedDlg!.StartupNotice);
        Assert.False(vmAfterDelete.HasPendingMissingProjectPrompt);
    }

    [Fact]
    public void WitsmlProjectStore_MultiRunStitching_ExcludesRejectedAndResolvesOverlap()
    {
        var store = new WitsmlProjectStore();
        var ws = store.CreateProject(_tempRoot, new WellPassport { Name = "W1", TimeZone = "+05:00" }, new WellborePassport { Name = "WB1" });
        var run1 = store.CreateNextRun(ws);

        store.AddOrUpdateStation(ws, run1, new TrajectoryStationRecord { Uid = "st1", MdM = 100.0, BitMdM = 112.5, InclinationDeg = 2.0, AzimuthTrueDeg = 90.0, IsApproved = true });
        store.AddOrUpdateStation(ws, run1, new TrajectoryStationRecord { Uid = "st2", MdM = 150.0, BitMdM = 162.5, InclinationDeg = 5.0, AzimuthTrueDeg = 91.0, IsApproved = true });
        store.AddOrUpdateStation(ws, run1, new TrajectoryStationRecord { Uid = "st3", MdM = 200.0, BitMdM = 212.5, InclinationDeg = 10.0, AzimuthTrueDeg = 92.0, IsApproved = true });

        // Reject st2
        Assert.True(store.SetStationApproved(ws, "st2", false));
        Assert.Equal(2, ws.SummaryTrajectory.Count);
        Assert.DoesNotContain(ws.SummaryTrajectory, s => s.Uid == "st2");

        // Create Run 2 overlapping MD=200.0 with refined angle 10.5° and continuing to 250.0
        var run2 = store.CreateNextRun(ws);
        store.AddOrUpdateStation(ws, run2, new TrajectoryStationRecord { Uid = "st3_r2", MdM = 200.0, BitMdM = 212.5, InclinationDeg = 10.5, AzimuthTrueDeg = 93.0, IsApproved = true });
        store.AddOrUpdateStation(ws, run2, new TrajectoryStationRecord { Uid = "st4_r2", MdM = 250.0, BitMdM = 262.5, InclinationDeg = 15.0, AzimuthTrueDeg = 94.0, IsApproved = true });

        Assert.Equal(3, ws.SummaryTrajectory.Count);
        var md200 = ws.SummaryTrajectory.Single(s => Math.Abs(s.MdM - 200.0) < 0.01);
        Assert.Equal("st3_r2", md200.Uid);
        Assert.Equal(10.5, md200.InclinationDeg, 2);

        // Depth logs stitching across runs
        store.AppendDepthLog(ws, run1, new DepthLogRecord { MdM = 100.0, BitMdM = 112.5, GkZts = 45.0 });
        store.AppendDepthLog(ws, run2, new DepthLogRecord { MdM = 200.0, BitMdM = 212.5, GkZts = 62.5 });
        Assert.Equal(2, ws.SummaryDepthLogs.Count);
    }

    [Fact]
    public async Task WitsmlOutbox_DeletesOnlyOnResultOne_AndRetainsOnError()
    {
        var store = new WitsmlProjectStore();
        var ws = store.CreateProject(_tempRoot, new WellPassport { Name = "W_OB", TimeZone = "+05:00" }, new WellborePassport { Name = "WB1" });
        var run1 = store.CreateNextRun(ws);
        store.AddOrUpdateStation(ws, run1, new TrajectoryStationRecord { MdM = 300.0, BitMdM = 312.5, InclinationDeg = 12.0, AzimuthTrueDeg = 180.0 });
        Assert.Single(ws.Outbox);

        // 1. Server returns WITSML error -405 -> item MUST remain in Outbox
        using var failClient = new WitsmlSoapOutboxClient(new FakeHttpHandler(HttpStatusCode.OK,
            "<soap:Envelope xmlns:soap='http://schemas.xmlsoap.org/soap/envelope/'><soap:Body><WMLS_UpdateInStoreResponse><Result>-405</Result><SuppMsgOut>Busy</SuppMsgOut></WMLS_UpdateInStoreResponse></soap:Body></soap:Envelope>"));
        var failSummary = await failClient.FlushOutboxAsync(ws, store, "https://witsml.example.local/WMLS.asmx");
        Assert.Equal(0, failSummary.SentCount);
        Assert.Equal(1, failSummary.FailedCount);
        Assert.Single(ws.Outbox);
        Assert.Equal(OutboxStatus.Failed, ws.Outbox[0].Status);

        // 2. Server returns Result == 1 -> item MUST be deleted and outbox.json persisted empty
        using var okClient = new WitsmlSoapOutboxClient(new FakeHttpHandler(HttpStatusCode.OK,
            "<soap:Envelope xmlns:soap='http://schemas.xmlsoap.org/soap/envelope/'><soap:Body><WMLS_UpdateInStoreResponse><Result>1</Result><SuppMsgOut>OK</SuppMsgOut></WMLS_UpdateInStoreResponse></soap:Body></soap:Envelope>"));
        var okSummary = await okClient.FlushOutboxAsync(ws, store, "https://witsml.example.local/WMLS.asmx");
        Assert.Equal(1, okSummary.SentCount);
        Assert.Equal(0, okSummary.RemainingCount);
        Assert.Empty(ws.Outbox);
        Assert.Empty(store.LoadOutbox(ws.RootDirectory));
    }

    [Fact]
    public void TrajectoryCalculator_MinimumCurvature_ComputesAccurateVerticalAndBuildSection()
    {
        var stations = new[]
        {
            new TrajectoryStationRecord { Uid = "s0", MdM = 0.0, InclinationDeg = 0.0, AzimuthTrueDeg = 0.0 },
            new TrajectoryStationRecord { Uid = "s1", MdM = 100.0, InclinationDeg = 0.0, AzimuthTrueDeg = 0.0 },
            new TrajectoryStationRecord { Uid = "s2", MdM = 130.0, InclinationDeg = 30.0, AzimuthTrueDeg = 90.0 }
        };

        var pts = TrajectoryCalculator.ComputeMinimumCurvature(stations, verticalSectionAzimuthDeg: 90.0);
        Assert.Equal(3, pts.Count);
        Assert.Equal(100.0, pts[1].TvdM, 3);
        Assert.Equal(0.0, pts[1].EastM, 3);

        // Over 30m building 0° -> 30° at Az=90°: DLS = 30°/30m; exact arc dTVD = (30/rad(30))*sin(30°) ≈ 28.6479, dEast = (30/rad(30))*(1-cos(30°)) ≈ 7.6762
        Assert.Equal(30.0, pts[2].DoglegDegPer30M, 2);
        Assert.InRange(pts[2].TvdM, 128.60, 128.70);
        Assert.InRange(pts[2].EastM, 7.65, 7.70);
        Assert.Equal(pts[2].EastM, pts[2].VerticalSectionM, 3);
    }

    [Fact]
    public void DepthProviders_ParseWitsLeuzaGeosensorAndManualCorrectly()
    {
        // 1. WITS Level 0 (0110 bottom-hole, 0108 bit)
        string wits = "&&\r\n01101520.45\r\n01081518.20\r\n!!\r\n";
        Assert.True(WitsDepthProvider.TryParseWitsPacket(wits, out double? wBh, out double? wBit));
        Assert.Equal(1520.45, wBh!.Value, 2);
        Assert.Equal(1518.20, wBit!.Value, 2);

        // 2. Leuza binary ("UDataStorage" + 19 byte offset + two LE IEEE-754 doubles)
        byte[] frame = new byte[4 + LeuzaDepthProvider.RequiredFrameBytes + 4];
        Encoding.ASCII.GetBytes("UDataStorage").CopyTo(frame, 4);
        BinaryPrimitives.WriteDoubleLittleEndian(frame.AsSpan(4 + 19, 8), 2410.75);
        BinaryPrimitives.WriteDoubleLittleEndian(frame.AsSpan(4 + 27, 8), 2409.50);
        Assert.True(LeuzaDepthProvider.TryParseBinaryFrame(frame, out double lBh, out double lBit, out int consumed));
        Assert.Equal(2410.75, lBh, 2);
        Assert.Equal(2409.50, lBit, 2);
        Assert.Equal(4 + LeuzaDepthProvider.RequiredFrameBytes, consumed);

        // 3. Geosensor text ("1k ... po")
        Assert.True(GeosensorDepthProvider.TryParseTextFrame("noise 1k 1845.65 po tail", out double gBit));
        Assert.Equal(1845.65, gBit, 2);
        Assert.True(GeosensorDepthProvider.TryParseTextFrame("1k1846,25po", out double gBitComma));
        Assert.Equal(1846.25, gBitComma, 2);
    }

    [Fact]
    public async Task DepthDispatcher_AppliesSensorOffsets_IsolatesManualMode_AndGatesDrillingAdvance()
    {
        using var dispatcher = new DepthDispatcher();
        dispatcher.UpdateOffsets(new SensorOffsets { MkonecZtsM = 12.5, MkonecGkZtsM = 14.0, MkonecNdmM = 2.0 });

        // Manual mode active by default
        dispatcher.ManualProvider.SetDepth(1000.0, 1000.0);
        Assert.Equal(1000.0, dispatcher.CurrentDepths.BitMdM, 2);
        Assert.Equal(987.5, dispatcher.CurrentDepths.ZtsMdM, 2);
        Assert.Equal(986.0, dispatcher.CurrentDepths.GkZtsMdM, 2);
        Assert.Equal(998.0, dispatcher.CurrentDepths.NdmMdM, 2);

        // External WITS feed MUST NOT overwrite Manual mode
        dispatcher.WitsProvider.FeedWitsPacket("&&\n01101500.0\n01081500.0\n!!");
        Assert.Equal(1000.0, dispatcher.CurrentDepths.BitMdM, 2);

        // Step by +DZ=1.5m
        dispatcher.ManualProvider.StepBy(1.5);
        Assert.Equal(1001.5, dispatcher.CurrentDepths.BitMdM, 2);

        // Drilling advance gating:
        // - Static mode -> blocked
        Assert.False(dispatcher.TryConsumeDrillingAdvance(isStaticMode: true, out _));
        // - Drilling mode first advance -> allowed
        Assert.True(dispatcher.TryConsumeDrillingAdvance(isStaticMode: false, out var d1));
        Assert.Equal(989.0, d1.ZtsMdM, 2);
        // - Same depth again -> blocked (no forward progress)
        Assert.False(dispatcher.TryConsumeDrillingAdvance(isStaticMode: false, out _));

        // Hot-switch to WITS Level 0
        await dispatcher.SwitchSourceAsync(DepthSourceKind.WitsLevel0);
        // Off-bottom tripping (bit=1100, bh=1200 -> diff=100m > tolerance) -> blocked
        dispatcher.WitsProvider.FeedWitsPacket("&&\n01101200.0\n01081100.0\n!!");
        Assert.False(dispatcher.TryConsumeDrillingAdvance(isStaticMode: false, out _));
        // On-bottom drilling advance (bit=1200.5, bh=1200.8) -> allowed
        dispatcher.WitsProvider.FeedWitsPacket("&&\n01101200.8\n01081200.5\n!!");
        Assert.True(dispatcher.TryConsumeDrillingAdvance(isStaticMode: false, out var d2));
        Assert.Equal(1188.0, d2.ZtsMdM, 2);
    }

    [Fact]
    public void LegacyExporters_GenerateValidLasStatInSurAndGeoTrackFormats()
    {
        var store = new WitsmlProjectStore();
        var ws = store.CreateProject(
            _tempRoot,
            new WellPassport { Field = "Приобское", Pad = "К1", Name = "Скв1", OperatorName = "Оператор", TimeZone = "+05:00" },
            new WellborePassport { Name = "Ст1", RefHopNt = 51000, RefDipDeg = 72, RefDecDeg = 8.5, RefAzOpDeg = 90.0 });

        var run = store.CreateNextRun(ws);
        store.AddOrUpdateStation(ws, run, new TrajectoryStationRecord
        {
            MdM = 500.0,
            BitMdM = 512.5,
            InclinationDeg = 18.25,
            AzimuthRawDeg = 82.0,
            AzimuthMagDeg = 81.5,
            AzimuthTrueDeg = 90.0,
            OtkStaticDeg = 15.0,
            Gx = 0.12,
            Gy = -0.04,
            Gz = 0.99,
            GTotal = 1.001,
            Hx = 12000,
            Hy = -5000,
            Hz = 49000,
            HTotal = 50695,
            DipCalcDeg = 72.1,
            IsApproved = true
        });

        store.AppendDepthLog(ws, run, new DepthLogRecord
        {
            MdM = 500.0,
            BitMdM = 512.5,
            BottomHoleMdM = 512.5,
            ZuZtsDeg = 18.25,
            AzMagZtsDeg = 81.5,
            AzTrueZtsDeg = 90.0,
            OtkZtsDeg = 15.0,
            GkZts = 68.4,
            TempZtsC = 54.2,
            ZuNdmDeg = double.NaN
        });

        // LAS 2.0
        string las = new Las2Exporter().BuildContent(ws);
        Assert.Contains("~Version Information", las);
        Assert.Contains("~Well Information", las);
        Assert.Contains("NULL.            -9999.000", las);
        Assert.Contains("~Curve Information", las);
        Assert.Contains("DEPTH.M", las);
        Assert.Contains("ZENIT_ZTS.grad", las);
        Assert.Contains("AZmag_ZTS.grad", las);
        Assert.Contains("AZist_ZTS.grad", las);
        Assert.Contains("GK_ZTS.mcR/h", las);
        Assert.Contains("ZENIT_NDM.grad", las);
        Assert.Contains("~Parameter Information", las);
        Assert.Contains("~A", las);
        Assert.Contains("-9999.000", las); // NaN NDM mapped to NULL

        // STAT
        string stat = new StatExporter().BuildContent(ws);
        Assert.Contains("mkonec_zts=12.500", stat);
        Assert.Contains("MD\tZU_ZTS\tZU_NDM\tAZ_RAW\tAZ_MAG\tAZ_IST\tOTK_STAT", stat);
        Assert.Contains("500.00\t18.25", stat);

        // Baker/Abacus IN rev4 & rev5
        string in4 = new BakerAbacusInExporter(InExportRevision.Rev4).BuildContent(ws);
        string in5 = new BakerAbacusInExporter(InExportRevision.Rev5).BuildContent(ws);
        Assert.Contains("REV4", in4);
        Assert.Contains("REV5", in5);
        Assert.Contains("Gtot(g)", in5);

        // SUCOP SUR
        string sur = new SucopSurExporter().BuildContent(ws);
        Assert.Contains("SUCOP SURVEY EXPORT", sur);
        Assert.Contains("500.00\t18.25\t90.00", sur);

        // GeoTrack
        string gt = new GeoTrackExporter().BuildContent(ws);
        Assert.Contains("GEOTRACK\tПриобское", gt);
        Assert.Contains("68.40", gt);
    }

    [Fact]
    public void MainWindowViewModel_EndToEndProjectCaptureExportAndMessageMirroring()
    {
        string stateFile = Path.Combine(_tempRoot, "state.json");
        using var vm = new MainWindowViewModel(
            engineFactory: _ => new StubEngineClient(),
            uiDispatcher: a => a(),
            usoScanner: () => new UsoProbeResult("COM1", false, 0, DspStatusCode.PortOpenError),
            autoStart: false,
            stateFilePath: stateFile);

        vm.WellFieldName = "Самотлор";
        vm.WellPadName = "Куст_7";
        vm.WellName = "Скв_701";
        vm.WellboreName = "Ствол_А";
        vm.WellboreRefHopNt = 53100.0;
        vm.WellboreRefDecDeg = 11.5;

        var ws = vm.CreateProjectInDirectory(_tempRoot, timeZone: "+05:00", createNamedSubfolder: true);
        Assert.True(vm.HasActiveProject);
        Assert.False(vm.HasActiveRun);
        Assert.Empty(ws.Runs);
        Assert.Equal(53100.0, vm.BuildLiveSettings("COM4").RefHopNt, 2);

        // Create Run 1 via dialog ViewModel before capturing static surveys
        var runDlg = vm.BuildCreateRunDialogViewModel();
        runDlg.ToolfaceOffsetText = "0";
        runDlg.ToolfaceOffsetConfirmed = true;
        Assert.True(runDlg.TryBuildResult(out var runRes));
        vm.CreateRunFromDialogResult(runRes!);
        Assert.True(vm.HasActiveRun);

        vm.ManualDepthInputM = 1212.5;
        vm.ApplyManualDepthCommand.Execute(null);
        Assert.Equal(1200.0, vm.ZtsSensorMdM, 2);

        vm.ZuDeg = 24.5;
        vm.AzimuthDeg = 135.0;
        vm.CaptureStaticSurvey();
        Assert.Single(vm.SurveyStations);
        Assert.Equal(1200.0, vm.SurveyStations[0].MdM, 2);
        Assert.Equal(1, vm.ApprovedSurveyCount);

        // Toggle approval via item command
        vm.SurveyStations[0].ToggleApprovalCommand.Execute(null);
        Assert.Equal(0, vm.ApprovedSurveyCount);

        // Event log mirrored to message_run01.xml
        vm.AppendEventLog("ТЕСТ", "Проверка записи в message_run01.xml");
        var reloaded = vm.ProjectStore.OpenProject(ws.RootDirectory);
        var savedStation = Assert.Single(reloaded.Runs[0].Stations);
        Assert.Equal(savedStation.TimestampUtc.ToLocalTime().ToString("dd.MM HH:mm:ss",
            System.Globalization.CultureInfo.InvariantCulture), vm.SurveyStations[0].TimestampLocal);
        Assert.Contains(reloaded.Runs[0].Messages, m => m.MessageText.Contains("message_run01.xml"));
    }

    private sealed class FakeHttpHandler(HttpStatusCode statusCode, string responseXml) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var msg = new HttpResponseMessage(statusCode)
            {
                Content = new StringContent(responseXml, Encoding.UTF8, "text/xml")
            };
            return Task.FromResult(msg);
        }
    }

    private sealed class StubEngineClient : IDspEngineClient
    {
        public bool IsRunning => false;
        public string SimdIsa => "Stub";
        public double CurrentStepH => 0.0;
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
        public DspStatusCode SetFrameMaxMode(bool enabled) => DspStatusCode.Ok;
        public void Dispose() { }
    }
}
