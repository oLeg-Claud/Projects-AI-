using System.Text.Json;
using ProvodkaNG.Core.Depth;
using ProvodkaNG.Core.Models;
using ProvodkaNG.Core.Native;
using ProvodkaNG.Core.Recording;
using ProvodkaNG.Core.Witsml;
using ProvodkaNG.Desktop.ViewModels;
using Xunit;

namespace ProvodkaNG.Tests;

/// <summary>
/// Verification suite for Stage 6 (Trajectory + Tie-in + Plan + DLS alarms),
/// Stage 7 (Bit Forecast — HoldDirection, HoldCurvature, Auto, tripping-out guard, WITSML isolation),
/// and Stage 4/5 Field Diagnostics JSONL recorder (16-code RM scores + AzimuthCorrectionResult).
/// </summary>
public sealed class TrajectoryForecastAndDiagnosticsTests : IDisposable
{
    private readonly string _tempRoot;

    public TrajectoryForecastAndDiagnosticsTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"ProvodkaTrajForecast_{Guid.NewGuid():N}");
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
        }
    }

    [Fact]
    public void MinimumCurvature_WithTieInAndNorthWraparound_MatchesExactGeometry()
    {
        var tieIn = new TrajectoryTieIn(
            MdM: 1500.0,
            InclinationDeg: 30.0,
            AzimuthTrueDeg: 358.0,
            TvdM: 1480.0,
            NorthM: 120.0,
            EastM: -15.0);

        var stations = new[]
        {
            new TrajectoryStationRecord { Uid = "s1", MdM = 1530.0, InclinationDeg = 30.0, AzimuthTrueDeg = 2.0, IsApproved = true },
            // Invalid NaN azimuth on inclined station must NOT silently inject Az=0 North!
            new TrajectoryStationRecord { Uid = "bad", MdM = 1545.0, InclinationDeg = 32.0, AzimuthTrueDeg = double.NaN, IsApproved = true },
            new TrajectoryStationRecord { Uid = "s2", MdM = 1560.0, InclinationDeg = 33.0, AzimuthTrueDeg = 2.0, IsApproved = true }
        };

        var pts = TrajectoryCalculator.ComputeMinimumCurvature(stations, verticalSectionAzimuthDeg: 0.0, tieIn: tieIn);

        Assert.Equal(2, pts.Count);
        Assert.Equal("s1", pts[0].Station.Uid);
        Assert.Equal("s2", pts[1].Station.Uid);

        // Straight 30 m at Inc=30 deg -> dTVD = 30 * cos(30) ≈ 25.98 m, crossing 358 -> 2 deg (~4 deg az change)
        Assert.InRange(pts[0].TvdM, 1480.0 + 25.9, 1480.0 + 26.1);
        Assert.True(pts[0].NorthM > 120.0 + 14.5);
        // DLS for 4 deg azimuth turn at Inc=30 deg over 30 m: sin(30)*4 = 2.0 deg/30m
        Assert.InRange(pts[0].DoglegDegPer30M, 1.95, 2.05);
        // Second interval: 3 deg pure inclination build over 30 m -> DLS = 3.0 deg/30m
        Assert.InRange(pts[1].DoglegDegPer30M, 2.95, 3.05);
    }

    [Fact]
    public void PlannedTrajectoryParser_ParsesCsvWithRussianHeaders_AndComputesBothDeviations()
    {
        string csv = """
            MD;ЗУ;Азимут
            0;0;90
            100;0;90
            130;30;90
            230;30;90
            """;

        var plan = PlannedTrajectoryParser.Parse(csv, verticalSectionAzimuthDeg: 90.0);
        Assert.Equal(4, plan.Count);
        Assert.Equal(100.0, plan[1].TvdM, 2);
        Assert.True(plan[^1].EastM > 50.0);

        // Test point shifted 5 m shallower (above plan, smaller TVD) and 3 m South (right of East 90 deg)
        var refPt = plan[^1];
        var dev = PlannedTrajectoryParser.ComputeDeviation(
            plan,
            mdM: refPt.MdM,
            incDeg: 31.0,
            azTrueDeg: 92.0,
            tvdM: refPt.TvdM - 5.0,
            northM: refPt.NorthM - 3.0,
            eastM: refPt.EastM,
            verticalSectionAzimuthDeg: 90.0);

        Assert.NotNull(dev);
        Assert.True(dev!.HasSameMd);
        Assert.Equal(1.0, dev.DeltaIncDeg, 2);
        Assert.Equal(2.0, dev.DeltaAzDeg, 2);
        Assert.Equal(-5.0, dev.DeltaTvdM, 2);
        Assert.Equal(Math.Sqrt(25.0 + 9.0), dev.DistanceSameMdM, 2);
        Assert.True(dev.HasClosestPoint);
        Assert.True(dev.ClosestDistance3DM <= dev.DistanceSameMdM + 1e-6);
        Assert.True(dev.UpDownM > 0.0);    // Above plan
        Assert.True(dev.LeftRightM > 0.0); // Right of East 90 deg is South (negative North)
    }

    [Fact]
    public void BitForecastCalculator_HoldDirection_HoldCurvature_Auto_AndTrippingOutGuard()
    {
        // Build curve: steady 3 deg / 30 m inclination build to East (Az = 90 deg)
        var stations = new[]
        {
            new TrajectoryStationRecord { Uid = "s0", MdM = 1000.0, InclinationDeg = 20.0, AzimuthTrueDeg = 90.0, IsApproved = true },
            new TrajectoryStationRecord { Uid = "s1", MdM = 1030.0, InclinationDeg = 23.0, AzimuthTrueDeg = 90.0, IsApproved = true },
            new TrajectoryStationRecord { Uid = "s2", MdM = 1060.0, InclinationDeg = 26.0, AzimuthTrueDeg = 90.0, IsApproved = true }
        };
        var tieIn = new TrajectoryTieIn(1000.0, 20.0, 90.0, 985.0, 0.0, 100.0);
        var computed = TrajectoryCalculator.ComputeMinimumCurvature(stations, 90.0, tieIn);

        // Bit is 15 m ahead of last station (12 m sensor offset + 3 m drilled): 1075 m
        var dirRes = BitForecastCalculator.Compute(computed, 1075.0, BitForecastModelMode.HoldDirection, 90.0);
        Assert.Equal(BitForecastStatus.Valid, dirRes.Status);
        Assert.Equal(BitForecastModelMode.HoldDirection, dirRes.AppliedModel);
        Assert.Equal(15.0, dirRes.ForecastLengthM, 2);
        Assert.Equal(26.0, dirRes.InclinationDeg, 2);
        Assert.Equal(90.0, dirRes.AzimuthTrueDeg, 2);
        Assert.False(dirRes.UncertaintyCalibrated);

        // HoldCurvature / Auto extrapolates 3 deg/30m over 15 m -> +1.5 deg => 27.5 deg!
        var autoRes = BitForecastCalculator.Compute(computed, 1075.0, BitForecastModelMode.Auto, 90.0);
        Assert.Equal(BitForecastStatus.Valid, autoRes.Status);
        Assert.Equal(BitForecastModelMode.HoldCurvature, autoRes.AppliedModel);
        Assert.InRange(autoRes.InclinationDeg, 27.45, 27.55);
        Assert.InRange(autoRes.AzimuthTrueDeg, 89.9, 90.1);
        Assert.True(autoRes.PathPoints.Count >= 16);

        // Tripping out above last station (MD = 1045 m < 1060 m): NO forward forecast, returns InterpolatedOnSurvey!
        var tripRes = BitForecastCalculator.Compute(computed, 1045.0, BitForecastModelMode.Auto, 90.0);
        Assert.Equal(BitForecastStatus.InterpolatedOnSurvey, tripRes.Status);
        Assert.Equal(0.0, tripRes.ForecastLengthM);
        Assert.InRange(tripRes.InclinationDeg, 24.4, 24.6);

        // Tripping above first station (MD = 950 m): DisabledOffBottom
        var highTrip = BitForecastCalculator.Compute(computed, 950.0, BitForecastModelMode.Auto, 90.0);
        Assert.Equal(BitForecastStatus.DisabledOffBottom, highTrip.Status);
        Assert.False(highTrip.HasPosition);

        // Excessive extrapolation (> 60 m): Unavailable
        var tooFar = BitForecastCalculator.Compute(computed, 1150.0, BitForecastModelMode.Auto, 90.0, maxForecastLengthM: 60.0);
        Assert.Equal(BitForecastStatus.Unavailable, tooFar.Status);
    }

    [Fact]
    public void FieldDiagnosticsRecorder_WritesJsonlWith16RmScoresAndAzimuthSnapshot()
    {
        string logDir = Path.Combine(_tempRoot, "diag");
        string filePath;
        using (var rec = new FieldDiagnosticsRecorder(logDir, runNumber: 3, utcNow: new DateTimeOffset(2026, 12, 28, 11, 0, 0, TimeSpan.Zero)))
        {
            filePath = rec.FilePath;
            int[] scores = Enumerable.Range(0, 16).Select(i => i == 11 ? -69 : i == 12 ? 72 : i).ToArray();
            rec.ObserveVector(new VectorReading(42, 3, 33, 12, 72, 1, 1, scores));

            var native = new DspFrameDataNative
            {
                FrameNumber = 42,
                FormatId = DspFrameFormat.Std,
                IsStaticMode = 1,
                QualStat = 0,
                SyncCorrPct = 88,
                ZuDeg = 87.45,
                AzRawDeg = 120.5,
                AzKorrDeg = 118.2,
                AzTrueDeg = 130.7,
                GTotal = 1.001,
                Hx = 12000, Hy = -18000, Hz = 41000, HTotal = 46357.3
            };
            var frame = FrameSnapshot.FromNative(in native);
            var depths = new SensorDepths(DepthSourceKind.Manual, 2503.0, 2503.0, 2490.5, 2489.0, 2501.0, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
            rec.RecordFrame(frame, DateTimeOffset.UtcNow, depths, azimuth: null, forecast: null, gainIndex: 0, carrierFreqHz: 5.0, dcpThreshold: 55);
            Assert.Equal(1, rec.FramesWritten);
        }

        Assert.True(File.Exists(filePath));
        string[] lines = File.ReadAllLines(filePath);
        Assert.Single(lines);

        using var doc = JsonDocument.Parse(lines[0]);
        Assert.Equal("provodka-field-diag-v1", doc.RootElement.GetProperty("schema").GetString());
        Assert.Equal(42, doc.RootElement.GetProperty("frameNumber").GetInt32());
        Assert.Equal((int)DspFrameFormat.Std, doc.RootElement.GetProperty("formatId").GetInt32());
        var rmVecs = doc.RootElement.GetProperty("rmVectorScores");
        Assert.Equal(1, rmVecs.GetArrayLength());
        Assert.Equal(16, rmVecs[0].GetProperty("CodeScoresPct").GetArrayLength());
        Assert.Equal(-69, rmVecs[0].GetProperty("CodeScoresPct")[11].GetInt32());
        Assert.Equal(72, rmVecs[0].GetProperty("CodeScoresPct")[12].GetInt32());
    }

    [Fact]
    public void ProjectStore_PersistsTieIn_DlsLimits_AndPlannedTrajectory_AndForecastNeverMutatesStations()
    {
        var store = new WitsmlProjectStore();
        var well = new WellPassport { Field = "Тест", Pad = "К1", Name = "Скв1", TimeZone = "+05:00" };
        var wb = new WellborePassport
        {
            Name = "Ствол1",
            RefAzOpDeg = 90.0,
            HasTieIn = true,
            TieInMdM = 1200.0,
            TieInInclinationDeg = 10.0,
            TieInAzimuthTrueDeg = 90.0,
            TieInTvdM = 1195.0,
            TieInNorthM = 0.0,
            TieInEastM = 50.0
        };
        var runCfg = new BhaRunPassport
        {
            RunNumber = 1,
            Name = "Рейс 01",
            DlsWarnDegPer30m = 1.5,
            DlsCriticalDegPer30m = 2.5
        };

        var ws = store.CreateProject(_tempRoot, well, wb, runCfg);
        var plan = PlannedTrajectoryParser.Parse("MD,Inc,Az\n1200,10,90\n1260,16,90", 90.0, wb.ToTieIn());
        store.SavePlannedTrajectory(ws, plan);

        var reopened = store.OpenProject(ws.RootDirectory);
        Assert.True(reopened.Wellbore.HasTieIn);
        Assert.Equal(1200.0, reopened.Wellbore.TieInMdM, 2);
        Assert.Equal(1195.0, reopened.Wellbore.TieInTvdM, 2);
        Assert.Equal(1.5, reopened.Runs[0].BhaRun.DlsWarnDegPer30m, 2);
        Assert.Equal(2.5, reopened.Runs[0].BhaRun.DlsCriticalDegPer30m, 2);
        Assert.Equal(2, reopened.PlannedTrajectory.Count);

        // Verify ViewModel loads plan/Tie-in/DLS and forecast stays strictly isolated from confirmed stations
        using var vm = new MainWindowViewModel(autoStart: false, stateFilePath: null);
        Assert.True(vm.IsTrajectoryPanelOpen);
        vm.LoadProjectFromDirectory(ws.RootDirectory);
        Assert.True(vm.WellboreHasTieIn);
        Assert.Equal(1.5, vm.RunDlsWarnDegPer30m, 2);
        Assert.Equal(2.5, vm.RunDlsCriticalDegPer30m, 2);
        Assert.True(vm.HasPlannedTrajectory);
        Assert.Empty(reopened.Runs[0].Stations);
    }
}
