using System.Net.Http.Headers;
using System.Security;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;

namespace ProvodkaNG.Core.Witsml;

/// <summary>
/// Manages the WITSML 1.4.1.1 well project directory hierarchy:
///   Заезд_&lt;Месторождение&gt;_&lt;Куст&gt;_&lt;Скважина&gt;_&lt;Ствол&gt;/
///     well.xml
///     wellbore.xml
///     trajectory_survey.xml
///     log_summary_depth.xml
///     outbox.json
///     Рейс_01/
///       bharun.xml
///       trajectory_run01.xml
///       log_depth_run01.xml
///       log_time_run01.xml
///       message_run01.xml
///       raw/
/// </summary>
public sealed class WitsmlProjectStore
{
    public const string WellFileName = "well.xml";
    public const string WellboreFileName = "wellbore.xml";
    public const string SummaryTrajectoryFileName = "trajectory_survey.xml";
    public const string SummaryDepthLogFileName = "log_summary_depth.xml";
    public const string OutboxFileName = "outbox.json";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    private readonly object _ioLock = new();

    public static string BuildProjectFolderName(string field, string pad, string wellName, string wellboreName)
    {
        return $"Заезд_{Sanitize(field, "Месторождение")}_{Sanitize(pad, "Куст")}_{Sanitize(wellName, "Скважина")}_{Sanitize(wellboreName, "Ствол")}";
    }

    public static string FormatRunFolderName(int runNumber) => $"Рейс_{Math.Max(1, runNumber):D2}";

    public WellProjectWorkspace CreateProject(
        string parentDirectory,
        WellPassport well,
        WellborePassport wellbore,
        BhaRunPassport? initialRun = null,
        bool createNamedSubfolder = true)
    {
        if (string.IsNullOrWhiteSpace(parentDirectory))
            throw new ArgumentException("Parent directory must not be empty.", nameof(parentDirectory));

        well.UidWell = string.IsNullOrWhiteSpace(well.UidWell) ? GenerateUid("well") : well.UidWell;
        well.CreatedUtc = well.CreatedUtc == default ? DateTimeOffset.UtcNow : well.CreatedUtc;
        well.LastModifiedUtc = DateTimeOffset.UtcNow;

        wellbore.UidWell = well.UidWell;
        wellbore.UidWellbore = string.IsNullOrWhiteSpace(wellbore.UidWellbore) ? GenerateUid("wb") : wellbore.UidWellbore;
        wellbore.LastModifiedUtc = DateTimeOffset.UtcNow;

        string rootDir = createNamedSubfolder
            ? Path.Combine(parentDirectory, BuildProjectFolderName(well.Field, well.Pad, well.Name, wellbore.Name))
            : parentDirectory;

        Directory.CreateDirectory(rootDir);

        var workspace = new WellProjectWorkspace
        {
            RootDirectory = rootDir,
            Well = well,
            Wellbore = wellbore,
            ActiveRunNumber = 0
        };

        SavePassports(workspace);

        if (initialRun is not null)
        {
            var run = CreateNextRun(workspace, initialRun);
            workspace.ActiveRunNumber = run.BhaRun.RunNumber;
        }

        RebuildAndSaveSummaries(workspace);
        SaveOutbox(workspace);

        return workspace;
    }

