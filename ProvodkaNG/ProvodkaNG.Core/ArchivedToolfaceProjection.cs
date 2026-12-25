using System.Xml.Linq;
using ProvodkaNG.Core.Models;
using ProvodkaNG.Core.Witsml;

namespace ProvodkaNG.Core;

/// <summary>Presentation only: replay/recovery never rewrites archived instrument values.</summary>
public static class ArchivedToolfaceProjection
{
    public static FrameSnapshot Project(FrameSnapshot frame, double? offsetDeg) => offsetDeg.HasValue
        ? ToolfaceCorrection.Apply(frame, offsetDeg.Value)
        : frame with { OtkGravDeg = double.NaN, OtkMagDeg = double.NaN, OtkStatDeg = double.NaN };

    public static RecoveredFrame Project(RecoveredFrame row, double offsetDeg) => row with
    {
        Frame = Project(row.Frame, offsetDeg),
        Measurements = row.Measurements.Select(m => m.Channel is "OTK" or "AZ_OTK" or "OTK_STATIC"
            ? m with { Value = Correct(m.Value, offsetDeg) } : m).ToArray()
    };

    private static double Correct(double value, double? offsetDeg) => offsetDeg.HasValue
        ? ToolfaceCorrection.Apply(value, offsetDeg.Value) : double.NaN;

    /// <summary>The saved run owns the offset. A detached recording has no known offset;
    /// do not borrow the offset of today's active run or silently label raw angles corrected.</summary>
    public static double? ReadSessionOffset(string sessionDirectory)
    {
        var session = new DirectoryInfo(Path.GetFullPath(sessionDirectory));
        var archiveRoot = session.Parent;
        if (archiveRoot is null || !string.Equals(archiveRoot.Name, "USO32", StringComparison.OrdinalIgnoreCase)
            || archiveRoot.Parent is not { } run) return null;
        string path = Path.Combine(run.FullName, "bharun.xml");
        if (!File.Exists(path)) return null;
        return WitsmlXmlSerializer.DeserializeBhaRun(XDocument.Load(path)).ToolfaceOffsetDeg;
    }
}
