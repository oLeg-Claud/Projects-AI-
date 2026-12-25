using System.Runtime.InteropServices;
using ProvodkaNG.Core.Native;
using Xunit;

namespace ProvodkaNG.Tests;

public sealed class DspNativeLibrarySelectorTests
{
    [Theory]
    [InlineData(Architecture.X64, true, true, true, true, true, true)]
    [InlineData(Architecture.X64, false, true, true, true, true, false)]
    [InlineData(Architecture.X64, true, false, true, true, true, false)]
    [InlineData(Architecture.X64, false, false, true, true, true, false)]
    [InlineData(Architecture.X64, true, true, false, true, true, false)]
    [InlineData(Architecture.X64, true, true, true, false, true, false)]
    [InlineData(Architecture.X64, true, true, true, true, false, false)]
    [InlineData(Architecture.Arm64, true, true, true, true, true, false)]
    [InlineData(Architecture.X86, true, true, true, true, true, false)]
    public void OptimizedSelectionRequiresX64Avx2FmaBmiAndLzcnt(
        Architecture arch, bool avx2, bool fma, bool bmi1, bool bmi2, bool lzcnt, bool expected) =>
        Assert.Equal(expected, DspNativeLibrarySelector.SupportsOptimized(arch, avx2, fma, bmi1, bmi2, lzcnt));

    [Theory]
    [InlineData(false, true, true, false)]
    [InlineData(true, true, true, true)]
    [InlineData(true, false, true, false)]
    [InlineData(true, true, false, false)]
    public void SelectsOptimizedOnlyWhenSupportedAndLoadable(
        bool supported, bool optimizedExists, bool optimizedLoads, bool expectedOptimized)
    {
        string baseline = Path.Combine("application", DspNativeLibrarySelector.BaselineName);
        string optimized = Path.Combine("application", DspNativeLibrarySelector.OptimizedName);
        var attempted = new List<string>();
        var loaded = DspNativeLibrarySelector.SelectWindows([baseline], supported,
            path => path == baseline || (optimizedExists && path == optimized),
            (path, isOptimized) =>
            {
                attempted.Add(path);
                Assert.Equal(path == optimized, isOptimized);
                return isOptimized ? (optimizedLoads ? (nint)2 : nint.Zero) : (nint)1;
            });

        Assert.Equal(expectedOptimized, loaded.IsOptimized);
        Assert.Equal(expectedOptimized ? optimized : baseline, loaded.Path);
        Assert.Equal(expectedOptimized ? (nint)2 : (nint)1, loaded.Handle);
        var expectedAttempts = !supported || !optimizedExists ? new[] { baseline }
            : optimizedLoads ? new[] { optimized } : new[] { optimized, baseline };
        Assert.Equal(expectedAttempts, attempted);
    }

    [Fact]
    public void ApplicationBaselineIsAuthoritativeEvenIfOtherDirectoryHasOptimizedModule()
    {
        string app = Path.Combine("app", DspNativeLibrarySelector.BaselineName);
        string dev = Path.Combine("dev", DspNativeLibrarySelector.BaselineName);
        string devOptimized = Path.Combine("dev", DspNativeLibrarySelector.OptimizedName);
        var selection = DspNativeLibrarySelector.SelectWindows([app, dev], true,
            path => path == app || path == dev || path == devOptimized,
            (path, isOptimized) =>
            {
                Assert.Equal(app, path);
                Assert.False(isOptimized);
                return (nint)1;
            });
        Assert.Equal(app, selection.Path);
    }

    [Fact]
    public void IncompleteOrUnloadableApplicationBundleCannotFallThroughToOtherDirectory()
    {
        string app = Path.Combine("app", DspNativeLibrarySelector.BaselineName);
        string appOptimized = Path.Combine("app", DspNativeLibrarySelector.OptimizedName);
        string dev = Path.Combine("dev", DspNativeLibrarySelector.BaselineName);

        Assert.Throws<DllNotFoundException>(() =>
            DspNativeLibrarySelector.SelectWindows([app, dev], false,
                path => path == appOptimized || path == dev,
                (_, _) => throw new InvalidOperationException("No DLL in an incomplete bundle should be loaded.")));

        Assert.Throws<DllNotFoundException>(() =>
            DspNativeLibrarySelector.SelectWindows([app, dev], false,
                path => path == app || path == dev,
                (path, _) =>
                {
                    Assert.Equal(app, path);
                    return nint.Zero;
                }));
    }

    [Fact]
    public void DevelopmentFallbackIsUsedIfApplicationBundleIsAbsent()
    {
        string app = Path.Combine("app", DspNativeLibrarySelector.BaselineName);
        string dev = Path.Combine("dev", DspNativeLibrarySelector.BaselineName);
        var selection = DspNativeLibrarySelector.SelectWindows([app, dev], false,
            path => path == dev,
            (path, isOptimized) =>
            {
                Assert.Equal(dev, path);
                Assert.False(isOptimized);
                return (nint)1;
            });

        Assert.Equal(dev, selection.Path);
    }

    [Fact]
    public void SelectedModuleIsStableAndActualIsaMatchesTheSelection()
    {
        // No test forces unsupported native instructions: this branch uses the actual runtime.
        var module = DspNativeMethods.LoadedLibrary;
        Assert.NotEqual(nint.Zero, module.Handle);
        string isa = DspNativeMethods.GetSimdIsa();
        Assert.Equal(module, DspNativeMethods.LoadedLibrary);

        // Independent processes can assert the real runtime decision (e.g. DOTNET_EnableFMA=0).
        // This is a test assertion only, not a way to override the production CPU gate.
        string? expectedIsa = Environment.GetEnvironmentVariable("PROVODKA_DSP_TEST_EXPECTED_ISA");
        if (!string.IsNullOrEmpty(expectedIsa))
            Assert.Equal(expectedIsa, isa);

        if (OperatingSystem.IsWindows())
        {
            if (module.IsOptimized)
            {
                Assert.True(DspNativeLibrarySelector.CanUseAvx2);
                Assert.Equal(DspNativeLibrarySelector.OptimizedName, Path.GetFileName(module.Path));
                Assert.Equal("AVX2", isa);
            }
            else
            {
                Assert.Equal(DspNativeLibrarySelector.BaselineName, Path.GetFileName(module.Path));
                Assert.Contains(isa, new[] { "SCALAR", "SSE2" });
            }
        }
        else
        {
            Assert.Contains(isa, new[] { "SCALAR", "SSE2", "AVX2" });
        }
    }
}
