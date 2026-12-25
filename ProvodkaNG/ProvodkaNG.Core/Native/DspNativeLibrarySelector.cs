using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;

namespace ProvodkaNG.Core.Native;

internal readonly record struct DspNativeLibrarySelection(nint Handle, string Path, bool IsOptimized);

/// <summary>Windows x64 side-by-side scalar/AVX2 DSP selection. Never load an AVX2
/// module before AVX2, FMA, BMI1/2 and LZCNT are enabled by the runtime (CPU and OS state).
/// </summary>
internal static class DspNativeLibrarySelector
{
    internal const string BaselineName = "DspCore.dll";
    internal const string OptimizedName = "DspCore.Avx2.dll";

    internal static bool CanUseAvx2 => SupportsOptimized(
        RuntimeInformation.ProcessArchitecture, Avx2.IsSupported, Fma.IsSupported,
        Bmi1.IsSupported, Bmi2.IsSupported, Lzcnt.IsSupported);

    // /arch:AVX2 can emit additional BMI instructions. Use the scalar bundle
    // unless the runtime also reports BMI1, BMI2 and LZCNT.
    internal static bool SupportsOptimized(Architecture architecture, bool avx2, bool fma,
        bool bmi1, bool bmi2, bool lzcnt) =>
        architecture == Architecture.X64 && avx2 && fma && bmi1 && bmi2 && lzcnt;

    /// <summary>
    /// Selection alone is independent of CPU and native loading to permit deterministic tests.
    /// Each directory is a bundle: use the optimized sibling only on a capable runtime;
    /// otherwise load its baseline. Once a bundle is present, do not mix it with another
    /// location or fall back to PATH (potentially containing an old AVX2-only DspCore.dll).
    /// </summary>
    internal static DspNativeLibrarySelection SelectWindows(
        IEnumerable<string> baselinePaths,
        bool canUseOptimized,
        Func<string, bool> exists,
        Func<string, bool, nint> tryLoadCandidate)
    {
        foreach (string baseline in baselinePaths)
        {
            string optimized = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(baseline)!, OptimizedName);
            bool baselineExists = exists(baseline);
            bool optimizedExists = exists(optimized);
            if (!baselineExists && !optimizedExists)
                continue;

            if (!baselineExists)
                throw new DllNotFoundException($"The DSP bundle is missing its mandatory baseline {baseline}.");

            if (canUseOptimized && optimizedExists)
            {
                nint optimizedHandle = tryLoadCandidate(optimized, true);
                if (optimizedHandle != nint.Zero)
                    return new(optimizedHandle, optimized, true);
            }

            nint baselineHandle = tryLoadCandidate(baseline, false);
            if (baselineHandle != nint.Zero)
                return new(baselineHandle, baseline, false);

            throw new DllNotFoundException($"Could not load DSP baseline {baseline}.");
        }

        throw new DllNotFoundException($"Could not find {BaselineName} in the application or development directories.");
    }

    // Reject a wrong/stale optimized module before returning any of its P/Invoke addresses.
    // The packaged baseline must always be scalar; its filename is the compatibility contract.
    // Do not probe a legacy binary of unknown ISA by executing code on an unsupported runtime.
    internal static nint TryLoadWindowsCandidate(string path, bool optimized)
    {
        if (optimized && !CanUseAvx2)
            return nint.Zero;

        nint handle = nint.Zero;
        bool accepted = false;
        try
        {
            if (!NativeLibrary.TryLoad(path, out handle))
                return nint.Zero;

            if (optimized && !IsCompatibleOptimized(handle))
                return nint.Zero;

            accepted = true;
            return handle;
        }
        catch (DllNotFoundException)
        {
            return nint.Zero;
        }
        catch (BadImageFormatException)
        {
            return nint.Zero;
        }
        finally
        {
            if (!accepted && handle != nint.Zero)
                NativeLibrary.Free(handle);
        }
    }

    private static bool IsCompatibleOptimized(nint handle)
    {
        // Verify all currently bound DSP exports, including the archive/history ABI,
        // so an incomplete optimized DLL falls back to the baseline before any import is bound.
        foreach (Type type in new[] { typeof(DspNativeMethods), typeof(HistoryNative) })
        {
            foreach (MethodInfo method in type.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic))
            {
                if (method.GetCustomAttribute<DllImportAttribute>() is { } import &&
                    import.Value == DspNativeMethods.LibraryName &&
                    !NativeLibrary.TryGetExport(handle, import.EntryPoint ?? method.Name, out _))
                    return false;
            }
        }

        if (!NativeLibrary.TryGetExport(handle, "dsp_get_simd_isa", out nint export))
            return false;

        var getIsa = Marshal.GetDelegateForFunctionPointer<GetIsaDelegate>(export);
        return string.Equals(Marshal.PtrToStringAnsi(getIsa()), "AVX2", StringComparison.Ordinal);
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate nint GetIsaDelegate();
}
