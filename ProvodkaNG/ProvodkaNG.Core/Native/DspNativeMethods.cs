using System.Reflection;
using System.Runtime.InteropServices;

namespace ProvodkaNG.Core.Native;

/// <summary>
/// Cross-platform P/Invoke bindings to DspCore.dll (Windows) / libDspCore.so (Linux) / libDspCore.dylib (macOS).
/// Registers a custom DllImportResolver to locate the native binary across standard build and deployment paths.
/// </summary>
public static unsafe class DspNativeMethods
{
    public const string LibraryName = "DspCore";

    // All P/Invoke sites (including HistoryNative) must bind to the same module.
    // Keep that reference for the lifetime of the process, never unload a selected DLL.
    private static readonly object LibraryLoadLock = new();
    private static DspNativeLibrarySelection? _selectedLibrary;
    private static readonly Lazy<bool> ResolverRegistration = new(() =>
    {
        NativeLibrary.SetDllImportResolver(typeof(DspNativeMethods).Assembly, ResolveLibrary);
        return true;
    });

    // HistoryNative may be the first native call in a history-only session.
    // Register before any method in this assembly can bind an import.
#pragma warning disable CA2255
    [System.Runtime.CompilerServices.ModuleInitializer]
    internal static void RegisterResolver() => EnsureResolverRegistered();
#pragma warning restore CA2255

    public static void EnsureResolverRegistered() => _ = ResolverRegistration.Value;

    internal static DspNativeLibrarySelection LoadedLibrary
    {
        get
        {
            lock (LibraryLoadLock)
            {
                if (_selectedLibrary is { } loaded)
                    return loaded;

                // Cache only successful loads: development sessions can recover from
                // a temporarily missing DLL without restarting the managed application.
                var selection = LoadLibrary();
                _selectedLibrary = selection;
                return selection;
            }
        }
    }

    private static nint ResolveLibrary(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (!string.Equals(libraryName, LibraryName, StringComparison.Ordinal))
            return nint.Zero;

        return LoadedLibrary.Handle;
    }

