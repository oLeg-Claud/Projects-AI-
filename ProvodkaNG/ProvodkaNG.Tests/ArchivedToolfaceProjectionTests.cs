using System.Text.Json;
using System.Text.Json.Serialization;
using ProvodkaNG.Core;
using ProvodkaNG.Core.Models;
using ProvodkaNG.Core.Native;
using ProvodkaNG.Core.Witsml;
using Xunit;

namespace ProvodkaNG.Tests;

public sealed class ArchivedToolfaceProjectionTests
{
    [Fact]
    public unsafe void ArchiveProjectionWrapsEachToolfaceAndNeverChangesArchiveOrAzimuth()
    {
        var root = Directory.CreateTempSubdirectory("toolface-archive-");
        try
        {
            var session = Directory.CreateDirectory(Path.Combine(root.FullName, "USO32", "session"));
            string framesFile = Path.Combine(session.FullName, "frames.jsonl");
            var native = new DspFrameDataNative { FormatId = DspFrameFormat.Std, OtkGravDeg = 355,
                OtkMagDeg = 5, OtkStatDeg = 400, AzTrueDeg = 71, AzRawDeg = 70, AzKorrDeg = 72 };
            var frame = FrameSnapshot.FromNative(in native);
            var row = new RecoveredFrame(1, 0, 0, DateTimeOffset.UtcNow, true, frame, [],
            [new("OTK", 1, 355, 90, 0, null, null, null, null, "estimated"),
             new("AZ_OTK", 2, 5, 90, 0, null, null, null, null, "estimated"),
             new("OTK_STATIC", 3, 400, 90, 0, null, null, null, null, "estimated"),
             new("AZ", 4, 71, 90, 0, null, null, null, null, "estimated")]);
            File.WriteAllText(framesFile, JsonSerializer.Serialize(row, new JsonSerializerOptions
            { NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals }) + Environment.NewLine);
            var bytes = File.ReadAllBytes(framesFile);
            WitsmlXmlSerializer.SerializeBhaRun(new BhaRunPassport { ToolfaceOffsetDeg = 15 }, "Well", "Bore")
                .Save(Path.Combine(root.FullName, "bharun.xml"));
            Assert.Equal(15, ArchivedToolfaceProjection.ReadSessionOffset(session.FullName));
            var projected = Assert.Single(TelemetryArchive.ReadForDisplay(root.FullName, 15));
            Assert.Equal(10, projected.Frame.OtkGravDeg);
            Assert.Equal(20, projected.Frame.OtkMagDeg);
            Assert.True(double.IsNaN(projected.Frame.OtkStatDeg));
            Assert.Equal(71, projected.Frame.AzTrueDeg);
            Assert.Equal(10, projected.Measurements[0].Value);
            Assert.Equal(20, projected.Measurements[1].Value);
            Assert.True(double.IsNaN(projected.Measurements[2].Value));
            Assert.Equal(71, projected.Measurements[3].Value);
            Assert.Equal(355, Assert.Single(TelemetryArchive.Read(root.FullName)).Frame.OtkGravDeg);
            Assert.Equal(10, Assert.Single(TelemetryArchive.ReadForDisplay(root.FullName, 15)).Frame.OtkGravDeg);
            Assert.Equal(bytes, File.ReadAllBytes(framesFile));
            var unknown = ArchivedToolfaceProjection.Project(frame, null);
            Assert.True(double.IsNaN(unknown.OtkGravDeg));
            Assert.True(double.IsNaN(unknown.OtkMagDeg));
            Assert.True(double.IsNaN(unknown.OtkStatDeg));
            Assert.Equal(71, unknown.AzTrueDeg);
            Assert.Null(ArchivedToolfaceProjection.ReadSessionOffset(root.FullName));
            // A second run's archive must use its own passport, not the current active run.
            var run2 = Directory.CreateDirectory(Path.Combine(root.FullName, "run2"));
            var session2 = Directory.CreateDirectory(Path.Combine(run2.FullName, "USO32", "session"));
            WitsmlXmlSerializer.SerializeBhaRun(new BhaRunPassport { ToolfaceOffsetDeg = -15 }, "Well", "Bore")
                .Save(Path.Combine(run2.FullName, "bharun.xml"));
            Assert.Equal(-15, ArchivedToolfaceProjection.ReadSessionOffset(session2.FullName));
            Assert.Equal(350, ArchivedToolfaceProjection.Project(frame,
                ArchivedToolfaceProjection.ReadSessionOffset(session2.FullName)).OtkMagDeg);
        }
        finally { root.Delete(true); }
    }
}