    public WellProjectWorkspace OpenProject(string rootDirectory)
    {
        if (!Directory.Exists(rootDirectory))
            throw new DirectoryNotFoundException($"Project folder not found: {rootDirectory}");

        string wellPath = Path.Combine(rootDirectory, WellFileName);
        string wbPath = Path.Combine(rootDirectory, WellboreFileName);
        if (!File.Exists(wellPath) || !File.Exists(wbPath))
            throw new FileNotFoundException("Selected directory does not contain well.xml and wellbore.xml.");

        var well = WitsmlXmlSerializer.DeserializeWell(XDocument.Load(wellPath));
        var wb = WitsmlXmlSerializer.DeserializeWellbore(XDocument.Load(wbPath));

        var workspace = new WellProjectWorkspace
        {
            RootDirectory = rootDirectory,
            Well = well,
            Wellbore = wb
        };

        var runDirs = Directory.GetDirectories(rootDirectory, "Рейс_*")
            .OrderBy(d => d, StringComparer.OrdinalIgnoreCase);

        foreach (string runDir in runDirs)
        {
            string bhaPath = Path.Combine(runDir, "bharun.xml");
            if (!File.Exists(bhaPath)) continue;

            var bha = WitsmlXmlSerializer.DeserializeBhaRun(XDocument.Load(bhaPath));
            string rawDir = Path.Combine(runDir, "raw");
            Directory.CreateDirectory(rawDir);

            string nn = $"{bha.RunNumber:D2}";
            string trajPath = Path.Combine(runDir, $"trajectory_run{nn}.xml");
            string depthPath = Path.Combine(runDir, $"log_depth_run{nn}.xml");
            string timePath = Path.Combine(runDir, $"log_time_run{nn}.xml");
            string msgPath = Path.Combine(runDir, $"message_run{nn}.xml");

            var run = new RunWorkspace
            {
                RunDirectory = runDir,
                RawDirectory = rawDir,
                BhaRun = bha,
                Stations = File.Exists(trajPath) ? WitsmlXmlSerializer.DeserializeTrajectory(XDocument.Load(trajPath)) : new(),
                DepthLogs = File.Exists(depthPath) ? WitsmlXmlSerializer.DeserializeDepthLog(XDocument.Load(depthPath)) : new(),
                TimeLogs = File.Exists(timePath) ? WitsmlXmlSerializer.DeserializeTimeLog(XDocument.Load(timePath)) : new(),
                Messages = File.Exists(msgPath) ? WitsmlXmlSerializer.DeserializeMessages(XDocument.Load(msgPath)) : new()
            };

            workspace.Runs.Add(run);
        }

        workspace.Runs.Sort((a, b) => a.BhaRun.RunNumber.CompareTo(b.BhaRun.RunNumber));

        workspace.ActiveRunNumber = workspace.Runs.Count > 0
            ? workspace.Runs[^1].BhaRun.RunNumber
            : 0;

        // Load or rebuild summaries
        string sumTrajPath = Path.Combine(rootDirectory, SummaryTrajectoryFileName);
        string sumDepthPath = Path.Combine(rootDirectory, SummaryDepthLogFileName);
        workspace.SummaryTrajectory = File.Exists(sumTrajPath)
            ? WitsmlXmlSerializer.DeserializeTrajectory(XDocument.Load(sumTrajPath))
            : new();
        workspace.SummaryDepthLogs = File.Exists(sumDepthPath)
            ? WitsmlXmlSerializer.DeserializeDepthLog(XDocument.Load(sumDepthPath))
            : new();

        workspace.Outbox = LoadOutbox(rootDirectory);
        return workspace;
    }