    private static DspNativeLibrarySelection LoadLibrary()
    {
        // Preserve the existing Unix system-library search. On Windows only explicit,
        // known baseline locations are searched, so an unrelated DLL on PATH cannot win.
        nint handle;
        if (!OperatingSystem.IsWindows() &&
            NativeLibrary.TryLoad(LibraryName, typeof(DspNativeMethods).Assembly, null, out handle))
            return new(handle, LibraryName, false);

        string fileName = OperatingSystem.IsWindows()
            ? "DspCore.dll"
            : OperatingSystem.IsMacOS()
                ? "libDspCore.dylib"
                : "libDspCore.so";

        string baseDir = AppContext.BaseDirectory;
        string[] candidates =
        [
            Path.Combine(baseDir, fileName),
            Path.Combine(baseDir, "runtimes", RuntimeInformation.RuntimeIdentifier, "native", fileName),
            Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "..", "dsp_core", "out", "build", "x64-Debug", fileName)),
            Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "..", "dsp_core", "out", "build", "x64-Release", fileName)),
            Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "..", "dsp_core", "out", "build", "Debug", fileName)),
            Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "..", "dsp_core", "out", "build", "Release", fileName)),
            Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "..", "dsp_core", "out", "build", fileName)),
            Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "..", "dsp_core", "build", "Debug", fileName)),
            Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "..", "dsp_core", "build", "Release", fileName)),
            Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "..", "dsp_core", "build", fileName)),
            Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), "dsp_core", "out", "build", "x64-Debug", fileName)),
            Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), "dsp_core", "out", "build", "x64-Release", fileName)),
            Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), "dsp_core", "out", "build", "Debug", fileName)),
            Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), "dsp_core", "out", "build", "Release", fileName)),
            Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), "dsp_core", "out", "build", fileName)),
            Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), "dsp_core", "build", "Debug", fileName)),
            Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), "dsp_core", "build", "Release", fileName)),
            Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), "dsp_core", "build", fileName))
        ];

        if (OperatingSystem.IsWindows())
            return DspNativeLibrarySelector.SelectWindows(candidates,
                DspNativeLibrarySelector.CanUseAvx2, File.Exists,
                DspNativeLibrarySelector.TryLoadWindowsCandidate);

        foreach (string path in candidates)
        {
            if (File.Exists(path) && NativeLibrary.TryLoad(path, out handle))
                return new(handle, path, false);
        }

        throw new DllNotFoundException($"Could not find or load {fileName}.");
    }

    [DllImport(LibraryName, EntryPoint = "dsp_config_default", CallingConvention = CallingConvention.StdCall)]
    public static extern void ConfigDefault(out DspConfigNative cfg);

    [DllImport(LibraryName, EntryPoint = "dsp_create", CallingConvention = CallingConvention.StdCall)]
    public static extern nint Create(in DspConfigNative cfg, in DspCallbacksNative callbacks);

    [DllImport(LibraryName, EntryPoint = "dsp_destroy", CallingConvention = CallingConvention.StdCall)]
    public static extern void Destroy(nint engine);

    [DllImport(LibraryName, EntryPoint = "dsp_configure", CallingConvention = CallingConvention.StdCall)]
    public static extern DspStatusCode Configure(nint engine, in DspConfigNative cfg);

    [DllImport(LibraryName, EntryPoint = "dsp_load_fir_file", CallingConvention = CallingConvention.StdCall, CharSet = CharSet.Ansi)]
    public static extern int LoadFirFile(nint engine, [MarshalAs(UnmanagedType.LPUTF8Str)] string path);

    [DllImport(LibraryName, EntryPoint = "dsp_start", CallingConvention = CallingConvention.StdCall)]
    public static extern DspStatusCode Start(nint engine);

    [DllImport(LibraryName, EntryPoint = "dsp_stop", CallingConvention = CallingConvention.StdCall)]
    public static extern void Stop(nint engine);

    [DllImport(LibraryName, EntryPoint = "dsp_push_samples", CallingConvention = CallingConvention.StdCall)]
    public static extern DspStatusCode PushSamples(nint engine, double* samples, int count, int overflowFlag);

    [DllImport(LibraryName, EntryPoint = "dsp_get_last_frame", CallingConvention = CallingConvention.StdCall)]
    public static extern DspStatusCode GetLastFrame(nint engine, out DspFrameDataNative outFrame);

    [DllImport(LibraryName, EntryPoint = "dsp_get_step_h", CallingConvention = CallingConvention.StdCall)]
    public static extern double GetStepH(nint engine);

    [DllImport(LibraryName, EntryPoint = "dsp_get_simd_isa", CallingConvention = CallingConvention.StdCall)]
    public static extern nint GetSimdIsaPtr();

    public static string GetSimdIsa()
    {
        nint ptr = GetSimdIsaPtr();
        return ptr == nint.Zero ? "UNKNOWN" : Marshal.PtrToStringAnsi(ptr) ?? "UNKNOWN";
    }

    [DllImport(LibraryName, EntryPoint = "dsp_is_running", CallingConvention = CallingConvention.StdCall)]
    public static extern int IsRunning(nint engine);

    [DllImport(LibraryName, EntryPoint = "dsp_probe_legacy_uso", CallingConvention = CallingConvention.StdCall)]
    public static extern DspStatusCode ProbeLegacyUso(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string portName,
        out int outUsoId);

    [DllImport(LibraryName, EntryPoint = "dsp_scan_legacy_uso", CallingConvention = CallingConvention.StdCall)]
    public static extern DspStatusCode ScanLegacyUso(
        byte* outPortBuf,
        int bufLen,
        out int outUsoId);

    [DllImport(LibraryName, EntryPoint = "dsp_scan_legacy_uso_diag", CallingConvention = CallingConvention.StdCall)]
    public static extern DspStatusCode ScanLegacyUsoDiag(
        byte* outPortBuf,
        int bufLen,
        out int outUsoId,
        byte* outDiagBuf,
        int diagLen);

    [DllImport(LibraryName, EntryPoint = "dsp_parse_legacy_packet", CallingConvention = CallingConvention.StdCall)]
    public static extern DspStatusCode ParseLegacyPacket(
        byte* packet,
        int packetLen,
        int bitMode,
        out int outSample);

    [DllImport(LibraryName, EntryPoint = "dsp_uso_v2_options_default", CallingConvention = CallingConvention.StdCall)]
    public static extern void UsoV2OptionsDefault(out DspUsoV2OptionsNative opts);

    [DllImport(LibraryName, EntryPoint = "dsp_set_uso_v2_options", CallingConvention = CallingConvention.StdCall)]
    public static extern DspStatusCode SetUsoV2Options(nint engine, in DspUsoV2OptionsNative opts);

    [DllImport(LibraryName, EntryPoint = "dsp_get_uso_info", CallingConvention = CallingConvention.StdCall)]
    public static extern DspStatusCode GetUsoInfo(nint engine, out DspUsoRuntimeInfoNative outInfo);

    [DllImport(LibraryName, EntryPoint = "dsp_uso_recalibrate", CallingConvention = CallingConvention.StdCall)]
    public static extern DspStatusCode UsoRecalibrate(nint engine);

    [DllImport(LibraryName, EntryPoint = "dsp_uso_reset_adc", CallingConvention = CallingConvention.StdCall)]
    public static extern DspStatusCode UsoResetAdc(nint engine);

    [DllImport(LibraryName, EntryPoint = "dsp_uso_refresh_diag", CallingConvention = CallingConvention.StdCall)]
    public static extern DspStatusCode UsoRefreshDiag(nint engine);

    [DllImport(LibraryName, EntryPoint = "dsp_sync_window_points", CallingConvention = CallingConvention.StdCall)]
    public static extern int SyncWindowPoints(IntPtr engine);

    [DllImport(LibraryName, EntryPoint = "dsp_get_locked_profile", CallingConvention = CallingConvention.StdCall)]
    public static extern int GetLockedProfile(IntPtr engine, int* output, int capacity);

    [DllImport(LibraryName, EntryPoint = "dsp_set_pc_filter_mode", CallingConvention = CallingConvention.StdCall)]
    public static extern DspStatusCode SetPcFilterMode(nint engine, int mode);

    [DllImport(LibraryName, EntryPoint = "dsp_get_sync_corr_trace", CallingConvention = CallingConvention.StdCall)]
    public static extern int GetSyncCorrTrace(
        nint engine,
        int* outTrace,
        int maxCount,
        out int outLivePct,
        out int outLockedPct,
        out int outLockCount);

    [DllImport(LibraryName, EntryPoint = "dsp_get_sp_search_status", CallingConvention = CallingConvention.StdCall)]
    public static extern DspStatusCode GetSpSearchStatus(nint engine, out DspSpSearchStatusNative outStatus);

    [DllImport(LibraryName, EntryPoint = "dsp_get_accum_profile", CallingConvention = CallingConvention.StdCall)]
    public static extern int GetAccumProfile(nint engine, double* outProfile, int capacity);

    [DllImport(LibraryName, EntryPoint = "dsp_set_frame_max_mode", CallingConvention = CallingConvention.StdCall)]
    public static extern DspStatusCode SetFrameMaxMode(nint engine, int enabled, int qualityPct, int badLimit);

    [DllImport(LibraryName, EntryPoint = "dsp_cancel_sync", CallingConvention = CallingConvention.StdCall)]
    public static extern DspStatusCode CancelSync(nint engine);

    [DllImport(LibraryName, EntryPoint = "dsp_reset_sp_history", CallingConvention = CallingConvention.StdCall)]
    public static extern DspStatusCode ResetSpHistory(nint engine);

    [DllImport(LibraryName, EntryPoint = "dsp_azimuth_config_default_v1", CallingConvention = CallingConvention.StdCall)]
    public static extern void AzimuthConfigDefault(out DspAzimuthConfigNative cfg);

    [DllImport(LibraryName, EntryPoint = "dsp_set_azimuth_config_v1", CallingConvention = CallingConvention.StdCall)]
    public static extern DspStatusCode SetAzimuthConfig(nint engine, in DspAzimuthConfigNative cfg);

    [DllImport(LibraryName, EntryPoint = "dsp_set_azimuth_context_v1", CallingConvention = CallingConvention.StdCall)]
    public static extern DspStatusCode SetAzimuthContext(nint engine, double measuredDepthM, long timestampUs);

    [DllImport(LibraryName, EntryPoint = "dsp_get_azimuth_result_v1", CallingConvention = CallingConvention.StdCall)]
    public static extern DspStatusCode GetAzimuthResult(nint engine, out DspAzimuthResultNative outResult);

    [DllImport(LibraryName, EntryPoint = "dsp_reset_azimuth_state_v1", CallingConvention = CallingConvention.StdCall)]
    public static extern DspStatusCode ResetAzimuthState(nint engine, int clearLastGood);

    [DllImport(LibraryName, EntryPoint = "dsp_azimuth_eval_create_v1", CallingConvention = CallingConvention.StdCall)]
    public static extern nint AzimuthEvalCreate(in DspAzimuthConfigNative cfg);

    [DllImport(LibraryName, EntryPoint = "dsp_azimuth_eval_destroy_v1", CallingConvention = CallingConvention.StdCall)]
    public static extern void AzimuthEvalDestroy(nint eval);

    [DllImport(LibraryName, EntryPoint = "dsp_azimuth_eval_configure_v1", CallingConvention = CallingConvention.StdCall)]
    public static extern DspStatusCode AzimuthEvalConfigure(nint eval, in DspAzimuthConfigNative cfg);

    [DllImport(LibraryName, EntryPoint = "dsp_azimuth_eval_process_v1", CallingConvention = CallingConvention.StdCall)]
    public static extern DspStatusCode AzimuthEvalProcess(
        nint eval,
        in DspAzimuthObservationNative obs,
        out DspAzimuthResultNative outResult);

    [DllImport(LibraryName, EntryPoint = "dsp_azimuth_eval_reset_v1", CallingConvention = CallingConvention.StdCall)]
    public static extern DspStatusCode AzimuthEvalReset(nint eval, int clearLastGood);

    [DllImport(LibraryName, EntryPoint = "dsp_rm_context_config_default_v1", CallingConvention = CallingConvention.StdCall)]
    public static extern void RmContextConfigDefault(out DspRmContextConfigNative cfg);

    [DllImport(LibraryName, EntryPoint = "dsp_set_rm_context_config_v1", CallingConvention = CallingConvention.StdCall)]
    public static extern DspStatusCode SetRmContextConfig(nint engine, in DspRmContextConfigNative cfg);

    [DllImport(LibraryName, EntryPoint = "dsp_set_rm_context_frame_context_v1", CallingConvention = CallingConvention.StdCall)]
    public static extern DspStatusCode SetRmContextFrameContext(
        nint engine,
        double measuredDepthM,
        int mdValid,
        long timestampUs);

    [DllImport(LibraryName, EntryPoint = "dsp_rm_context_take_result_v1", CallingConvention = CallingConvention.StdCall)]
    public static extern DspStatusCode RmContextTakeResult(nint engine, out DspRmContextResultNative outResult);

    [DllImport(LibraryName, EntryPoint = "dsp_rm_context_get_last_result_v1", CallingConvention = CallingConvention.StdCall)]
    public static extern DspStatusCode RmContextGetLastResult(nint engine, out DspRmContextResultNative outResult);

    [DllImport(LibraryName, EntryPoint = "dsp_rm_context_reset_v1", CallingConvention = CallingConvention.StdCall)]
    public static extern DspStatusCode RmContextReset(nint engine);

    [DllImport(LibraryName, EntryPoint = "dsp_rm_context_eval_create_v1", CallingConvention = CallingConvention.StdCall)]
    public static extern nint RmContextEvalCreate(in DspRmContextConfigNative cfg);

    [DllImport(LibraryName, EntryPoint = "dsp_rm_context_eval_destroy_v1", CallingConvention = CallingConvention.StdCall)]
    public static extern void RmContextEvalDestroy(nint eval);

    [DllImport(LibraryName, EntryPoint = "dsp_rm_context_eval_configure_v1", CallingConvention = CallingConvention.StdCall)]
    public static extern DspStatusCode RmContextEvalConfigure(nint eval, in DspRmContextConfigNative cfg);

    [DllImport(LibraryName, EntryPoint = "dsp_rm_context_eval_process_v1", CallingConvention = CallingConvention.StdCall)]
    public static extern DspStatusCode RmContextEvalProcess(
        nint eval,
        in DspRmContextObservationNative obs,
        out DspRmContextResultNative outResult);

    [DllImport(LibraryName, EntryPoint = "dsp_rm_context_eval_reset_v1", CallingConvention = CallingConvention.StdCall)]
    public static extern DspStatusCode RmContextEvalReset(nint eval);
}
