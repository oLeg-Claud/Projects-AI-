using System.Globalization;
using ProvodkaNG.Core.Devices.DrillerPanel;
using ProvodkaNG.Core.Models;
using ProvodkaNG.Core.Native;
using ProvodkaNG.Core.Protocols.Wits;
using ProvodkaNG.Core.Witsml;
using ProvodkaNG.Desktop.Services;
using ProvodkaNG.Desktop.ViewModels;
using Xunit;

namespace ProvodkaNG.Tests;

public sealed partial class MainWindowViewModelTests
{
    [Theory]
    [InlineData(350, 20, 10)]
    [InlineData(5, -12.5, 352.5)]
    [InlineData(360, 0, 0)]
    [InlineData(0, -360, 0)]
    [InlineData(78.125, -78.125, 0)]
    public void ToolfaceCircularProjection(double raw, double shift, double expected) =>
        Assert.Equal(expected, ToolfaceCorrection.Apply(raw, shift), 10);

    [Fact]
    public void ToolfaceProjection_PreservesRawAndMissingValuesAndDoesNotRotateAzimuth()
    {
        var native = new DspFrameDataNative { FormatId = DspFrameFormat.Std, OtkMagDeg = 315.5,
            OtkGravDeg = -1, OtkStatDeg = 400, AzTrueDeg = 123.45, ZuDeg = 9 };
        var raw = FrameSnapshot.FromNative(in native);
        var corrected = ToolfaceCorrection.Apply(raw, 45.25);
        Assert.Equal(0.75, corrected.OtkMagDeg);
        Assert.True(double.IsNaN(corrected.OtkGravDeg));
        Assert.True(double.IsNaN(corrected.OtkStatDeg));
        Assert.True(double.IsNaN(ToolfaceCorrection.Apply(double.NaN, 1)));
        Assert.True(double.IsNaN(ToolfaceCorrection.Apply(10, double.PositiveInfinity)));
        Assert.Equal(123.45, corrected.AzTrueDeg);
        Assert.Equal(9, corrected.ZuDeg);
        Assert.Equal(315.5, raw.OtkMagDeg);
        Assert.Equal(315.5, native.OtkMagDeg);
        Assert.True(double.IsNaN(ToolfaceCorrection.Apply(raw with {FormatId=DspFrameFormat.Geomash},11).OtkMagDeg));
    }

    [Fact]
    public void ToolfaceOutputs_WrapAfterRounding_AndNeverFabricateAnAbsentAngle()
    {
        var native = new DspFrameDataNative { FormatId = DspFrameFormat.Std, OtkMagDeg = 350,
            OtkGravDeg = -1, OtkStatDeg = 400 };
        var raw = FrameSnapshot.FromNative(in native);
        var f = ToolfaceCorrection.Apply(raw, 9.99);
        var reading = new ToolfaceReading(0, DspToolfaceChannel.Magnetic, 1, f.OtkMagDeg, 92, 0.1);
        var map = WitsMappingProfile.CreateDefault();
        Assert.Contains("07170.0", WitsCodec.BuildPriorityToolfacePacket(reading, null, map));
        string full = WitsCodec.BuildTelemetryFramePacket(f, null, map);
        Assert.Contains("07170.0", full);
        Assert.DoesNotContain("0716", full);
        Assert.Empty(WitsCodec.BuildPriorityToolfacePacket(reading with { AngleDeg = double.NaN }, null, map));
        var item = new DrillerPanelDispatchItem(false, f.OtkMagDeg, DspToolfaceChannel.Magnetic,
            92, 30, 70, 5, false, 0);
        var burst = Nash4ByteProtocol.BuildFullFrameBurst(item);
        Assert.Equal(Nash4ByteProtocol.AddrOtkMag, burst[0]);
        Assert.Equal(0, burst[1] | burst[2]);
        var six = ThirdParty6ByteProtocol.BuildToolfaceFrame(item);
        Assert.Equal(0, six[2] | six[3]);
        var noOtk = Nash4ByteProtocol.BuildFullFrameBurst(item with {ToolfaceDeg=double.NaN});
        Assert.Equal(17, noOtk.Length);
        Assert.Equal(Nash4ByteProtocol.AddrZu, noOtk[0]);
    }