    public RunWorkspace CreateNextRun(WellProjectWorkspace workspace, BhaRunPassport? template = null)
    {
        int nextNum = workspace.Runs.Count == 0
            ? (template?.RunNumber > 0 ? template.RunNumber : 1)
            : workspace.Runs.Max(r => r.BhaRun.RunNumber) + 1;

        var prevRun = workspace.Runs.LastOrDefault();
        double defaultStartMd = prevRun is not null
            ? Math.Max(prevRun.BhaRun.EndMdM, prevRun.DepthLogs.Count > 0 ? prevRun.DepthLogs[^1].BitMdM : prevRun.BhaRun.StartMdM)
            : 0.0;

        var bha = new BhaRunPassport
        {
            UidWell = workspace.Well.UidWell,
            UidWellbore = workspace.Wellbore.UidWellbore,
            UidBhaRun = string.IsNullOrWhiteSpace(template?.UidBhaRun) ? GenerateUid($"run{nextNum:D2}") : template.UidBhaRun,
            UidTubular = string.IsNullOrWhiteSpace(template?.UidTubular) ? GenerateUid($"tub{nextNum:D2}") : template.UidTubular,
            RunNumber = nextNum,
            Name = !string.IsNullOrWhiteSpace(template?.Name) ? template.Name : $"Рейс {nextNum:D2}",
            ReasonTrip = template?.ReasonTrip ?? "Бурение",
            BhaDescription = template?.BhaDescription ?? prevRun?.BhaRun.BhaDescription ?? "КНБК ЗТС + НДМ",
            BitDiameterMm = template?.BitDiameterMm > 0 ? template.BitDiameterMm : (prevRun?.BhaRun.BitDiameterMm ?? 215.9),
            StartMdM = template is not null ? Math.Max(0.0, template.StartMdM) : defaultStartMd,
            EndMdM = template is not null ? Math.Max(Math.Max(0.0, template.StartMdM), template.EndMdM) : defaultStartMd,
            StartTimeUtc = template is not null && template.StartTimeUtc != default ? template.StartTimeUtc : DateTimeOffset.UtcNow,
            Offsets = template?.Offsets.Clone() ?? prevRun?.BhaRun.Offsets.Clone() ?? new SensorOffsets()
        };

        string runDir = Path.Combine(workspace.RootDirectory, FormatRunFolderName(nextNum));
        string rawDir = Path.Combine(runDir, "raw");
        Directory.CreateDirectory(runDir);
        Directory.CreateDirectory(rawDir);

        var run = new RunWorkspace
        {
            RunDirectory = runDir,
            RawDirectory = rawDir,
            BhaRun = bha
        };

        workspace.Runs.Add(run);
        workspace.ActiveRunNumber = nextNum;

        SaveRunDocuments(workspace, run, enqueueOutbox: false);
        return run;
    }

    public void SavePassports(WellProjectWorkspace workspace)
    {
        workspace.Well.LastModifiedUtc = DateTimeOffset.UtcNow;
        workspace.Wellbore.UidWell = workspace.Well.UidWell;
        workspace.Wellbore.LastModifiedUtc = DateTimeOffset.UtcNow;

        var wellDoc = WitsmlXmlSerializer.SerializeWell(workspace.Well);
        var wbDoc = WitsmlXmlSerializer.SerializeWellbore(workspace.Wellbore, workspace.Well.Name);

        WriteXmlAtomic(Path.Combine(workspace.RootDirectory, WellFileName), wellDoc);
        WriteXmlAtomic(Path.Combine(workspace.RootDirectory, WellboreFileName), wbDoc);
    }

