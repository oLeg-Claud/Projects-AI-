using System.Globalization;
using System.Text;
using System.Text.Json;
using ProvodkaNG.Core.Depth;
using ProvodkaNG.Core.Models;
using ProvodkaNG.Core.Native;
using ProvodkaNG.Core.Protocols.Geomash;
using ProvodkaNG.Desktop.Docking;

namespace ProvodkaNG.Desktop.Services;

public sealed record CurrentMeasurementColumn(string Id, string Title, string Group, double Width = 96);

public sealed class CurrentMeasurementRow
{
    private readonly Dictionary<string, string> _values;
    private readonly bool _hasRun;
    internal CurrentMeasurementRow(Dictionary<string, string> values, bool hasRun) { _values = values; _hasRun = hasRun; }
    internal IReadOnlyDictionary<string, string> Values => _values;
    internal bool HasRun => _hasRun;
    public string this[string id] => _values.GetValueOrDefault(id, "—");
    public string Tooltip(string id) => !_hasRun && id.StartsWith("otk", StringComparison.Ordinal)
        ? "Отклонитель не показан: нет активного рейса с подтверждённым сдвигом метки."
        : this[id];
}

/// <summary>
/// Crash-safe JSONL cache for the "Текущие замеры" table (per run or standalone session).
/// Strictly isolated from USO32 archives and WITSML XML files; never holds open file handles.
/// </summary>
internal static class CurrentMeasurementStore
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private sealed record StoredRowDto(bool HasRun, Dictionary<string, string> Values);

    public static string GetRunFilePath(string runDirectory, int runNumber) =>
        Path.Combine(runDirectory, $"current_measurements_run{runNumber:D2}.jsonl");

    public static string? GetSessionFilePath(string? workspaceStatePath)
    {
        if (string.IsNullOrWhiteSpace(workspaceStatePath)) return null;
        string? dir = Path.GetDirectoryName(workspaceStatePath);
        return string.IsNullOrWhiteSpace(dir) ? null : Path.Combine(dir, "current_measurements_session.jsonl");
    }

    public static List<CurrentMeasurementRow> LoadNewestFirst(string? filePath, int maxRows, out int fileLineCount)
    {
        fileLineCount = 0;
        var result = new List<CurrentMeasurementRow>();
        if (string.IsNullOrWhiteSpace(filePath) || maxRows <= 0 || !File.Exists(filePath))
            return result;

        try
        {
            var chronological = new Queue<CurrentMeasurementRow>(Math.Min(maxRows, 1024));
            using (var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var sr = new StreamReader(fs, Utf8NoBom))
            {
                while (sr.ReadLine() is { } line)
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    fileLineCount++;
                    try
                    {
                        var dto = JsonSerializer.Deserialize<StoredRowDto>(line);
                        if (dto?.Values is null) continue;
                        var copy = new Dictionary<string, string>(dto.Values, StringComparer.Ordinal);
                        if (chronological.Count >= maxRows)
                            chronological.Dequeue();
                        chronological.Enqueue(new CurrentMeasurementRow(copy, dto.HasRun));
                    }
                    catch
                    {
                        // Ignore a torn/corrupted line (e.g. abrupt power loss) without losing valid history.
                    }
                }
            }

            result.AddRange(chronological);
            result.Reverse(); // Newest first to match live CurrentMeasurementRows.Insert(0, ...)
            if (fileLineCount > maxRows * 2)
            {
                SaveNewestFirst(filePath, result);
                fileLineCount = result.Count;
            }
        }
        catch
        {
            // Never prevent project open or app startup on cache I/O failure.
        }
        return result;
    }

    public static void Append(string? filePath, CurrentMeasurementRow row)
    {
        if (string.IsNullOrWhiteSpace(filePath) || row is null) return;
        try
        {
            string? dir = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            var dto = new StoredRowDto(row.HasRun, new Dictionary<string, string>(row.Values, StringComparer.Ordinal));
            string line = JsonSerializer.Serialize(dto) + Environment.NewLine;
            using var fs = new FileStream(filePath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            using var sw = new StreamWriter(fs, Utf8NoBom);
            sw.Write(line);
        }
        catch
        {
            // Never disrupt live reception on optional UI table cache failure.
        }
    }

    public static void SaveNewestFirst(string? filePath, IReadOnlyList<CurrentMeasurementRow> rowsNewestFirst)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return;
        try
        {
            string? dir = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            string tmpPath = filePath + ".tmp";
            using (var fs = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.Read))
            using (var sw = new StreamWriter(fs, Utf8NoBom))
            {
                // Persist oldest -> newest so subsequent appends stay chronological.
                for (int i = rowsNewestFirst.Count - 1; i >= 0; i--)
                {
                    var r = rowsNewestFirst[i];
                    var dto = new StoredRowDto(r.HasRun, new Dictionary<string, string>(r.Values, StringComparer.Ordinal));
                    sw.WriteLine(JsonSerializer.Serialize(dto));
                }
            }
            File.Move(tmpPath, filePath, overwrite: true);
        }
        catch
        {
            // Never disrupt live reception on optional UI table cache compaction failure.
        }
    }

    public static void Clear(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return;
        try
        {
            if (File.Exists(filePath))
                File.Delete(filePath);
        }
        catch
        {
        }
    }
}

