using Dock.Model.Controls;
using Dock.Model.Core;
using ProvodkaNG.Core;
using ProvodkaNG.Core.Depth;
using ProvodkaNG.Core.Models;
using ProvodkaNG.Core.Native;
using ProvodkaNG.Core.Protocols.Geomash;
using ProvodkaNG.Core.Witsml;
using ProvodkaNG.Desktop.Controls;
using ProvodkaNG.Desktop.Docking;
using ProvodkaNG.Desktop.Services;
using ProvodkaNG.Desktop.ViewModels;
using Xunit;

namespace ProvodkaNG.Tests;

public sealed partial class MainWindowViewModelTests
{
    [Fact]
    public void CurrentMeasurements_TemplateAcceptsClearedContainerDuringVirtualization()
    {
        var template = CurrentMeasurementsControl.CreateRowTemplate([CurrentMeasurementCatalog.Get("frame")]);
        Assert.Null(template.Build(null, null));
    }

    private static SensorDepths MeasurementDepths(DateTimeOffset? received = null) =>
        new(DepthSourceKind.Manual, 105, 100, 87.5, 86, 98, DateTimeOffset.UtcNow, ReceivedUtc: received);

    private static FrameSnapshot MeasurementFrame(DspFrameFormat format, int serviceMode, int raw, int rpm=0, int frameNo=1)
    {
        var f = MakeGeneratorRpmFrame(format, serviceMode, raw, rpm, frameNo) with
        {
            ZuDeg=0, AzTrueDeg=71.5, AzKorrDeg=70.0, AzRawDeg=68.0, DipCalcDeg=72,
            GTotal=1.0, Gx=0, Gy=0, Gz=1, Hx=500, Hy=700, Hz=800, HTotal=1174,
            OtkStatDeg=0, OtkGravDeg=0, OtkMagDeg=0,
            TempZts=unchecked((sbyte)raw), VoltZts=raw/10.0, BatteryPct=raw,
            KksSignalMv=raw/10.0, MahNdm=raw/10.0, GkZts=5, VibrZts=0,
            ZuNdmDeg=20, RpmNdm=123, TempNdm=47, GkUpNdm=10, GkDnNdm=11,
            WobNdm=-2.5, TorqueNdm=1.2, PressNdm=3.0, TokNdm=12, PeakNdm=2.3, DuNdm=1.32
        };
        if (format is DspFrameFormat.Geomash or DspFrameFormat.GeomashRetr
            or DspFrameFormat.Geomash256 or DspFrameFormat.Geomash256Retr)
        {
            bool retr = format is DspFrameFormat.GeomashRetr or DspFrameFormat.Geomash256Retr;
            f.Vectors5Bit[1]=(byte)format;
            f.Vectors5Bit[2]=3;
            int sv=retr?17:16;
            f.Vectors5Bit[sv]=(byte)(raw>>5);
            f.Vectors5Bit[sv+1]=(byte)(raw&31);
        }
        return f;
    }

    [Fact]
    public void CurrentMeasurements_Format12ZeroAndFreshness_DepthAndNoRun()
    {
        var p=new CurrentMeasurementProjector();
        var now=DateTimeOffset.UtcNow;
        CurrentMeasurementRow T(FrameSnapshot f,bool run=true,DateTimeOffset? depth=null) =>
            p.Project(f,55,now,MeasurementDepths(depth),"Well / R1",run,[]);
        var first=T(MeasurementFrame(DspFrameFormat.Std,1,63),false);
        Assert.Equal("—",first["rpmGen"]);
        Assert.Equal("63",first["tempZts"]);
        Assert.Equal("0.00",first["zu"]);
        Assert.Equal("—",first["otkStat"]);
        Assert.Contains("нет активного рейса",first.Tooltip("otkStat"));
        Assert.Equal("—",first["bitMd"]);
        Assert.Equal("—",first["gkZts"]);
        Assert.Equal("—",first["rpmNdm"]);

        var valid=T(MeasurementFrame(DspFrameFormat.Std,0,123,2460),true,now);
        Assert.Equal("2460",valid["rpmGen"]);
        Assert.Equal("63 (посл.)",valid["tempZts"]);
        Assert.Equal("0.0",valid["otkStat"]);
        Assert.Equal("100.00",valid["bitMd"]);
        Assert.Equal("87.50",valid["ztsMd"]);
        Assert.Equal("—",valid["gkMd"]);
        var bad=MeasurementFrame(DspFrameFormat.Std,0,0,0);
        bad.Reliabilities[19]=10;
        Assert.Equal("2460 (посл.)",T(bad)["rpmGen"]);
        Assert.Equal("0",T(MeasurementFrame(DspFrameFormat.Std,0,0,0))["rpmGen"]);
        Assert.Equal("—",T(MeasurementFrame(DspFrameFormat.Std,0,0,0) with { CrcValid=0 })["rpmGen"]);
        // Explicitly wrong ABI field must not replace the valid zero.
        Assert.Equal("0 (посл.)",T(MeasurementFrame(DspFrameFormat.Std,0,3,2000))["rpmGen"]);
        p.Reset();
        Assert.Equal("—",T(MeasurementFrame(DspFrameFormat.Std,2,127))["rpmGen"]);
    }