    public void SaveRunDocuments(WellProjectWorkspace workspace, RunWorkspace run, bool enqueueOutbox = false)
    {
        Directory.CreateDirectory(run.RunDirectory);
        Directory.CreateDirectory(run.RawDirectory);

        run.BhaRun.UidWell = workspace.Well.UidWell;
        run.BhaRun.UidWellbore = workspace.Wellbore.UidWellbore;

        string nn = $"{run.BhaRun.RunNumber:D2}";
        var bhaDoc = WitsmlXmlSerializer.SerializeBhaRun(run.BhaRun, workspace.Well.Name, workspace.Wellbore.Name);
        var trajDoc = WitsmlXmlSerializer.SerializeTrajectory(
            workspace.Well,
            workspace.Wellbore,
            $"traj-{run.BhaRun.UidBhaRun}",
            $"Траектория {run.BhaRun.Name}",
            run.Stations);
        var depthDoc = WitsmlXmlSerializer.SerializeDepthLog(
            workspace.Well,
            workspace.Wellbore,
            $"log-depth-{run.BhaRun.UidBhaRun}",
            $"Каротаж по глубине {run.BhaRun.Name}",
            run.DepthLogs);
        var timeDoc = WitsmlXmlSerializer.SerializeTimeLog(
            workspace.Well,
            workspace.Wellbore,
            $"log-time-{run.BhaRun.UidBhaRun}",
            $"Телеметрия по времени {run.BhaRun.Name}",
            run.TimeLogs);
        var msgDoc = WitsmlXmlSerializer.SerializeMessages(workspace.Well, workspace.Wellbore, run.Messages);

        WriteXmlAtomic(Path.Combine(run.RunDirectory, "bharun.xml"), bhaDoc);
        WriteXmlAtomic(Path.Combine(run.RunDirectory, $"trajectory_run{nn}.xml"), trajDoc);
        WriteXmlAtomic(Path.Combine(run.RunDirectory, $"log_depth_run{nn}.xml"), depthDoc);
        WriteXmlAtomic(Path.Combine(run.RunDirectory, $"log_time_run{nn}.xml"), timeDoc);
        WriteXmlAtomic(Path.Combine(run.RunDirectory, $"message_run{nn}.xml"), msgDoc);

        if (enqueueOutbox && run.Stations.Count > 0)
        {
            EnqueueOutboxItem(
                workspace,
                dedupKey: $"trajectory:{run.BhaRun.UidBhaRun}",
                wmlTypeIn: "trajectory",
                soapMethod: "WMLS_UpdateInStore",
                xmlIn: WitsmlXmlSerializer.ToXmlString(trajDoc));
        }
    }

    public TrajectoryStationRecord AddOrUpdateStation(
        WellProjectWorkspace workspace,
        RunWorkspace run,
        TrajectoryStationRecord station)
    {
        station.RunNumber = run.BhaRun.RunNumber;
        station.UidBhaRun = run.BhaRun.UidBhaRun;

        int existingIdx = run.Stations.FindIndex(s => string.Equals(s.Uid, station.Uid, StringComparison.Ordinal));
        if (existingIdx >= 0)
            run.Stations[existingIdx] = station;
        else
            run.Stations.Add(station);

        run.Stations.Sort((a, b) => a.MdM.CompareTo(b.MdM));
        if (station.BitMdM > run.BhaRun.EndMdM)
            run.BhaRun.EndMdM = station.BitMdM;

        string nn = $"{run.BhaRun.RunNumber:D2}";
        var runTrajDoc = WitsmlXmlSerializer.SerializeTrajectory(
            workspace.Well,
            workspace.Wellbore,
            $"traj-{run.BhaRun.UidBhaRun}",
            $"Траектория {run.BhaRun.Name}",
            run.Stations);
        WriteXmlAtomic(Path.Combine(run.RunDirectory, $"trajectory_run{nn}.xml"), runTrajDoc);

        var summaryDoc = RebuildAndSaveSummaryTrajectory(workspace);

        EnqueueOutboxItem(
            workspace,
            dedupKey: $"trajectory:summary:{workspace.Wellbore.UidWellbore}",
            wmlTypeIn: "trajectory",
            soapMethod: "WMLS_UpdateInStore",
            xmlIn: WitsmlXmlSerializer.ToXmlString(summaryDoc));

        SaveOutbox(workspace);
        return station;
    }

    public bool SetStationApproved(WellProjectWorkspace workspace, string stationUid, bool approved)
    {
        foreach (var run in workspace.Runs)
        {
            var st = run.Stations.FirstOrDefault(s => string.Equals(s.Uid, stationUid, StringComparison.Ordinal));
            if (st is null) continue;

            st.IsApproved = approved;
            string nn = $"{run.BhaRun.RunNumber:D2}";
            var runTrajDoc = WitsmlXmlSerializer.SerializeTrajectory(
                workspace.Well,
                workspace.Wellbore,
                $"traj-{run.BhaRun.UidBhaRun}",
                $"Траектория {run.BhaRun.Name}",
                run.Stations);
            WriteXmlAtomic(Path.Combine(run.RunDirectory, $"trajectory_run{nn}.xml"), runTrajDoc);

            var summaryDoc = RebuildAndSaveSummaryTrajectory(workspace);
            EnqueueOutboxItem(
                workspace,
                dedupKey: $"trajectory:summary:{workspace.Wellbore.UidWellbore}",
                wmlTypeIn: "trajectory",
                soapMethod: "WMLS_UpdateInStore",
                xmlIn: WitsmlXmlSerializer.ToXmlString(summaryDoc));
            SaveOutbox(workspace);
            return true;
        }
        return false;
    }