/// <summary>Operator table columns; IDs are stable settings keys, not localized labels.</summary>
public static class CurrentMeasurementCatalog
{
    private const string Common = "Кадр и глубина";
    private const string Zts = "ЗТС / инклинометрия";
    private const string Service = "Сервисные";
    private const string Ndm = "НДМ";
    private const string Geo = "ГЕОМАШ (сырой протокол)";
    public static IReadOnlyList<CurrentMeasurementColumn> Columns { get; } =
    [
        new("time", "Приём (время ПК)", Common, 144), new("frame", "Кадр №", Common, 72),
        new("format", "Формат", Common, 72), new("projectRun", "Скважина / рейс", Common, 180),
        new("depthSource", "Источник MD", Common, 104), new("depthTime", "MD принято (ПК)", Common, 138),
        new("bitMd", "MD долота, м", Common, 108), new("bottomMd", "MD забоя, м", Common, 108),
        new("ztsMd", "MD ЗТС, м", Common, 100), new("gkMd", "MD ГК, м", Common, 100), new("ndmMd", "MD НДМ, м", Common, 100),
        new("mode", "Режим", Common, 100), new("serviceMode", "Сервис №", Common, 88),
        new("sp", "СП, %", Common, 76), new("polarity", "Полярн. СП", Common, 90),
        new("step", "Шаг Н", Common, 80), new("drift", "Сдвиг СП", Common, 88),
        new("crc", "CRC кадра", Common, 100), new("qual", "QUAL_STAT (бит)", Common, 116),
        new("zu", "ЗУ ЗТС, °", Zts), new("azTrue", "Азимут ист., °", Zts, 112),
        new("azMag", "Азимут маг. кор., °", Zts, 128), new("azRaw", "Азимут маг. исх., °", Zts, 128),
        new("azGrid", "Азимут сеточн., °", Zts, 122), new("azStatus", "Статус азимута", Zts, 118),
        new("azMethod", "Метод корр.", Zts, 100), new("azUncert", "Неопр. аз., °", Zts, 128),
        new("azBranches", "Ветви НУБТ, °", Zts, 176),
        new("otkStat", "ОТК стат. кор., °", Zts, 120), new("otkGrav", "ОТК грав. кор., °", Zts, 120),
        new("otkMag", "ОТК маг. кор., °", Zts, 120), new("gkZts", "ГК ЗТС, мкР/ч", Zts, 112),
        new("gTotal", "G общ., g", Zts), new("gx", "Gx расч., g", Zts), new("gy", "Gy расч., g", Zts), new("gz", "Gz расч., g", Zts),
        new("hTotal", "H общ., нТл", Zts, 104), new("hx", "Hx, нТл", Zts), new("hy", "Hy, нТл", Zts), new("hz", "Hz, нТл", Zts),
        new("dip", "DIP, °", Zts),
        new("rpmGen", "Генератор, об/мин", Service, 140), new("tempZts", "Темп. ЗТС, °C", Service, 108),
        new("voltZts", "U ЗТС, В", Service), new("currentZts", "I перед., А (raw)", Service, 116),
        new("battery", "BAT, %", Service), new("batteryStatus", "BAT статус", Service, 132),
        new("vibr", "Вибрация (код)", Service, 116), new("vibrStatus", "Вибр. статус", Service, 132),
        new("kks", "ККС, мВ", Service), new("serviceRaw", "OBOR (raw)", Service),
        new("zuNdm", "ЗУ НДМ, °", Ndm, 110), new("gkUp", "ГК НДМ вверх, мкР/ч", Ndm, 142),
        new("gkDn", "ГК НДМ вниз, мкР/ч", Ndm, 142), new("rpmNdm", "RPM НДМ, об/мин", Ndm, 138),
        new("tempNdm", "Темп. НДМ, °C", Ndm, 112), new("wob", "Нагрузка, т", Ndm, 102),
        new("torque", "Момент, кН·м", Ndm, 112), new("press", "Давление, МПа", Ndm, 116),
        new("tokNdm", "I НДМ, мА", Ndm, 108), new("peakNdm", "Peak НДМ, мВ", Ndm, 116),
        new("duNdm", "dU НДМ, В", Ndm, 108), new("mahNdm", "НДМ, мА·ч", Ndm, 108),
        new("geoWireFormat", "ГЕОМАШ формат (wire)", Geo, 154), new("geoCounter", "ГЕОМАШ счётчик", Geo, 130), new("geoRole", "ГЕОМАШ роль (бит)", Geo, 144),
        new("geoBlocks", "Блоки 64 bit (HEX)", Geo, 240), new("geoFid", "FID заверш.", Geo, 110),
        new("geoHex", "FID HEX", Geo, 240), new("geoCrc", "FID CRC16", Geo, 140),
        new("geoQuality", "FID качество", Geo, 140), new("geoReliability", "FID дост., %", Geo, 110),
        new("geoChannels", "FID каналы (raw)", Geo, 225), new("geoStatus", "FID статус (raw)", Geo, 134)
    ];