    [Fact]
    public void CurrentMeasurements_FormatDependentMasksAndOpaqueGeomash()
    {
        var p=new CurrentMeasurementProjector();
        var now=DateTimeOffset.UtcNow;
        CurrentMeasurementRow T(FrameSnapshot f, params GeomashPacket[] packets) =>
            p.Project(f,55,now,MeasurementDepths(now),"Well / R1",true,packets);
        var ndm=MeasurementFrame(DspFrameFormat.NdmGkRetr,7,125);
        ndm.Reliabilities[53]=10; // only the RPM mask is unreliable
        var n=T(ndm);
        Assert.Equal("—",n["rpmNdm"]);
        Assert.Equal("47",n["tempNdm"]);
        Assert.Equal("-2.5",n["wob"]);
        Assert.Equal("12.5",n["mahNdm"]);
        Assert.Equal("5.0",n["gkZts"]);
        Assert.Equal("86.00",n["gkMd"]);
        Assert.Equal("98.00",n["ndmMd"]);
        // A new format may not inherit NDM/OBOR or physical values from the previous one.
        var geo=MeasurementFrame(DspFrameFormat.Geomash,2,123);
        var fpacket=new GeomashPacket(6,new byte[6],0,true,95);
        var g=T(geo,fpacket);
        Assert.Equal("12.3",g["voltZts"]);
        Assert.Equal("—",g["zu"]);
        Assert.Equal("—",g["otkStat"]);
        Assert.Equal("—",g["mode"]);
        Assert.Equal("—",g["mahNdm"]);
        Assert.Equal("—",g["ztsMd"]);
        Assert.Equal("30",g["geoWireFormat"]);
        Assert.Equal("6",g["geoFid"]);
        Assert.Equal("—",g["geoChannels"]);
        Assert.Equal("—",T(geo)["geoFid"]); // no re-use of prior FID
        geo.Vectors5Bit[1]=31;
        var mismatch=T(geo,fpacket);
        Assert.Contains("≠",mismatch["geoWireFormat"]);
        Assert.Equal("—",mismatch["voltZts"]);
        Assert.Equal("—",mismatch["geoFid"]);
    }