    public bool DeleteStation(WellProjectWorkspace workspace, string stationUid)
    {
        foreach (var run in workspace.Runs)
        {
            int removed = run.Stations.RemoveAll(s => string.Equals(s.Uid, stationUid, StringComparison.Ordinal));
            if (removed == 0) continue;

            string nn = $"{run.BhaRun.RunNumber:D2}";
            var runTrajDoc = WitsmlXmlSerializer.SerializeTrajectory(
                workspace.Well,
                workspace.Wellbore,
                $"traj-{run.BhaRun.UidBhaRun}",
                $"Траектория {run.BhaRun.Name}",
                run.Stations);
            WriteXmlAtomic(Path.Combine(run.RunDirectory, $"trajectory_run{nn}.xml"), runTrajDoc);
            RebuildAndSaveSummaryTrajectory(workspace);
            return true;
        }
        return false;
    }

    public void AppendDepthLog(
        WellProjectWorkspace workspace,
        RunWorkspace run,
        DepthLogRecord record,
        bool flushImmediately = true)
    {
        record.RunNumber = run.BhaRun.RunNumber;
        run.DepthLogs.Add(record);
        if (record.BitMdM > run.BhaRun.EndMdM)
            run.BhaRun.EndMdM = record.BitMdM;

        if (!flushImmediately) return;

        string nn = $"{run.BhaRun.RunNumber:D2}";
        var depthDoc = WitsmlXmlSerializer.SerializeDepthLog(
            workspace.Well,
            workspace.Wellbore,
            $"log-depth-{run.BhaRun.UidBhaRun}",
            $"Каротаж по глубине {run.BhaRun.Name}",
            run.DepthLogs);
        WriteXmlAtomic(Path.Combine(run.RunDirectory, $"log_depth_run{nn}.xml"), depthDoc);

        var summaryDoc = RebuildAndSaveSummaryDepthLog(workspace);
        if (workspace.SummaryDepthLogs.Count > 0)
        {
            EnqueueOutboxItem(
                workspace,
                dedupKey: $"log:depth:{run.BhaRun.UidBhaRun}",
                wmlTypeIn: "log",
                soapMethod: "WMLS_UpdateInStore",
                xmlIn: WitsmlXmlSerializer.ToXmlString(summaryDoc));
            SaveOutbox(workspace);
        }
    }

    public void AppendTimeLog(
        WellProjectWorkspace workspace,
        RunWorkspace run,
        TimeLogRecord record,
        bool flushImmediately = false)
    {
        run.TimeLogs.Add(record);
        if (!flushImmediately) return;

        string nn = $"{run.BhaRun.RunNumber:D2}";
        var timeDoc = WitsmlXmlSerializer.SerializeTimeLog(
            workspace.Well,
            workspace.Wellbore,
            $"log-time-{run.BhaRun.UidBhaRun}",
            $"Телеметрия по времени {run.BhaRun.Name}",
            run.TimeLogs);
        WriteXmlAtomic(Path.Combine(run.RunDirectory, $"log_time_run{nn}.xml"), timeDoc);
    }

    public void AppendMessage(
        WellProjectWorkspace workspace,
        RunWorkspace run,
        RunMessageRecord message,
        bool flushImmediately = true)
    {
        run.Messages.Add(message);
        if (!flushImmediately) return;

        string nn = $"{run.BhaRun.RunNumber:D2}";
        var msgDoc = WitsmlXmlSerializer.SerializeMessages(workspace.Well, workspace.Wellbore, run.Messages);
        WriteXmlAtomic(Path.Combine(run.RunDirectory, $"message_run{nn}.xml"), msgDoc);
    }

