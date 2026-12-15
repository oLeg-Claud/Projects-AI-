using System.Runtime.InteropServices;
using ProvodkaNG.Core.Models;

namespace ProvodkaNG.Core.Native;

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct HistoryGrid
{
    internal double Sp, Step, Phase, Period;
    internal fixed byte Codes[128], Quality[128];
    internal int PriorCount, FrameNumber;
    internal fixed double VectorStart[128];
    internal int SyncPct, Drift;
}

internal sealed record HistoryBlock(DspConfigNative Config, long Segment, long First, double Delay,
    HistoryGrid[] Grids, int Flags, uint? BatchIndex, uint? BatchMs, uint? BatchOffset);

internal static unsafe class HistoryNative
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Block
    {
        public DspConfigNative Config;
        public long Segment, First;
        public double Delay;
        public int Count;
        public HistoryGrid* Grids;
        public uint HasClock, BatchIndex, BatchMs, BatchOffset;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Result
    {
        public DspFrameDataNative Frame;
        public fixed double Positions[128], Values[128];
        public fixed int Kinds[128];
        public double ResolvedSp;
    }

    [DllImport(DspNativeMethods.LibraryName, EntryPoint = "dsp_history_block_v1", CallingConvention = CallingConvention.StdCall)]
    private static extern Block* GetBlock();

    [DllImport(DspNativeMethods.LibraryName, EntryPoint = "dsp_history_previous_v1", CallingConvention = CallingConvention.StdCall)]
    internal static extern int Previous(in DspConfigNative cfg, ref HistoryGrid next, int intervals, double* profile,
        long first, double* filtered, int length);

    [DllImport(DspNativeMethods.LibraryName, EntryPoint = "dsp_history_decode_v1", CallingConvention = CallingConvention.StdCall)]
    internal static extern int Decode(in DspConfigNative cfg, in HistoryGrid grid, long first,
        double* filtered, int length, out Result result);

    // Copy before returning from on_signal. Older native libraries still support live decoding.
    private static bool _unavailable;
    internal static HistoryBlock? Capture(int flags)
    {
        if (_unavailable) return null;
        try
        {
            var b = GetBlock();
            return b == null ? null : new(b->Config, b->Segment, b->First, b->Delay,
                new ReadOnlySpan<HistoryGrid>(b->Grids, b->Count).ToArray(), flags,
                b->HasClock != 0 ? b->BatchIndex : null, b->HasClock != 0 ? b->BatchMs : null,
                b->HasClock != 0 ? b->BatchOffset : null);
        }
        catch (EntryPointNotFoundException) { _unavailable = true; return null; }
    }
}