    [Fact]
    public async Task CurrentMeasurements_ActualCallback_PerRunCorrectedOnce_AndBounded()
    {
        var fake=new FakeDspEngine();
        string dir=Directory.CreateTempSubdirectory("live-measurements").FullName;
        try
        {
            using var vm=new MainWindowViewModel(engineFactory:_=>fake,uiDispatcher:a=>a(),
                usoScanner:()=>new UsoProbeResult("mock",true,206,DspStatusCode.Ok),
                stateFilePath:Path.Combine(dir,"ui.json"),autoStart:true);
            for(int i=0;i<100&&!vm.IsConnected;i++)await Task.Delay(20);
            Assert.True(vm.IsConnected);
            vm.SelectedFormat=vm.FormatOptions.Single(x=>x.Format==DspFrameFormat.Std);
            vm.DcpThreshold=55;

            fake.EmitFrame(MeasurementFrame(DspFrameFormat.Std,0,100,2000));
            Assert.Equal("2000",Assert.Single(vm.CurrentMeasurementRows)["rpmGen"]);
            Assert.Equal("—",vm.CurrentMeasurementRows[0]["otkStat"]);
            for(int i=0;i<MainWindowViewModel.CurrentMeasurementLimit+5;i++)
                fake.EmitFrame(MeasurementFrame(DspFrameFormat.Std,1,63,2000,frameNo:1));
            Assert.Equal(MainWindowViewModel.CurrentMeasurementLimit,vm.CurrentMeasurementRows.Count);
            Assert.Equal("2000 (посл.)",vm.CurrentMeasurementRows[0]["rpmGen"]);
            Assert.Equal("1",vm.CurrentMeasurementRows[0]["frame"]); // repeated numbers are not deduplicated
            // A late callback from a different selected format must not enter the UI table/cache.
            int latestCount=vm.CurrentMeasurementRows.Count;
            string latestNumber=vm.CurrentMeasurementRows[0]["frame"];
            vm.SelectedFormat=vm.FormatOptions.Single(x=>x.Format==DspFrameFormat.StdRetr);
            fake.EmitFrame(MeasurementFrame(DspFrameFormat.Std,0,500,frameNo:9876));
            Assert.Equal(latestCount,vm.CurrentMeasurementRows.Count);
            Assert.Equal(latestNumber,vm.CurrentMeasurementRows[0]["frame"]);
            vm.SelectedFormat=vm.FormatOptions.Single(x=>x.Format==DspFrameFormat.Std);
            fake.EmitFrame(MeasurementFrame(DspFrameFormat.Std,1,63,2000));
            Assert.Equal("—",vm.CurrentMeasurementRows[0]["rpmGen"]);

            var ws=vm.CreateProjectInDirectory(dir,timeZone:"+05:00",createNamedSubfolder:true);
            RunWorkspace Create(double shift)
            {
                var dlg=vm.BuildCreateRunDialogViewModel();
                dlg.ToolfaceOffsetText=shift.ToString(System.Globalization.CultureInfo.InvariantCulture);
                dlg.ToolfaceOffsetConfirmed=true;
                Assert.True(dlg.TryBuildResult(out var result));
                return vm.CreateRunFromDialogResult(result!);
            }
            var run1=Create(20);
            Assert.Empty(vm.CurrentMeasurementRows);
            var frame=MeasurementFrame(DspFrameFormat.Std,0,100,2000) with { OtkStatDeg=350 };
            frame.Vectors5Bit[8]=27; frame.Vectors5Bit[9]=11; // 875 * .4=350
            fake.EmitFrame(frame);
            Assert.Single(vm.CurrentMeasurementRows);
            Assert.Equal("10.0",vm.CurrentMeasurementRows[0]["otkStat"]);
            Assert.Contains(run1.RunCode,vm.CurrentMeasurementRows[0]["projectRun"]);
            var run2=Create(-20);
            Assert.Empty(vm.CurrentMeasurementRows);
            fake.EmitFrame(frame);
            Assert.Equal("330.0",Assert.Single(vm.CurrentMeasurementRows)["otkStat"]);
            Assert.Contains(run2.RunCode,vm.CurrentMeasurementRows[0]["projectRun"]);
            Assert.Empty(run2.Stations); // a live frame isn't a manually confirmed survey
        }
        finally { try { Directory.Delete(dir,true); } catch { } }
    }

    [Fact]
    public void CurrentMeasurements_ColumnChoiceOrderAndNamedPresetRestart()
    {
        string dir=Directory.CreateTempSubdirectory("measurement-columns").FullName;
        string path=Path.Combine(dir,"ui.json");
        try
        {
            string[] drilling;
            string[] geo;
            using (var vm=new MainWindowViewModel(autoStart:false,stateFilePath:path))
            {
                Assert.True(vm.IsCurrentMeasurementsPanelOpen);
                Assert.Contains("rpmGen",vm.CurrentMeasurementColumnIds);
                vm.SetCurrentMeasurementColumnVisible("rpmGen",false);
                Assert.DoesNotContain("rpmGen",vm.CurrentMeasurementColumnIds);
                vm.SetCurrentMeasurementColumnVisible("rpmGen",true);
                vm.MoveCurrentMeasurementColumn("rpmGen",-1);
                vm.SetCurrentMeasurementColumnVisible("tokNdm",true);
                drilling=vm.CurrentMeasurementColumnIds.ToArray();

                vm.SetLayoutPreset(WorkspaceLayoutPreset.Geomash);
                Assert.True(vm.IsCurrentMeasurementsPanelOpen);
                Assert.False(vm.IsToolfacePanelOpen);
                vm.MoveCurrentMeasurementColumn("geoFid",-1);
                vm.SetCurrentMeasurementColumnVisible("geoChannels",true);
                geo=vm.CurrentMeasurementColumnIds.ToArray();
                Assert.NotEqual(drilling,geo);
                vm.SetLayoutPreset(WorkspaceLayoutPreset.Drilling);
                Assert.Equal(drilling,vm.CurrentMeasurementColumnIds);
                vm.IsCurrentMeasurementsPanelOpen=false;
                vm.SaveWorkspaceState();
            }
            using var reopened=new MainWindowViewModel(autoStart:false,stateFilePath:path);
            Assert.Equal(drilling,reopened.CurrentMeasurementColumnIds);
            Assert.False(reopened.IsCurrentMeasurementsPanelOpen); // session remembers closure
            reopened.SetLayoutPreset(WorkspaceLayoutPreset.Geomash);
            Assert.Equal(geo,reopened.CurrentMeasurementColumnIds);
            reopened.SetLayoutPreset(WorkspaceLayoutPreset.Drilling);
            Assert.True(reopened.IsCurrentMeasurementsPanelOpen); // full named template
            Assert.Equal(drilling,reopened.CurrentMeasurementColumnIds);
        }
        finally { try { Directory.Delete(dir,true); } catch { } }
    }