    public void RebuildAndSaveSummaries(WellProjectWorkspace workspace)
    {
        RebuildAndSaveSummaryTrajectory(workspace);
        RebuildAndSaveSummaryDepthLog(workspace);
    }

    /// <summary>
    /// Auto-stitches all approved stations across all runs into trajectory_survey.xml,
    /// keeping the latest run's station when two runs overlap at the same MD (within 0.05 m).
    /// </summary>
    public XDocument RebuildAndSaveSummaryTrajectory(WellProjectWorkspace workspace)
    {
        var stitched = new List<TrajectoryStationRecord>();
        var allApproved = workspace.Runs
            .OrderBy(r => r.BhaRun.RunNumber)
            .SelectMany(r => r.Stations.Where(s => s.IsApproved))
            .OrderBy(s => s.MdM)
            .ThenBy(s => s.RunNumber)
            .ThenBy(s => s.TimestampUtc);

        foreach (var st in allApproved)
        {
            if (stitched.Count > 0 && Math.Abs(stitched[^1].MdM - st.MdM) < 0.05)
                stitched[^1] = st; // later run / newer measurement wins on overlap
            else
                stitched.Add(st);
        }

        workspace.SummaryTrajectory = stitched;
        var doc = WitsmlXmlSerializer.SerializeTrajectory(
            workspace.Well,
            workspace.Wellbore,
            $"traj-summary-{workspace.Wellbore.UidWellbore}",
            $"Сводная траектория ({workspace.Wellbore.Name})",
            stitched);

        WriteXmlAtomic(Path.Combine(workspace.RootDirectory, SummaryTrajectoryFileName), doc);
        return doc;
    }

    /// <summary>
    /// Auto-stitches depth logs across all runs into log_summary_depth.xml.
    /// </summary>
    public XDocument RebuildAndSaveSummaryDepthLog(WellProjectWorkspace workspace)
    {
        var stitched = new List<DepthLogRecord>();
        var allRows = workspace.Runs
            .OrderBy(r => r.BhaRun.RunNumber)
            .SelectMany(r => r.DepthLogs)
            .OrderBy(r => r.MdM)
            .ThenBy(r => r.RunNumber)
            .ThenBy(r => r.TimestampUtc);

        foreach (var row in allRows)
        {
            if (stitched.Count > 0 && Math.Abs(stitched[^1].MdM - row.MdM) < 0.01)
                stitched[^1] = row;
            else
                stitched.Add(row);
        }

        workspace.SummaryDepthLogs = stitched;
        var doc = WitsmlXmlSerializer.SerializeDepthLog(
            workspace.Well,
            workspace.Wellbore,
            $"log-summary-depth-{workspace.Wellbore.UidWellbore}",
            $"Сводный каротаж по стволу ({workspace.Wellbore.Name})",
            stitched);

        WriteXmlAtomic(Path.Combine(workspace.RootDirectory, SummaryDepthLogFileName), doc);
        return doc;
    }

    public void EnqueueOutboxItem(
        WellProjectWorkspace workspace,
        string dedupKey,
        string wmlTypeIn,
        string soapMethod,
        string xmlIn)
    {
        if (string.Equals(wmlTypeIn, "log", StringComparison.OrdinalIgnoreCase) && !HasLogDataRows(xmlIn))
            return;

        var existing = workspace.Outbox.FirstOrDefault(i =>
            i.Status != OutboxStatus.Sent &&
            string.Equals(i.DeduplicationKey, dedupKey, StringComparison.Ordinal));

        if (existing is not null)
        {
            existing.XmlIn = xmlIn;
            existing.SoapMethod = soapMethod;
            existing.Status = OutboxStatus.Pending;
            existing.CreatedUtc = DateTimeOffset.UtcNow;
            return;
        }

        workspace.Outbox.Add(new WitsmlOutboxItem
        {
            DeduplicationKey = dedupKey,
            WmlTypeIn = wmlTypeIn,
            SoapMethod = soapMethod,
            XmlIn = xmlIn,
            Status = OutboxStatus.Pending,
            CreatedUtc = DateTimeOffset.UtcNow
        });
    }

