using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ProvodkaNG.Core;
using ProvodkaNG.Core.Models;
using ProvodkaNG.Core.Native;
using ProvodkaNG.Core.Witsml;
using ProvodkaNG.Desktop.Services;
using ProvodkaNG.Desktop.ViewModels;
using Xunit;

namespace ProvodkaNG.Tests;

public sealed class GitHubUpdateTests : IDisposable
{
    private readonly string _temp = Directory.CreateTempSubdirectory("ProvodkaUpdates_").FullName;
    private static readonly Version Installed = new(2, 0, 0, 0);
    private static readonly Version Latest = new(2, 0, 1, 0);
    private const string RepoPage = "https://github.com/" + GitHubUpdateChecker.Repository;

    public void Dispose()
    {
        try { Directory.Delete(_temp, recursive: true); } catch { }
    }

    private static JsonObject Release(string tag = "v2.0.1.0", bool checksum = true)
    {
        string filename = $"ProvodkaNG-{tag[1..]}-win-x64-Setup.exe";
        JsonObject Asset(string name) => new()
        {
            ["name"] = name,
            ["state"] = "uploaded",
            ["size"] = 132455,
            ["browser_download_url"] = $"{RepoPage}/releases/download/{tag}/{name}"
        };
        var assets = new JsonArray(Asset(filename));
        if (checksum) assets.Add(Asset(filename + ".sha256"));
        return new JsonObject
        {
            ["draft"] = false,
            ["prerelease"] = false,
            ["tag_name"] = tag,
            ["html_url"] = $"{RepoPage}/releases/tag/{tag}",
            ["assets"] = assets,
            ["body"] = "Untrusted release notes may contain arbitrary text or URLs."
        };
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PublicLatestReadOnly_ExactCombinedInstaller_OptionalChecksum(bool checksum)
    {
        using var handler = new MockHttp(HttpStatusCode.OK, Release(checksum: checksum).ToJsonString());
        using var http = new HttpClient(handler);
        var checker = new GitHubUpdateChecker(http, TimeSpan.FromSeconds(2));
        var result = await checker.CheckAsync(Installed, CancellationToken.None);
        Assert.Equal(ReleaseUpdateStatus.Available, result.Status);
        Assert.Equal(Latest, result.Release!.Version);
        Assert.Equal("ProvodkaNG-2.0.1.0-win-x64-Setup.exe", result.Release.InstallerName);
        Assert.Equal($"{RepoPage}/releases/tag/v2.0.1.0", result.Release.ReleasePage.AbsoluteUri);
        Assert.Equal(checksum, result.Release.HasChecksum);
        Assert.Equal(1, handler.Calls);
    }

    [Theory]
    [InlineData("v2.0.0.0", ReleaseUpdateStatus.NotNewer)]
    [InlineData("v1.99.99.99", ReleaseUpdateStatus.NotNewer)]
    [InlineData("v2.0.0.1", ReleaseUpdateStatus.Available)]
    [InlineData("v2.0.10.0", ReleaseUpdateStatus.Available)]
    [InlineData("2.0.1.0", ReleaseUpdateStatus.InvalidRelease)]
    [InlineData("v2.0.1", ReleaseUpdateStatus.InvalidRelease)]
    [InlineData("v2.0.01.0", ReleaseUpdateStatus.InvalidRelease)]
    [InlineData("v2.0.1.0-beta", ReleaseUpdateStatus.InvalidRelease)]
    [InlineData("v2.0.1.0+build", ReleaseUpdateStatus.InvalidRelease)]
    [InlineData("v2.0.65534.0", ReleaseUpdateStatus.Available)]
    [InlineData("v2.0.65535.0", ReleaseUpdateStatus.InvalidRelease)]
    [InlineData("v2.0.2147483648.0", ReleaseUpdateStatus.InvalidRelease)]
    public async Task VersionComparison_IsFourCanonicalNumericParts(string tag, ReleaseUpdateStatus expected)
    {
        using var handler = new MockHttp(HttpStatusCode.OK, Release(tag).ToJsonString());
        using var http = new HttpClient(handler);
        var checker = new GitHubUpdateChecker(http, TimeSpan.FromSeconds(2));
        var result = await checker.CheckAsync(Installed, CancellationToken.None);
        Assert.Equal(expected, result.Status);
        Assert.Equal(expected == ReleaseUpdateStatus.Available, result.Release is not null);
    }

    [Fact]
    public void DirectOfferHasSameAssemblyVersionComponentBound()
    {
        var max = new Version(2, 0, 65534, 0);
        var invalid = new Version(2, 0, 65535, 0);
        Assert.True(GitHubUpdateChecker.IsValidOffer(new(max, GitHubUpdateChecker.InstallerNameFor(max), false), Installed));
        Assert.False(GitHubUpdateChecker.IsValidOffer(new(invalid, GitHubUpdateChecker.InstallerNameFor(invalid), false), Installed));
    }

    [Theory]
    [InlineData("draft")]
    [InlineData("prerelease")]
    [InlineData("missingStableFlags")]
    [InlineData("host")]
    [InlineData("path")]
    [InlineData("query")]
    [InlineData("wrongAssetHost")]
    [InlineData("wrongAssetPath")]
    [InlineData("wrongAssetName")]
    [InlineData("duplicateAsset")]
    [InlineData("secondInstaller")]
    [InlineData("notUploaded")]
    [InlineData("emptyInstaller")]
    [InlineData("missingInstaller")]
    [InlineData("wrongChecksumHost")]
    public async Task UntrustedOrAmbiguousMetadata_IsNeverOffered(string scenario)
    {
        var release = Release();
        var assets = release["assets"]!.AsArray();
        var installer = assets[0]!.AsObject();
        switch (scenario)
        {
            case "draft": release["draft"] = true; break;
            case "prerelease": release["prerelease"] = true; break;
            case "missingStableFlags": release.Remove("draft"); break;
            case "host": release["html_url"] = "https://github.com.example.invalid/oLeg-Claud/Projects-AI-/releases/tag/v2.0.1.0"; break;
            case "path": release["html_url"] = RepoPage + "/releases/tag/v2.0.1.1"; break;
            case "query": release["html_url"] = RepoPage + "/releases/tag/v2.0.1.0?next=bad"; break;
            case "wrongAssetHost": installer["browser_download_url"] = "https://example.invalid/ProvodkaNG-2.0.1.0-win-x64-Setup.exe"; break;
            case "wrongAssetPath": installer["browser_download_url"] = RepoPage + "/releases/download/v2.0.0.0/ProvodkaNG-2.0.1.0-win-x64-Setup.exe"; break;
            case "wrongAssetName": installer["name"] = "ProvodkaNG-2.0.1.0-AVX2-Setup.exe"; break;
            case "duplicateAsset": assets.Add(installer.DeepClone()); break;
            case "secondInstaller": assets.Add(new JsonObject { ["name"] = "other.exe" }); break;
            case "notUploaded": installer["state"] = "starter"; break;
            case "emptyInstaller": installer["size"] = 0; break;
            case "missingInstaller": assets.RemoveAt(0); break;
            case "wrongChecksumHost": assets[1]!.AsObject()["browser_download_url"] = "https://example.invalid/checksum"; break;
        }

        using var handler = new MockHttp(HttpStatusCode.OK, release.ToJsonString());
        using var http = new HttpClient(handler);
        var checker = new GitHubUpdateChecker(http, TimeSpan.FromSeconds(2));
        var result = await checker.CheckAsync(Installed, CancellationToken.None);
        Assert.Equal(ReleaseUpdateStatus.InvalidRelease, result.Status);
        Assert.Null(result.Release);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, ReleaseUpdateStatus.NoStableRelease)]
    [InlineData(HttpStatusCode.Forbidden, ReleaseUpdateStatus.Unavailable)]
    [InlineData(HttpStatusCode.TooManyRequests, ReleaseUpdateStatus.Unavailable)]
    [InlineData(HttpStatusCode.Redirect, ReleaseUpdateStatus.Unavailable)]
    [InlineData(HttpStatusCode.ServiceUnavailable, ReleaseUpdateStatus.Unavailable)]
    public async Task OfflineOrUnsupportedStatuses_AreNotUpdates(HttpStatusCode code, ReleaseUpdateStatus expected)
    {
        using var handler = new MockHttp(code, Release().ToJsonString());
        using var http = new HttpClient(handler);
        var result = await new GitHubUpdateChecker(http, TimeSpan.FromSeconds(2))
            .CheckAsync(Installed, CancellationToken.None);
        Assert.Equal(expected, result.Status);
        Assert.Null(result.Release);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task BoundedResponseAndTimeout_DoNotOfferOrHang()
    {
        foreach (string content in new[] { "{broken", new string('x', GitHubUpdateChecker.MaxResponseBytes + 1) })
        {
            using var handler = new MockHttp(HttpStatusCode.OK, content);
            using var http = new HttpClient(handler);
            var checker = new GitHubUpdateChecker(http, TimeSpan.FromSeconds(2));
            Assert.Equal(ReleaseUpdateStatus.InvalidRelease, (await checker.CheckAsync(Installed, default)).Status);
        }

        using var delayed = new WaitingHttp();
        using var delayedHttp = new HttpClient(delayed);
        var timeout = new GitHubUpdateChecker(delayedHttp, TimeSpan.FromMilliseconds(100));
        var result = await timeout.CheckAsync(Installed, default).WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(ReleaseUpdateStatus.Unavailable, result.Status);
        Assert.True(delayed.CancellationObserved.Task.IsCompletedSuccessfully);
    }

    private MainWindowViewModel MakeVm(IReleaseUpdateChecker checker, List<Uri> opened, string? stateFile = null, bool supported = true, Version? installed = null)
    {
        return new(engineFactory: _ => new StubEngine(), uiDispatcher: a => a(),
            usoScanner: () => new UsoProbeResult("mock", false, 0, DspStatusCode.PortOpenError),
            autoStart: false, stateFilePath: stateFile ?? Path.Combine(_temp, Guid.NewGuid().ToString("N") + ".json"),
            updateChecker: checker, openUpdateRelease: uri => opened.Add(uri),
            installedVersionForUpdate: installed ?? Installed, supportsWindowsX64Update: supported);
    }

    [Fact]
    public async Task StartupManualMenuAndCopy_NeverOpenWithoutExplicitClick()
    {
        using var handler = new MockHttp(HttpStatusCode.OK, Release().ToJsonString());
        using var http = new HttpClient(handler);
        var opened = new List<Uri>();
        using var vm = MakeVm(new GitHubUpdateChecker(http, TimeSpan.FromSeconds(2)), opened);
        Assert.Equal(0, handler.Calls); // VM construction itself never accesses network
        string initialBanner = vm.StatusBanner;
        await vm.StartStartupUpdateCheckAsync();
        await vm.StartStartupUpdateCheckAsync();
        Assert.Equal(1, handler.Calls);
        Assert.Equal(initialBanner, vm.StatusBanner);
        Assert.True(vm.HasUpdateAvailable);
        Assert.Equal("Обновление 2.0.1.0", vm.UpdateIndicatorText);
        Assert.Empty(opened);

        string? copied = null;
        vm.CopyUpdateReleaseAddressAsync = s => { copied = s; return Task.CompletedTask; };
        await vm.CopyUpdateReleaseLinkCommand.ExecuteAsync(null);
        Assert.Equal($"{RepoPage}/releases/tag/v2.0.1.0", copied);
        Assert.Empty(opened);

        vm.OpenUpdateReleaseCommand.Execute(null);
        Assert.Equal(vm.UpdateReleaseAddress, Assert.Single(opened).AbsoluteUri);
        Assert.Equal(initialBanner, vm.StatusBanner); // telemetry status never reused for update messages

        await vm.CheckForUpdatesCommand.ExecuteAsync(null);
        Assert.Equal(2, handler.Calls);
        Assert.Single(opened); // manual "check" does not open either
    }

    [Fact]
    public async Task StartupOptOut_Persists_ManualCheckStillAvailable()
    {
        string state = Path.Combine(_temp, "workspace.json");
        var opened = new List<Uri>();
        using var handler = new MockHttp(HttpStatusCode.OK, Release().ToJsonString());
        using var http = new HttpClient(handler);
        var checker = new GitHubUpdateChecker(http, TimeSpan.FromSeconds(2));
        using (var vm = MakeVm(checker, opened, state))
        {
            Assert.True(vm.AutoCheckUpdates);
            vm.AutoCheckUpdates = false;
        }
        Assert.False(WorkspaceStateStore.Load(state)!.Settings!.AutoCheckUpdates);
        using var reopened = MakeVm(checker, opened, state);
        Assert.False(reopened.AutoCheckUpdates);
        await reopened.StartStartupUpdateCheckAsync();
        Assert.Equal(0, handler.Calls);
        await reopened.CheckForUpdatesCommand.ExecuteAsync(null);
        Assert.Equal(1, handler.Calls);
        Assert.True(reopened.HasUpdateAvailable);
        Assert.Empty(opened);
    }

    [Fact]
    public async Task ActiveRunOrLiveAcquisitionOrFailedSave_BlocksOpenButPreservesCopy()
    {
        using var handler = new MockHttp(HttpStatusCode.OK, Release().ToJsonString());
        using var http = new HttpClient(handler);
        var opened = new List<Uri>();
        using var vm = MakeVm(new GitHubUpdateChecker(http, TimeSpan.FromSeconds(2)), opened);
        await vm.CheckForUpdatesCommand.ExecuteAsync(null);
        Assert.True(vm.HasUpdateAvailable);
        vm.IsConnected = true;
        vm.OpenUpdateReleaseCommand.Execute(null);
        Assert.Empty(opened);
        vm.IsConnected = false;

        var store = new WitsmlProjectStore();
        string noRunPath = Path.Combine(_temp, "no-run");
        var noRun = store.CreateProject(noRunPath,
            new WellPassport { TimeZone = "+05:00" }, new WellborePassport(), createNamedSubfolder: false);
        var attached = vm.LoadProjectFromDirectory(noRunPath);
        Assert.False(vm.HasActiveRun);
        attached.IsProjectSaveIncomplete = true;
        vm.OpenUpdateReleaseCommand.Execute(null);
        Assert.Empty(opened);
        attached.IsProjectSaveIncomplete = false;
        vm.WellName += " unsaved";
        Assert.True(vm.HasUnsavedProjectChanges);
        vm.OpenUpdateReleaseCommand.Execute(null);
        Assert.Empty(opened);

        string runPath = Path.Combine(_temp, "active-run");
        var realRun = store.CreateProject(runPath,
            new WellPassport { TimeZone = "+05:00" }, new WellborePassport(),
            new BhaRunPassport { ToolfaceOffsetDeg = -7.5 }, createNamedSubfolder: false);
        vm.LoadProjectFromDirectory(runPath);
        Assert.True(vm.HasActiveRun);
        var priorBanner = vm.StatusBanner;
        vm.OpenUpdateReleaseCommand.Execute(null);
        Assert.Empty(opened);
        Assert.Contains("отложен", vm.UpdateStatusText);
        Assert.True(vm.HasUpdateAvailable);
        string? copied = null;
        vm.CopyUpdateReleaseAddressAsync = address => { copied = address; return Task.CompletedTask; };
        await vm.CopyUpdateReleaseLinkCommand.ExecuteAsync(null);
        Assert.Equal($"{RepoPage}/releases/tag/v2.0.1.0", copied);
        Assert.Equal(priorBanner, vm.StatusBanner);
        Assert.Equal(-7.5, store.OpenProject(runPath).GetActiveRun()!.BhaRun.ToolfaceOffsetDeg);
    }

    [Fact]
    public async Task StartupCheckDoesNotBlock_ConcurrentCheckCoalesces_ShutdownCancels()
    {
        using var handler = new WaitingHttp();
        using var http = new HttpClient(handler);
        var opened = new List<Uri>();
        var vm = MakeVm(new GitHubUpdateChecker(http, TimeSpan.FromSeconds(30)), opened);
        var pending = vm.StartStartupUpdateCheckAsync();
        await handler.Entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(pending.IsCompleted);
        Assert.True(vm.UpdateCheckInProgress);
        await vm.CheckForUpdatesCommand.ExecuteAsync(null);
        Assert.Equal(1, handler.Calls);
        vm.Dispose();
        await pending.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(handler.CancellationObserved.Task.IsCompletedSuccessfully);
        Assert.Empty(opened);
    }

    [Fact]
    public async Task UnsupportedPlatform_NoNetworkAndNoOpening()
    {
        using var handler = new MockHttp(HttpStatusCode.OK, Release().ToJsonString());
        using var http = new HttpClient(handler);
        var opened = new List<Uri>();
        using var vm = MakeVm(new GitHubUpdateChecker(http, TimeSpan.FromSeconds(2)), opened, supported: false);
        await vm.StartStartupUpdateCheckAsync();
        await vm.CheckForUpdatesCommand.ExecuteAsync(null);
        Assert.Equal(0, handler.Calls);
        Assert.False(vm.HasUpdateAvailable);
        vm.OpenUpdateReleaseCommand.Execute(null);
        Assert.Empty(opened);
    }

    [Fact]
    public void InstalledVersion_UsesTheActualFileVersion()
    {
        var version = typeof(MainWindowViewModel).Assembly.GetCustomAttribute<AssemblyFileVersionAttribute>()!.Version;
        Assert.Equal(GitHubUpdateChecker.Normalize(Version.Parse(version)),
            MainWindowViewModel.ResolveInstalledVersion());
    }

    private sealed class MockHttp(HttpStatusCode status, string body) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            Calls++;
            Assert.Equal(HttpMethod.Get, req.Method);
            Assert.Equal(GitHubUpdateChecker.LatestEndpoint, req.RequestUri!.AbsoluteUri);
            Assert.NotEmpty(req.Headers.UserAgent);
            Assert.Equal("application/vnd.github+json", Assert.Single(req.Headers.Accept).MediaType);
            Assert.Null(req.Headers.Authorization);
            Assert.Null(req.Content);
            return Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            });
        }
    }

    private sealed class WaitingHttp : HttpMessageHandler
    {
        public int Calls { get; private set; }
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource CancellationObserved { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            Calls++;
            Entered.TrySetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, ct); }
            catch (OperationCanceledException) { CancellationObserved.TrySetResult(); throw; }
            throw new InvalidOperationException("Unexpected response from mock.");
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