    [Theory]
    [InlineData(WorkspaceLayoutPreset.Drilling)]
    [InlineData(WorkspaceLayoutPreset.Static)]
    [InlineData(WorkspaceLayoutPreset.UsoDiagnostics)]
    [InlineData(WorkspaceLayoutPreset.Geomash)]
    public void CurrentMeasurements_OlderNamedTemplateGetsNewTabWithoutChangingSelection(WorkspaceLayoutPreset preset)
    {
        using var vm=new MainWindowViewModel(autoStart:false,stateFilePath:null);
        var factory=new ProvodkaDockFactory(vm);
        var layout=factory.CreateLayout(preset);
        factory.InitLayout(layout);
        var original=Assert.IsAssignableFrom<IDocumentDock>(FindDockableById(layout,"CenterDocumentDock"));
        Assert.Contains(original.VisibleDockables!,d=>d.Id=="CurrentMeasurementsDoc");
        string? active=original.ActiveDockable?.Id;
        var ids=original.VisibleDockables!.Select(d=>d.Id).Where(id=>id!="CurrentMeasurementsDoc").ToArray();
        var dto=factory.CaptureLayout(layout)!;
        static void Strip(DockNodeDto d) {
            d.Children?.RemoveAll(c=>c.Id=="CurrentMeasurementsDoc");
            d.ClosedPanelIds?.Remove("CurrentMeasurementsDoc");
            if(d.Children is not null) foreach(var child in d.Children) Strip(child);
        }
        Strip(dto);
        var reload=new ProvodkaDockFactory(vm);
        var restored=reload.RestoreLayout(dto,attachUnlistedPanels:false,preset:preset)!;
        reload.InitLayout(restored);
        var center=Assert.IsAssignableFrom<IDocumentDock>(FindDockableById(restored,"CenterDocumentDock"));
        Assert.Equal(active,center.ActiveDockable?.Id);
        Assert.Equal(ids,center.VisibleDockables!.Where(d=>d.Id!="CurrentMeasurementsDoc").Select(d=>d.Id));
        var newDoc=Assert.Single(center.VisibleDockables!,d=>d.Id=="CurrentMeasurementsDoc");
        Assert.True(newDoc.CanFloat);
        reload.SplitToWindow(center,newDoc,200,160,700,460,null);
        Assert.True(reload.IsFloatingInWindow(newDoc));
        Assert.True(reload.DockFloatingDockable(newDoc));
        Assert.Contains(newDoc,center.VisibleDockables!);
    }