    public List<WitsmlOutboxItem> LoadOutbox(string rootDirectory)
    {
        string path = Path.Combine(rootDirectory, OutboxFileName);
        if (!File.Exists(path)) return new();
        try
        {
            string json = File.ReadAllText(path, Encoding.UTF8);
            return JsonSerializer.Deserialize<List<WitsmlOutboxItem>>(json, JsonOptions) ?? new();
        }
        catch
        {
            return new();
        }
    }

    public void SaveOutbox(WellProjectWorkspace workspace)
    {
        string path = Path.Combine(workspace.RootDirectory, OutboxFileName);
        string json = JsonSerializer.Serialize(workspace.Outbox, JsonOptions);
        WriteTextAtomic(path, json);
    }

    private void WriteXmlAtomic(string path, XDocument doc)
    {
        WriteTextAtomic(path, WitsmlXmlSerializer.ToXmlString(doc));
    }

    private void WriteTextAtomic(string path, string content)
    {
        lock (_ioLock)
        {
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            string tmp = path + ".tmp";
            File.WriteAllText(tmp, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(tmp, path, overwrite: true);
        }
    }

    private static string GenerateUid(string prefix) =>
        $"{prefix}-{Guid.NewGuid().ToString("N")[..10]}";

    private static string Sanitize(string? input, string fallback)
    {
        if (string.IsNullOrWhiteSpace(input)) return fallback;
        char[] invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(input.Length);
        foreach (char c in input.Trim())
        {
            if (Array.IndexOf(invalid, c) >= 0 || c == ' ')
                sb.Append('_');
            else
                sb.Append(c);
        }
        string cleaned = sb.ToString().Trim('_');
        return string.IsNullOrEmpty(cleaned) ? fallback : cleaned;
    }

    internal static bool HasLogDataRows(string xmlIn)
    {
        if (string.IsNullOrWhiteSpace(xmlIn)) return false;
        try
        {
            var doc = XDocument.Parse(xmlIn);
            return doc.Descendants().Any(e => e.Name.LocalName == "data" && !string.IsNullOrWhiteSpace(e.Value));
        }
        catch
        {
            return false;
        }
    }
}

/// <summary>
/// Result of a single WITSML Outbox SOAP synchronization sweep.
/// </summary>
public sealed record OutboxSyncSummary(int SentCount, int FailedCount, int RemainingCount, string LastStatusMessage);

/// <summary>
/// WITSML 1.4.1.1 SOAP / HTTPS Outbox client implementing WMLS_AddToStore and WMLS_UpdateInStore.
/// Removes an item from Outbox ONLY when the server returns Result == 1.
/// </summary>
public sealed class WitsmlSoapOutboxClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly bool _ownsClient;

    public WitsmlSoapOutboxClient(HttpMessageHandler? handler = null)
    {
        if (handler is not null)
        {
            _http = new HttpClient(handler, disposeHandler: false);
            _ownsClient = true;
        }
        else
        {
            _http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            _ownsClient = true;
        }
    }

    public async Task<OutboxSyncSummary> FlushOutboxAsync(
        WellProjectWorkspace workspace,
        WitsmlProjectStore store,
        string endpointUrl,
        string? username = null,
        string? password = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(endpointUrl))
            return new OutboxSyncSummary(0, 0, workspace.Outbox.Count, "URL сервера WITSML не задан.");

        int sent = 0;
        int failed = 0;
        string lastMsg = "Очередь пуста.";

