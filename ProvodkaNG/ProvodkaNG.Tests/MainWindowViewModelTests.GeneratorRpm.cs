using ProvodkaNG.Core;
using ProvodkaNG.Desktop.ViewModels;
using ProvodkaNG.Core.Models;
using ProvodkaNG.Core.Native;
using Xunit;

namespace ProvodkaNG.Tests;

public sealed partial class MainWindowViewModelTests
{
    private static unsafe FrameSnapshot MakeGeneratorRpmFrame(
        DspFrameFormat format, int serviceMode, int raw, int rpm, int frameNo = 1,
        int badReliabilitySlot = -1, int? headerMode = null, int crcValid = -1)
    {
        int[] slots = format switch
        {
            DspFrameFormat.StdGk => [1, 3, 8, 12, 14],
            DspFrameFormat.GkRetr => [2, 4, 9, 14, 16],
            DspFrameFormat.NdmGkRetr => [2, 4, 6, 8, 10],
            DspFrameFormat.Std => [1, 6, 10, 15, 19],
            DspFrameFormat.StdRetr => [2, 7, 12, 17, 22],
            _ => []
        };
        var native = new DspFrameDataNative
        {
            FrameNumber = frameNo, FormatId = format, ServiceMode = serviceMode,
            RpmZts = rpm, CrcValid = crcValid, VectorCount = 104,
            OtkGravDeg = -1, OtkMagDeg = -1, OtkStatDeg = -1
        };
        for (int i = 0; i < native.VectorCount; i++) native.Reliabilities[i] = 95;
        native.Vectors5Bit[0] = (byte)(headerMode ?? serviceMode);
        for (int j = 0; j < slots.Length; j++)
            native.Vectors5Bit[slots[j]] = (byte)(((raw >> (8 - j*2)) & 3) << 3);
        if (badReliabilitySlot >= 0)
            native.Reliabilities[badReliabilitySlot] = 10;
        return FrameSnapshot.FromNative(native);
    }

    [Theory]
    [InlineData(DspFrameFormat.StdGk, 3)]
    [InlineData(DspFrameFormat.GkRetr, 4)]
    [InlineData(DspFrameFormat.NdmGkRetr, 6)]
    [InlineData(DspFrameFormat.Std, 15)]
    [InlineData(DspFrameFormat.StdRetr, 17)]
    public void GeneratorRpm_OnlyActualModeZeroWithAllReliableWireBits(DspFrameFormat format, int requiredSlot)
    {
        Assert.True(MainWindowViewModel.TryGetGeneratorRpm(MakeGeneratorRpmFrame(format, 0, 123, 2460), 55,
            out int rpm, out int rel));
        Assert.Equal(2460, rpm);
        Assert.Equal(95, rel);
        // The zero sentinel may NOT be confused with a transmitted, reliable zero.
        Assert.True(MainWindowViewModel.TryGetGeneratorRpm(MakeGeneratorRpmFrame(format, 0, 0, 0), 55, out rpm, out _));
        Assert.Equal(0, rpm);
        Assert.False(MainWindowViewModel.TryGetGeneratorRpm(MakeGeneratorRpmFrame(format, 1, 65, 0), 55, out _, out _));
        Assert.False(MainWindowViewModel.TryGetGeneratorRpm(MakeGeneratorRpmFrame(format, 0, 0, 0, badReliabilitySlot: 0), 55, out _, out _));
        Assert.False(MainWindowViewModel.TryGetGeneratorRpm(MakeGeneratorRpmFrame(format, 0, 0, 0, badReliabilitySlot: requiredSlot), 55, out _, out _));
        Assert.False(MainWindowViewModel.TryGetGeneratorRpm(MakeGeneratorRpmFrame(format, 0, 123, 2460, headerMode: 2), 55, out _, out _));
        Assert.False(MainWindowViewModel.TryGetGeneratorRpm(MakeGeneratorRpmFrame(format, 0, 0, 2460), 55, out _, out _));
        Assert.False(MainWindowViewModel.TryGetGeneratorRpm(MakeGeneratorRpmFrame(format, 0, 123, 2460, crcValid: 0), 55, out _, out _));
    }