    [Fact]
    public async Task CurrentMeasurements_PersistsPerRun_RestoresOnRestartAndRunSwitch_AndClearPreservesArchive()
    {
        string dir = Directory.CreateTempSubdirectory("measurement-persist").FullName;
        string statePath = Path.Combine(dir, "ui.json");
        try
        {
            string run1Dir;
            string run1CacheFile;
            string run1BhaFile;

            // Session 1: create project + run1 & run2, emit frames to each, verify isolation & run switching
            {
                var fake = new FakeDspEngine();
                using var vm = new MainWindowViewModel(engineFactory: _ => fake, uiDispatcher: a => a(),
                    usoScanner: () => new UsoProbeResult("mock", true, 206, DspStatusCode.Ok),
                    stateFilePath: statePath, autoStart: true);
                for (int i = 0; i < 100 && !vm.IsConnected; i++) await Task.Delay(20);
                Assert.True(vm.IsConnected);
                vm.SelectedFormat = vm.FormatOptions.Single(x => x.Format == DspFrameFormat.Std);
                vm.DcpThreshold = 55;

                vm.CreateProjectInDirectory(dir, timeZone: "+05:00", createNamedSubfolder: true);
                RunWorkspace CreateRun(double shift)
                {
                    var dlg = vm.BuildCreateRunDialogViewModel();
                    dlg.ToolfaceOffsetText = shift.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    dlg.ToolfaceOffsetConfirmed = true;
                    Assert.True(dlg.TryBuildResult(out var result));
                    return vm.CreateRunFromDialogResult(result!);
                }

                var run1 = CreateRun(20);
                run1Dir = run1.RunDirectory;
                run1CacheFile = CurrentMeasurementStore.GetRunFilePath(run1Dir, run1.BhaRun.RunNumber);
                run1BhaFile = Path.Combine(run1Dir, "bharun.xml");
                Assert.Empty(vm.CurrentMeasurementRows);

                var f1 = MeasurementFrame(DspFrameFormat.Std, 0, 100, 2000, frameNo: 11) with { ZuDeg = 12.35 };
                var f2 = MeasurementFrame(DspFrameFormat.Std, 0, 120, 2400, frameNo: 12) with { ZuDeg = 12.60 };
                fake.EmitFrame(f1);
                fake.EmitFrame(f2);
                vm.AppendEventLog("БУРЕНИЕ", "Контрольное событие рейса 1");
                Assert.Equal(2, vm.CurrentMeasurementRows.Count);
                Assert.Equal("12", vm.CurrentMeasurementRows[0]["frame"]);
                Assert.Equal("11", vm.CurrentMeasurementRows[1]["frame"]);
                Assert.True(File.Exists(run1CacheFile));

                // Append a torn line simulating abrupt power loss — loader must ignore it safely.
                File.AppendAllText(run1CacheFile, "{\"HasRun\":true,\"Values\":{\"frame\":\"99\"" + Environment.NewLine);

                var run2 = CreateRun(-15);
                Assert.Empty(vm.CurrentMeasurementRows);
                Assert.DoesNotContain(vm.EventLogEntries, e => e.Message == "Контрольное событие рейса 1");
                fake.EmitFrame(MeasurementFrame(DspFrameFormat.Std, 0, 90, 1800, frameNo: 21));
                vm.AppendEventLog("БУРЕНИЕ", "Контрольное событие рейса 2");
                Assert.Single(vm.CurrentMeasurementRows);
                Assert.Equal("21", vm.CurrentMeasurementRows[0]["frame"]);

                // Switch back to run1: restores run1's 2 rows and run1's event log
                vm.ProjectRunChips.Single(c => c.RunNumber == 1).SelectCommand.Execute(null);
                Assert.Equal(2, vm.CurrentMeasurementRows.Count);
                Assert.Equal("12", vm.CurrentMeasurementRows[0]["frame"]);
                Assert.Equal("2400", vm.CurrentMeasurementRows[0]["rpmGen"]);
                Assert.Equal("11", vm.CurrentMeasurementRows[1]["frame"]);
                Assert.Equal("2000", vm.CurrentMeasurementRows[1]["rpmGen"]);
                Assert.Contains(vm.EventLogEntries, e => e.Message == "Контрольное событие рейса 1");
                Assert.DoesNotContain(vm.EventLogEntries, e => e.Message == "Контрольное событие рейса 2");

                vm.SaveWorkspaceState();
            }

            // Session 2 (restart): automatically reopens project & run1 and restores "Текущие замеры" + "Журнал событий"
            using (var reopened = new MainWindowViewModel(uiDispatcher: a => a(), autoStart: false, stateFilePath: statePath))
            {
                Assert.Equal(2, reopened.CurrentMeasurementRows.Count);
                Assert.Equal("12", reopened.CurrentMeasurementRows[0]["frame"]);
                Assert.Equal("12.60", reopened.CurrentMeasurementRows[0]["zu"]);
                Assert.Equal("11", reopened.CurrentMeasurementRows[1]["frame"]);
                Assert.Equal("12.35", reopened.CurrentMeasurementRows[1]["zu"]);
                Assert.Contains(reopened.EventLogEntries, e => e.Category == "БУРЕНИЕ" && e.Message == "Контрольное событие рейса 1");
                Assert.Equal(1, reopened.EventLogEntries.Count(e => e.Message == "Контрольное событие рейса 1"));

                // Clearing the table clears ONLY the UI table cache, preserving bharun.xml and run directory
                reopened.ClearCurrentMeasurementsCommand.Execute(null);
                Assert.Empty(reopened.CurrentMeasurementRows);
                Assert.False(File.Exists(run1CacheFile));
                Assert.True(File.Exists(run1BhaFile));
                reopened.SaveWorkspaceState();
            }

            // Session 3 (restart after clear): table stays cleared, while message_run01.xml still has no duplicates
            using (var afterClear = new MainWindowViewModel(uiDispatcher: a => a(), autoStart: false, stateFilePath: statePath))
            {
                Assert.Empty(afterClear.CurrentMeasurementRows);
                Assert.Equal(1, afterClear.EventLogEntries.Count(e => e.Message == "Контрольное событие рейса 1"));
            }
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }
}