        var snapshot = workspace.Outbox.ToList();
        foreach (var item in snapshot)
        {
            ct.ThrowIfCancellationRequested();
            if (string.Equals(item.WmlTypeIn, "log", StringComparison.OrdinalIgnoreCase) &&
                !WitsmlProjectStore.HasLogDataRows(item.XmlIn))
            {
                // Best practice: do not push an empty logData template without <data> rows to a WITSML server.
                continue;
            }

            item.AttemptCount++;
            item.LastAttemptUtc = DateTimeOffset.UtcNow;

            var (ok, resultCode, message) = await SendSoapAsync(endpointUrl, item, username, password, ct);
            if (ok && resultCode == 1)
            {
                workspace.Outbox.Remove(item);
                sent++;
                lastMsg = $"WITSML OK (Result=1): {item.WmlTypeIn}";
            }
            else
            {
                item.Status = OutboxStatus.Failed;
                item.LastError = message;
                failed++;
                lastMsg = $"WITSML ошибка ({resultCode}): {message}";
            }
        }

        store.SaveOutbox(workspace);
        return new OutboxSyncSummary(sent, failed, workspace.Outbox.Count, lastMsg);
    }

    public async Task<(bool Success, int ResultCode, string Message)> SendSoapAsync(
        string endpointUrl,
        WitsmlOutboxItem item,
        string? username = null,
        string? password = null,
        CancellationToken ct = default)
    {
        string method = item.SoapMethod is "WMLS_AddToStore" or "WMLS_UpdateInStore"
            ? item.SoapMethod
            : "WMLS_UpdateInStore";

        string envelope = BuildSoapEnvelope(method, item.WmlTypeIn, item.XmlIn);

        using var req = new HttpRequestMessage(HttpMethod.Post, endpointUrl)
        {
            Content = new StringContent(envelope, Encoding.UTF8, "text/xml")
        };
        req.Headers.Add("SOAPAction", $"\"http://www.witsml.org/action/120/Store.{method}\"");

        if (!string.IsNullOrEmpty(username))
        {
            string creds = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{username}:{password ?? string.Empty}"));
            req.Headers.Authorization = new AuthenticationHeaderValue("Basic", creds);
        }

        try
        {
            using var resp = await _http.SendAsync(req, ct);
            string body = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
                return (false, -(int)resp.StatusCode, $"HTTP {(int)resp.StatusCode}");

            return ParseSoapResponse(body);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (false, -1, ex.Message);
        }
    }

    public static string BuildSoapEnvelope(string method, string wmlTypeIn, string xmlIn)
    {
        string escapedXml = SecurityElement.Escape(xmlIn) ?? string.Empty;
        return $"""
            <?xml version="1.0" encoding="utf-8"?>
            <soap:Envelope xmlns:soap="http://schemas.xmlsoap.org/soap/envelope/"
                           xmlns:wmls="http://www.witsml.org/message/120">
              <soap:Body>
                <wmls:{method}>
                  <WMLtypeIn>{SecurityElement.Escape(wmlTypeIn)}</WMLtypeIn>
                  <XMLin>{escapedXml}</XMLin>
                  <OptionsIn></OptionsIn>
                  <CapabilitiesIn></CapabilitiesIn>
                </wmls:{method}>
              </soap:Body>
            </soap:Envelope>
            """;
    }

    public static (bool Success, int ResultCode, string Message) ParseSoapResponse(string soapXml)
    {
        try
        {
            var doc = XDocument.Parse(soapXml);
            var resultEl = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "Result");
            var msgEl = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "SuppMsgOut");

            if (resultEl is null || !int.TryParse(resultEl.Value.Trim(), out int code))
                return (false, -2, "Ответ SOAP не содержит <Result>.");

            string msg = msgEl?.Value?.Trim() ?? (code == 1 ? "OK" : $"Code {code}");
            return (code == 1, code, msg);
        }
        catch (Exception ex)
        {
            return (false, -3, $"Ошибка разбора SOAP: {ex.Message}");
        }
    }

    public void Dispose()
    {
        if (_ownsClient)
            _http.Dispose();
    }
}