    [Theory]
    [InlineData(DspFrameFormat.Geomash)]
    [InlineData(DspFrameFormat.GeomashRetr)]
    [InlineData(DspFrameFormat.Geomash256)]
    [InlineData(DspFrameFormat.Geomash256Retr)]
    public void GeneratorRpm_UnsupportedFormatDoesNotInventValues(DspFrameFormat format)
    {
        Assert.False(MainWindowViewModel.TryGetGeneratorRpm(MakeGeneratorRpmFrame(format, 0, 0, 0),
            55, out _, out _));
    }

    [Fact]
    public async Task GeneratorRpm_Format12LiveCallbackShowsMissingValidHeldZeroAndReset()
    {
        var fake = new FakeDspEngine();
        using var vm = new MainWindowViewModel(engineFactory: _ => fake, uiDispatcher: a => a(),
            usoScanner: () => new UsoProbeResult("mock", true, 206, DspStatusCode.Ok), autoStart: true);
        for (int i = 0; i < 100 && !vm.IsConnected; i++) await Task.Delay(20);
        Assert.True(vm.IsConnected);
        vm.SelectedFormat = vm.FormatOptions.Single(f => f.Format == DspFrameFormat.Std);
        vm.DcpThreshold = 55;

        Assert.Equal("—", vm.GeneratorRpmDisplay);
        // Real installed transmitter multiplexes temperature etc., and skips option 0.
        fake.EmitFrame(MakeGeneratorRpmFrame(DspFrameFormat.Std, 1, 63, 0));
        Assert.Null(vm.GeneratorRpm);
        Assert.Equal("—", vm.GeneratorRpmDisplay);
        Assert.Contains("не получены", vm.GeneratorRpmStatusText);

        fake.EmitFrame(MakeGeneratorRpmFrame(DspFrameFormat.Std, 0, 123, 2460, 2));
        Assert.Equal(2460, vm.GeneratorRpm);
        Assert.Equal("2460", vm.GeneratorRpmDisplay);
        Assert.False(vm.GeneratorRpmHeld);
        Assert.Contains("кадр 2", vm.GeneratorRpmStatusText);

        fake.EmitFrame(MakeGeneratorRpmFrame(DspFrameFormat.Std, 2, 124, 2460, 3));
        Assert.Equal(2460, vm.GeneratorRpm);
        Assert.True(vm.GeneratorRpmHeld);
        Assert.Contains("посл.", vm.GeneratorRpmDisplay);
        Assert.Contains("кадр 2", vm.GeneratorRpmStatusText);
        fake.EmitFrame(MakeGeneratorRpmFrame(DspFrameFormat.Std, 0, 0, 0, 4, badReliabilitySlot: 19));
        Assert.Equal(2460, vm.GeneratorRpm);
        Assert.True(vm.GeneratorRpmHeld);

        fake.EmitFrame(MakeGeneratorRpmFrame(DspFrameFormat.Std, 0, 0, 0, 5));
        Assert.Equal(0, vm.GeneratorRpm);
        Assert.False(vm.GeneratorRpmHeld);
        Assert.Equal("0", vm.GeneratorRpmDisplay);
        vm.DcpThreshold = 96;
        Assert.Equal("—", vm.GeneratorRpmDisplay);
        vm.DcpThreshold = 55;
        fake.EmitFrame(MakeGeneratorRpmFrame(DspFrameFormat.Std, 0, 200, 4000, 6));
        Assert.Equal(4000, vm.GeneratorRpm);

        vm.CancelSyncCommand.Execute(null);
        Assert.Null(vm.GeneratorRpm);
        Assert.Equal("—", vm.GeneratorRpmDisplay);

        fake.EmitFrame(MakeGeneratorRpmFrame(DspFrameFormat.Std, 0, 100, 2000, 7));
        Assert.Equal(2000, vm.GeneratorRpm);
        vm.SelectedFormat = vm.FormatOptions.Single(f => f.Format == DspFrameFormat.Geomash);
        Assert.Equal("—", vm.GeneratorRpmDisplay);
        fake.EmitFrame(MakeGeneratorRpmFrame(DspFrameFormat.Std, 0, 100, 2000, 8));
        Assert.Equal("—", vm.GeneratorRpmDisplay); // old queued format is ignored
        fake.EmitFrame(MakeGeneratorRpmFrame(DspFrameFormat.Geomash, 0, 100, 2000, 9));
        Assert.Equal("—", vm.GeneratorRpmDisplay);
    }
}