    private static readonly Dictionary<string, CurrentMeasurementColumn> ById =
        Columns.ToDictionary(c => c.Id, StringComparer.Ordinal);
    public static CurrentMeasurementColumn Get(string id) => ById[id];

    public static IReadOnlyList<string> Default(WorkspaceLayoutPreset preset) =>
        preset == WorkspaceLayoutPreset.Geomash
            ? ["time","frame","format","projectRun","bitMd","serviceMode","voltZts","battery","vibr","geoWireFormat","geoCounter","geoFid","geoHex","geoCrc","geoQuality"]
            : ["time","frame","format","projectRun","bitMd","zu","azTrue","otkStat","otkGrav","otkMag","rpmGen","gkZts","tempZts","voltZts","battery","vibr"];
    public static string[] Normalize(IEnumerable<string>? ids, WorkspaceLayoutPreset preset)
    {
        if (ids is null) return Default(preset).ToArray();
        var result = ids.Where(id => id is not null && ById.ContainsKey(id)).Distinct(StringComparer.Ordinal).ToArray();
        return result.Length == 0 ? Default(preset).ToArray() : result;
    }
}

/// <summary>
/// Read-only per-frame UI projection. Never uses the held native fields as fresh
/// observations without the current format's logical-vector masks.
/// </summary>
internal sealed class CurrentMeasurementProjector
{
    private readonly Dictionary<string, string> _lastService = new(StringComparer.Ordinal);
    private DspFrameFormat? _format;
    public void Reset() { _lastService.Clear(); _format = null; }