    [Fact]
    public async Task RunToolface_FromLiveCallbacks_SwitchAndReopenCorrectExactlyOnce()
    {
        var root = Directory.CreateTempSubdirectory("provodka-run-otk-").FullName;
        try
        {
            var fake = new FakeDspEngine();
            var pending = new System.Collections.Concurrent.ConcurrentQueue<Action>();
            bool queueUi = false;
            using var vm = new MainWindowViewModel(engineFactory: _ => fake,
                uiDispatcher: a => { if (Volatile.Read(ref queueUi)) pending.Enqueue(a); else a(); },
                usoScanner: () => new UsoProbeResult("mock",true,206,DspStatusCode.Ok),
                stateFilePath:Path.Combine(root,"ui.json"), autoStart:true);
            for (int i=0; i<100 && !vm.IsConnected; i++) await Task.Delay(20);
            Assert.True(vm.IsConnected);
            var project = vm.CreateProjectInDirectory(root, timeZone: "+05:00");
            RunWorkspace Create(double shift)
            {
                var dlg = vm.BuildCreateRunDialogViewModel();
                dlg.ToolfaceOffsetText = shift.ToString(CultureInfo.InvariantCulture);
                dlg.ToolfaceOffsetConfirmed = true;
                Assert.True(dlg.TryBuildResult(out var result));
                return vm.CreateRunFromDialogResult(result!);
            }
            var run = Create(20);
            fake.EmitToolface(new ToolfaceReading(1,DspToolfaceChannel.Gravity,1,350,90,.1));
            fake.EmitToolface(new ToolfaceReading(2,DspToolfaceChannel.Magnetic,2,75,90,.1));
            fake.EmitToolface(new ToolfaceReading(3,DspToolfaceChannel.Static,3,10,90,.1));
            Assert.Equal(30.0,vm.ToolfaceAngleDeg);
            Assert.Equal(10,vm.ToolfaceHistory[0].AngleDeg);
            vm.SetCurrentToolfaceAsTargetCommand.Execute(null);
            Assert.Equal(30,vm.ToolfaceTargetDeg);
            var native = new DspFrameDataNative {FrameNumber=1, FormatId=DspFrameFormat.Std,
                IsStaticMode=1, OtkGravDeg=350,OtkMagDeg=75,OtkStatDeg=10,AzTrueDeg=270};
            var raw = FrameSnapshot.FromNative(in native) with {ContainsHeldToolfaces=true};
            fake.EmitFrame(raw);
            Assert.Equal($"{10:F1}°",vm.GravityToolfaceText);
            Assert.Equal($"{95:F1}°",vm.MagneticToolfaceText);
            Assert.Equal($"{30:F1}°",vm.StaticToolfaceText);
            Assert.Equal(30,run.TimeLogs.Single().OtkDeg);
            vm.CaptureStaticSurvey();
            Assert.Equal(30,run.Stations.Single().OtkStaticDeg);
            Assert.Equal(270,run.Stations.Single().AzimuthTrueDeg);
            Assert.Equal(350,raw.OtkGravDeg);

            // Posted before switching; an obsolete frame must never land in the new run.
            Volatile.Write(ref queueUi,true);
            fake.EmitToolface(new ToolfaceReading(4,DspToolfaceChannel.Gravity,1,200,90,.1));
            fake.EmitFrame(raw with {FrameNumber=2});
            Volatile.Write(ref queueUi,false);
            var second=Create(-15);
            while (pending.TryDequeue(out var a)) a();
            Assert.Empty(second.TimeLogs);
            Assert.False(vm.IsToolfaceAngleValid);
            Assert.Equal("—",vm.GravityToolfaceText);
            fake.EmitToolface(new ToolfaceReading(5,DspToolfaceChannel.Magnetic,2,5,90,.1));
            fake.EmitFrame(raw with {FrameNumber=3,IsStaticMode=false});
            Assert.Equal(350,second.TimeLogs.Single().OtkDeg);
            Assert.Equal("—",vm.GravityToolfaceText); // held 350° from first run is not valid
            Assert.Equal("—",vm.StaticToolfaceText);
            Assert.Equal($"{350:F1}°",vm.MagneticToolfaceText);
            var reopened=vm.LoadProjectFromDirectory(project.RootDirectory,run.BhaRun.RunNumber);
            Assert.Equal(20,vm.ToolfaceOffsetDeg);
            Assert.Equal(30,reopened.GetActiveRun()!.TimeLogs.Single().OtkDeg);
            Assert.Equal(30,reopened.GetActiveRun()!.Stations.Single().OtkStaticDeg);
            Assert.False(vm.IsToolfaceAngleValid);
        }
        finally { Directory.Delete(root,true); }
    }
}