    private sealed record Slots(int[] Zu, int[] G, int[] Stat, int[] Grav, int[] Mag,
        int[] Hx, int[] Hy, int[] Hz, int[] Qual, int[]? Gk, int[] Vibr, int[] Service);
    private static readonly Dictionary<DspFrameFormat, Slots> ZtsSlots = new()
    {
        [DspFrameFormat.StdGk] = new([5,6,37],[7,16],[10,11],[33,34],[37,38],
            [17,18,21,22],[17,22,27,28],[17,28,31,32],[17],[35,36],[29,33,35],[0,1,3,8,12,14]),
        [DspFrameFormat.GkRetr] = new([6,7,41],[8,18],[11,12],[37,38],[41,42],
            [19,20,23,24],[19,24,30,31],[19,31,34,35],[19],[39,40],[32,37,39],[0,2,4,9,14,16]),
        [DspFrameFormat.Std] = new([3,4,29],[5,12],[8,9],[27,28],[31,32],
            [13,14,17,18],[13,18,21,22],[13,22,25,26],[13],null,[29,30],[0,1,6,10,15,19]),
        [DspFrameFormat.StdRetr] = new([4,5,33],[6,14],[9,10],[31,32],[35,36],
            [15,16,19,20],[15,20,24,25],[15,25,28,29],[15],null,[33,34],[0,2,7,12,17,22]),
        [DspFrameFormat.NdmGkRetr] = new([12,13,100],[14,28],[15,16],[94,95],[100,101],
            [29,30,31,46],[31,32,36,38,46],[40,42,44,45,46],[45],[96,97],[24,26,34],[0,2,4,6,8,10])
    };
    public CurrentMeasurementRow Project(FrameSnapshot f, int threshold, DateTimeOffset receivedUtc,
        SensorDepths depths, string projectRun, bool hasRun, IReadOnlyList<GeomashPacket> packets,
        AzimuthCorrectionResult? azResult = null)
    {
        if (_format != f.FormatId) { Reset(); _format = f.FormatId; }
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        void Str(string id, string? s) { if (!string.IsNullOrEmpty(s)) values[id] = s; }
        void Num(string id, double x, string format = "0.##")
        { if (double.IsFinite(x) && x != -9999.0) values[id] = x.ToString(format, CultureInfo.InvariantCulture); }

        bool Good(params int[] indices) => f.CrcValid != 0 && indices.Length != 0 &&
            indices.All(i => (uint)i < (uint)f.Vectors5Bit.Length &&
                (uint)i < (uint)f.Reliabilities.Length && f.Vectors5Bit[i] <= 31 &&
                f.Reliabilities[i] >= Math.Max(1, threshold));
        bool RawStaticGood(int[] pair) => Good(pair) && (f.Vectors5Bit[pair[0]] * 32 + f.Vectors5Bit[pair[1]]) * .4 <= 360;
        bool RawToolfaceGood(int[] pair) => Good(pair) && ((f.Vectors5Bit[pair[0]] & 7) * 32 + f.Vectors5Bit[pair[1]]) <= 254;
        bool ValidAngle(double x) => double.IsFinite(x) && x >= 0 && x < 360;
        bool Header() => Good(0) && (f.Vectors5Bit[0] & 15) == f.ServiceMode;
        bool isGeo = f.FormatId is DspFrameFormat.Geomash or DspFrameFormat.GeomashRetr
            or DspFrameFormat.Geomash256 or DspFrameFormat.Geomash256Retr;
        bool retr = f.FormatId is DspFrameFormat.GeomashRetr or DspFrameFormat.Geomash256Retr;
        bool isNdm = f.FormatId == DspFrameFormat.NdmGkRetr;

        Str("time", receivedUtc.LocalDateTime.ToString("dd.MM HH:mm:ss", CultureInfo.InvariantCulture));
        Num("frame", f.FrameNumber, "0"); Num("format", (int)f.FormatId, "0"); Str("projectRun", projectRun);
        if (depths.ReceivedUtc is { } depthStamp)
        {
            Str("depthSource", depths.Source.ToString());
            Str("depthTime", depthStamp.LocalDateTime.ToString("dd.MM HH:mm:ss", CultureInfo.InvariantCulture));
            Num("bitMd", depths.BitMdM, "0.00"); Num("bottomMd", depths.BottomHoleMdM, "0.00");
            if (hasRun)
            {
                if (!isGeo) Num("ztsMd", depths.ZtsMdM, "0.00");
                if (f.FormatId is DspFrameFormat.StdGk or DspFrameFormat.GkRetr or DspFrameFormat.NdmGkRetr) Num("gkMd", depths.GkZtsMdM, "0.00");
                if (isNdm) Num("ndmMd", depths.NdmMdM, "0.00");
            }
        }
        if (Header()) { if (!isGeo && ((f.Vectors5Bit[0] >> 4) & 1) == (f.IsStaticMode ? 1 : 0)) Str("mode", f.IsStaticMode ? "Статика" : "Бурение"); Num("serviceMode", f.ServiceMode, "0"); }
        if (f.SyncCorrPct is >= 0 and <= 100) Num("sp", f.SyncCorrPct, "0");
        if (f.PhasePolarity is -1 or 1) Num("polarity", f.PhasePolarity, "0");
        if (f.StepH > 0) Num("step", f.StepH, "0.000");
        Num("drift", f.LastPikDrift, "0");
        if (f.CrcValid == 1) Str("crc", "OK"); else if (f.CrcValid == 0) Str("crc", "Ошибка");

        // A CRC-failed frame still gets a row with header-independent reception/depth
        // details, but no physical observations; do not renew or carry its service cache.
        if (f.CrcValid == 0) return new CurrentMeasurementRow(values, hasRun);

        if (isGeo && Good(1))
        {
            Num("geoWireFormat", f.Vectors5Bit[1], "0");
            if (f.Vectors5Bit[1] != (int)f.FormatId)
            {
                Str("geoWireFormat", $"{f.Vectors5Bit[1]} ≠ {(int)f.FormatId}");
                values.Remove("serviceMode");
                _lastService.Clear();
                return new CurrentMeasurementRow(values, hasRun);
            }
        }
        foreach (var (key, last) in _lastService) Str(key, last + " (посл.)");
        void ServiceNumber(string key, double actual, double expected, string format)
        {
            if (!double.IsFinite(actual) || Math.Abs(actual - expected) > 1e-6) return;
            Num(key, actual, format);
            if (values.TryGetValue(key, out string? text)) _lastService[key] = text;
        }
        void Battery(int raw)
        {
            if (raw != f.BatteryPct) return;
            var bat = BatTelemetry.Battery(raw);
            if (bat.Status != BatStatus.Valid || raw > 100)
            {
                _lastService.Remove("battery"); values.Remove("battery");
                Str("batteryStatus", BatTelemetry.StatusText(bat.Status == BatStatus.Valid ? BatStatus.Missing : bat.Status));
                _lastService["batteryStatus"] = values["batteryStatus"];
                return;
            }
            ServiceNumber("battery", f.BatteryPct, raw, "0");
            Str("batteryStatus", "OK"); _lastService["batteryStatus"] = "OK";
        }
        void Vibr(int expected)
        {
            if (f.VibrZts != expected) return;
            var bat = BatTelemetry.Vibration(expected);
            Str("vibrStatus", BatTelemetry.StatusText(bat.Status));
            if (bat.Status == BatStatus.Valid) Num("vibr", bat.Value, "0");
        }
        void DecodeService(int raw)
        {
            Num("serviceRaw", raw, "0");
            switch (f.ServiceMode)
            {
                case 0 when !isGeo: ServiceNumber("rpmGen", f.RpmZts, raw * 20, "0"); break;
                case 1 when !isGeo: ServiceNumber("tempZts", f.TempZts, unchecked((sbyte)raw), "0"); break;
                case 2: ServiceNumber("voltZts", f.VoltZts, raw / 10.0, "0.0"); break;
                // Mode 4 is documented as transmitter current, 0.1 A, in grand_zap2.c.
                // No field in the current native ABI; clearly label this as a raw decode.
                case 4: Num("currentZts", raw / 10.0, "0.0"); _lastService["currentZts"] = values["currentZts"]; break;
                case 7 when isNdm: ServiceNumber("mahNdm", f.MahNdm, raw / 10.0, "0.0"); break;
                case 8 when retr || isNdm || f.FormatId is DspFrameFormat.GkRetr or DspFrameFormat.StdRetr:
                    ServiceNumber("kks", f.KksSignalMv, raw / 10.0, "0.0"); break;
                case 9: Battery(raw); break;
            }
        }

        if (ZtsSlots.TryGetValue(f.FormatId, out var s))
        {
            bool zu = Good(s.Zu), g = Good(s.G), stat = RawStaticGood(s.Stat);
            bool hx = Good(s.Hx) && Good(s.Zu[^1]), hy = Good(s.Hy) && Good(s.Zu[^1]),
                hz = Good(s.Hz) && Good(s.Zu[^1]);
            if (zu) Num("zu", f.ZuDeg, "0.00");
            if (g) Num("gTotal", f.GTotal, "0.0000");
            if (hx) Num("hx", f.Hx, "0"); if (hy) Num("hy", f.Hy, "0"); if (hz) Num("hz", f.Hz, "0");
            if (hx && hy && hz) Num("hTotal", f.HTotal, "0.0");
            if (zu && stat && g && f.GTotal > .1)
            { Num("gx",f.Gx,"0.0000"); Num("gy",f.Gy,"0.0000"); Num("gz",f.Gz,"0.0000"); }
            if (zu && stat && hx && hy && hz && f.HTotal > 1e-6)
            {
                if (azResult is not null)
                {
                    if (ValidAngle(azResult.RawMagAzDeg)) Num("azRaw", azResult.RawMagAzDeg, "0.0");
                    if (azResult.HasValidCorrection)
                    {
                        if (ValidAngle(azResult.CorrMagAzDeg)) Num("azMag", azResult.CorrMagAzDeg, "0.0");
                        if (ValidAngle(azResult.TrueAzDeg)) Num("azTrue", azResult.TrueAzDeg, "0.0");
                        if (ValidAngle(azResult.GridAzDeg)) Num("azGrid", azResult.GridAzDeg, "0.0");
                    }
                    Str("azStatus", AzimuthCorrectionFormatter.FormatStatus(azResult.Status));
                    Str("azMethod", AzimuthCorrectionFormatter.FormatMethod(azResult.ActiveMethod));
                    if (double.IsFinite(azResult.UncertaintyDeg))
                        Str("azUncert", AzimuthCorrectionFormatter.FormatUncertainty(azResult.UncertaintyDeg, azResult.UncertaintyCalibrated));
                    if (azResult.IsAmbiguous && azResult.HasBothNubtBranches)
                        Str("azBranches", AzimuthCorrectionFormatter.FormatNubtBranches(azResult));
                }
                else
                {
                    if (ValidAngle(f.AzRawDeg)) Num("azRaw", f.AzRawDeg, "0.0");
                    if (ValidAngle(f.AzKorrDeg)) Num("azMag", f.AzKorrDeg, "0.0");
                    if (ValidAngle(f.AzTrueDeg)) Num("azTrue", f.AzTrueDeg, "0.0");
                }
                Num("dip", f.DipCalcDeg, "0.0");
            }
            else if (azResult is not null)
            {
                Str("azStatus", AzimuthCorrectionFormatter.FormatStatus(azResult.Status));
                Str("azMethod", AzimuthCorrectionFormatter.FormatMethod(azResult.ActiveMethod));
            }
            if (hasRun && stat && ValidAngle(f.OtkStatDeg)) Num("otkStat", f.OtkStatDeg, "0.0");
            if (hasRun && RawToolfaceGood(s.Grav) && ValidAngle(f.OtkGravDeg)) Num("otkGrav", f.OtkGravDeg, "0.0");
            if (hasRun && RawToolfaceGood(s.Mag) && ValidAngle(f.OtkMagDeg)) Num("otkMag", f.OtkMagDeg, "0.0");
            if (s.Gk is not null && Good(s.Gk)) Num("gkZts", f.GkZts, "0.0");
            if (Good(s.Qual) && Good(s.Zu[^1]) && f.QualStat == ((f.Vectors5Bit[s.Qual[0]] >> 1) & 1)) Num("qual", f.QualStat, "0");
            if (Good(s.Vibr))
            {
                int rawVibr = f.FormatId is DspFrameFormat.Std or DspFrameFormat.StdRetr
                    ? ((f.Vectors5Bit[s.Vibr[0]] & 1) << 5) | f.Vectors5Bit[s.Vibr[1]]
                    : s.Vibr.Aggregate(0, (v, i) => (v << 2) | ((f.Vectors5Bit[i] >> 3) & 3));
                Vibr(rawVibr);
            }
            if (Header() && Good(s.Service))
            {
                int raw = 0;
                foreach (int i in s.Service.Skip(1)) raw = (raw << 2) | ((f.Vectors5Bit[i] >> 3) & 3);
                DecodeService(raw);
            }
            if (isNdm)
            {
                if (Good(46,47,49,51)) Num("zuNdm", f.ZuNdmDeg, "0.0");
                if (Good(98,99)) Num("gkUp", f.GkUpNdm, "0.0");
                if (Good(102,103)) Num("gkDn", f.GkDnNdm, "0.0");
                if (Good(53,55,57,59)) Num("rpmNdm", f.RpmNdm, "0");
                if (Good(61,62,64)) Num("tokNdm", f.TokNdm, "0");
                if (Good(66,68,70,72,74)) Num("wob", f.WobNdm, "0.0");
                if (Good(75,76,77)) Num("peakNdm", f.PeakNdm, "0.00");
                if (Good(74,79,81,83)) Num("torque", f.TorqueNdm, "0.0");
                if (Good(83,85,87,89)) Num("press", f.PressNdm, "0.00");
                if (Good(89,90,91)) Num("tempNdm", f.TempNdm, "0");
                if (Good(91,92,94,96,98)) Num("duNdm", f.DuNdm, "0.000");
            }
        }
        else if (isGeo)
        {
            int sv = retr ? 17 : 16, vib = retr ? 33 : 31;
            if (Header() && Good(0, sv, sv + 1))
                DecodeService((f.Vectors5Bit[sv] << 5) | f.Vectors5Bit[sv+1]);
            if (Good(vib))
            {
                int qual = (f.Vectors5Bit[vib] >> 3) & 1;
                if (f.QualStat == qual) Num("qual", qual, "0");
                Num("geoRole", (f.Vectors5Bit[vib] >> 4) & 1, "0");
            }
            if (Good(vib,vib+1)) Vibr(((f.Vectors5Bit[vib] & 1) << 5) | f.Vectors5Bit[vib+1]);
            if (Good(2)) Num("geoCounter", f.Vectors5Bit[2], "0");
            int[] starts = retr ? [4,20,36,50] : [3,18,33,46];
            int count = f.FormatId is DspFrameFormat.Geomash256 or DspFrameFormat.Geomash256Retr ? 4 : 2;
            var blocks = new List<string>();
            foreach (int start in starts.Take(count))
            {
                if (!Good(Enumerable.Range(start, 13).ToArray())) { blocks.Add("—"); continue; }
                byte[] raw = new byte[8];
                for (int bit=0;bit<64;bit++)
                    raw[bit/8] |= (byte)(((f.Vectors5Bit[start+bit/5] >> (4-bit%5)) & 1) << (7-bit%8));
                blocks.Add(Convert.ToHexString(raw));
            }
            Str("geoBlocks", string.Join(" / ", blocks));
            if (packets.Count > 0)
            {
                Str("geoFid", string.Join(" / ", packets.Select(p => p.Fid)));
                Str("geoHex", string.Join(" / ", packets.Select(p => p.Hex)));
                Str("geoCrc", string.Join(" / ", packets.Select(p => p.CrcStatus)));
                Str("geoQuality", string.Join(" / ", packets.Select(p => p.SourceError ? "Ошибка источника" : "OK")));
                Str("geoReliability", string.Join(" / ", packets.Select(p => p.MinReliability)));
                bool trusted(GeomashPacket p) => p.MinReliability >= Math.Max(1,threshold) && !p.SourceError && p.CrcValid && p.PaddingValid;
                Str("geoChannels", string.Join(" / ", packets.Select(p => trusted(p) ? string.Join(",",p.ChannelsRaw) : "—")));
                Str("geoStatus", string.Join(" / ", packets.Select(p => trusted(p) ? p.StatusRaw?.ToString() ?? "—" : "—")));
            }
        }

        return new CurrentMeasurementRow(values, hasRun);
    }
}
