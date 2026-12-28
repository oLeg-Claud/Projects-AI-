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
    public const string PlannedTrajectoryFileName = "plan_trajectory.csv";
    public const string SummaryTrajectoryFileName = "trajectory_survey.xml";
    public const string SummaryDepthLogFileName = "log_summary_depth.xml";
    public const string OutboxFileName = "outbox.json";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    private readonly object _dataLock = new();
    private readonly object _fileLock = new();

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
        if (!WitsmlXmlSerializer.IsValidTimeZone(well.TimeZone))
            throw new InvalidOperationException(
                "Не задан или некорректен стандартный часовой пояс скважины (<timeZone>, формат Z или ±HH:MM).");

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

        workspace.Outbox = LoadOutbox(rootDirectory, wb.UidWellbore);
        workspace.PlannedTrajectory = LoadPlannedTrajectory(rootDirectory, wb);
        return workspace;
    }

    public List<PlannedTrajectoryPoint> LoadPlannedTrajectory(string rootDirectory, WellborePassport wb)
    {
        string planPath = Path.Combine(rootDirectory, PlannedTrajectoryFileName);
        if (!File.Exists(planPath))
            return [];
        try
        {
            string text = File.ReadAllText(planPath);
            return PlannedTrajectoryParser.Parse(text, wb.RefAzOpDeg, wb.ToTieIn()).ToList();
        }
        catch
        {
            return [];
        }
    }

    public void SavePlannedTrajectory(WellProjectWorkspace workspace, IReadOnlyList<PlannedTrajectoryPoint> points)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentNullException.ThrowIfNull(points);
        workspace.PlannedTrajectory = points.ToList();
        string planPath = Path.Combine(workspace.RootDirectory, PlannedTrajectoryFileName);
        string tmpPath = planPath + ".tmp";
        File.WriteAllText(tmpPath, PlannedTrajectoryParser.SerializeCsv(points), new System.Text.UTF8Encoding(false));
        File.Move(tmpPath, planPath, overwrite: true);
    }

    public void ClearPlannedTrajectory(WellProjectWorkspace workspace)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        workspace.PlannedTrajectory.Clear();
        string planPath = Path.Combine(workspace.RootDirectory, PlannedTrajectoryFileName);
        if (File.Exists(planPath))
            File.Delete(planPath);
    }

    public RunWorkspace CreateNextRun(WellProjectWorkspace workspace, BhaRunPassport? template = null)
    {
        if (!HasPersistedWellTimeZone(workspace))
            throw new InvalidOperationException("Перед созданием рейса подтвердите и успешно сохраните паспорт скважины (<timeZone>).");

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
            ToolfaceOffsetDeg = template?.ToolfaceOffsetDeg ?? 0.0, // never inherit another run's physical mark
            StartMdM = template is not null ? Math.Max(0.0, template.StartMdM) : defaultStartMd,
            EndMdM = template is not null ? Math.Max(Math.Max(0.0, template.StartMdM), template.EndMdM) : defaultStartMd,
            StartTimeUtc = template is not null && template.StartTimeUtc != default ? template.StartTimeUtc : DateTimeOffset.UtcNow,
            Offsets = template?.Offsets.Clone() ?? prevRun?.BhaRun.Offsets.Clone() ?? new SensorOffsets(),
            DlsWarnDegPer30m = template is not null ? template.DlsWarnDegPer30m : (prevRun?.BhaRun.DlsWarnDegPer30m ?? 2.0),
            DlsCriticalDegPer30m = template is not null ? template.DlsCriticalDegPer30m : (prevRun?.BhaRun.DlsCriticalDegPer30m ?? 3.5)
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

    public void SavePassports(WellProjectWorkspace workspace) =>
        SavePassports(workspace, workspace.Well.Clone(), workspace.Wellbore.Clone());

    /// <summary>
    /// Persist draft passports before publishing them into the active workspace.
    /// The well file is committed last: its timeZone is the authoritative confirmation.
    /// If either write fails the caller keeps the drafts for retry, and no new run or
    /// Outbox dispatch may proceed until a complete successful save.
    /// </summary>
    public void SavePassports(WellProjectWorkspace workspace, WellPassport well, WellborePassport wellbore)
    {
        lock (_fileLock)
        {
            workspace.HasPassportSaveFailure = true;
            if (!WitsmlXmlSerializer.IsValidTimeZone(well.TimeZone))
                throw new InvalidOperationException("Не задан или некорректен стандартный часовой пояс скважины (<timeZone>).");
            well.LastModifiedUtc = DateTimeOffset.UtcNow;
            well.TimeZone = well.TimeZone.Trim();
            wellbore.UidWell = well.UidWell;
            wellbore.LastModifiedUtc = DateTimeOffset.UtcNow;

            var wellDoc = WitsmlXmlSerializer.SerializeWell(well);
            var wbDoc = WitsmlXmlSerializer.SerializeWellbore(wellbore, well.Name);

            WriteXmlAtomicLocked(Path.Combine(workspace.RootDirectory, WellboreFileName), wbDoc);
            WriteXmlAtomicLocked(Path.Combine(workspace.RootDirectory, WellFileName), wellDoc);

            lock (_dataLock)
            {
                workspace.Well = well;
                workspace.Wellbore = wellbore;
                workspace.HasPassportSaveFailure = false;
            }
        }
    }

    /// <summary>
    /// Confirmation requires the active well's valid offset to be present in its saved
    /// passport. A merely edited in-memory model, failed save or missing file cannot
    /// authorize a new run or a WITSML dispatch.
    /// </summary>
    public bool HasPersistedWellTimeZone(WellProjectWorkspace workspace)
    {
        lock (_fileLock)
        {
            if (workspace.HasPassportSaveFailure || workspace.IsProjectSaveIncomplete ||
                !workspace.Well.IsTimeZoneConfirmed)
                return false;

            try
            {
                var saved = WitsmlXmlSerializer.DeserializeWell(
                    XDocument.Load(Path.Combine(workspace.RootDirectory, WellFileName)));
                return saved.IsTimeZoneConfirmed &&
                       string.Equals(saved.UidWell, workspace.Well.UidWell, StringComparison.Ordinal) &&
                       string.Equals(saved.TimeZone, workspace.Well.TimeZone.Trim(), StringComparison.Ordinal);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Xml.XmlException or InvalidOperationException)
            {
                return false;
            }
        }
    }

    public void SaveRunDocuments(WellProjectWorkspace workspace, RunWorkspace run, bool enqueueOutbox = false)
    {
        lock (_fileLock)
        {
            Directory.CreateDirectory(run.RunDirectory);
            Directory.CreateDirectory(run.RawDirectory);

            List<TrajectoryStationRecord> stationsSnapshot;
            List<DepthLogRecord> depthSnapshot;
            List<TimeLogRecord> timeSnapshot;
            List<RunMessageRecord> messagesSnapshot;
            lock (_dataLock)
            {
                run.BhaRun.UidWell = workspace.Well.UidWell;
                run.BhaRun.UidWellbore = workspace.Wellbore.UidWellbore;
                stationsSnapshot = run.Stations.ToList();
                depthSnapshot = run.DepthLogs.ToList();
                timeSnapshot = run.TimeLogs.ToList();
                messagesSnapshot = run.Messages.ToList();
            }

            string nn = $"{run.BhaRun.RunNumber:D2}";
            var bhaDoc = WitsmlXmlSerializer.SerializeBhaRun(run.BhaRun, workspace.Well.Name, workspace.Wellbore.Name);
            var trajDoc = WitsmlXmlSerializer.SerializeTrajectory(
                workspace.Well,
                workspace.Wellbore,
                $"traj-{run.BhaRun.UidBhaRun}",
                $"Траектория {run.BhaRun.Name}",
                stationsSnapshot);
            var depthDoc = WitsmlXmlSerializer.SerializeDepthLog(
                workspace.Well,
                workspace.Wellbore,
                $"log-depth-{run.BhaRun.UidBhaRun}",
                $"Каротаж по глубине {run.BhaRun.Name}",
                depthSnapshot);
            var timeDoc = WitsmlXmlSerializer.SerializeTimeLog(
                workspace.Well,
                workspace.Wellbore,
                $"log-time-{run.BhaRun.UidBhaRun}",
                $"Телеметрия по времени {run.BhaRun.Name}",
                timeSnapshot);

            WriteXmlAtomicLocked(Path.Combine(run.RunDirectory, "bharun.xml"), bhaDoc);
            WriteXmlAtomicLocked(Path.Combine(run.RunDirectory, $"trajectory_run{nn}.xml"), trajDoc);
            WriteXmlAtomicLocked(Path.Combine(run.RunDirectory, $"log_depth_run{nn}.xml"), depthDoc);
            WriteXmlAtomicLocked(Path.Combine(run.RunDirectory, $"log_time_run{nn}.xml"), timeDoc);
            WriteMessagesIfAnyLocked(workspace, run, messagesSnapshot);

            if (enqueueOutbox && stationsSnapshot.Count > 0)
            {
                EnqueueOutboxItem(
                    workspace,
                    dedupKey: $"trajectory:{run.BhaRun.UidBhaRun}",
                    wmlTypeIn: "trajectory",
                    soapMethod: "WMLS_UpdateInStore",
                    xmlIn: WitsmlXmlSerializer.ToXmlString(trajDoc));
            }
        }
    }

    public TrajectoryStationRecord AddOrUpdateStation(
        WellProjectWorkspace workspace,
        RunWorkspace run,
        TrajectoryStationRecord station)
    {
        HashSet<string> previousApprovedUids;
        List<TrajectoryStationRecord> runStationsSnapshot;
        lock (_dataLock)
        {
            previousApprovedUids = CaptureSummaryStationUidsLocked(workspace);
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

            runStationsSnapshot = run.Stations.ToList();
        }

        string nn = $"{run.BhaRun.RunNumber:D2}";
        var runTrajDoc = WitsmlXmlSerializer.SerializeTrajectory(
            workspace.Well,
            workspace.Wellbore,
            $"traj-{run.BhaRun.UidBhaRun}",
            $"Траектория {run.BhaRun.Name}",
            runStationsSnapshot);
        WriteXmlAtomic(Path.Combine(run.RunDirectory, $"trajectory_run{nn}.xml"), runTrajDoc);

        var summaryDoc = RebuildAndSaveSummaryTrajectory(workspace);
        SyncSummaryTrajectoryToOutbox(workspace, previousApprovedUids, summaryDoc);
        SaveOutbox(workspace);
        return station;
    }

    public bool SetStationApproved(WellProjectWorkspace workspace, string stationUid, bool approved)
    {
        HashSet<string> previousApprovedUids;
        RunWorkspace? matchedRun = null;
        List<TrajectoryStationRecord>? runStationsSnapshot = null;

        lock (_dataLock)
        {
            previousApprovedUids = CaptureSummaryStationUidsLocked(workspace);
            foreach (var run in workspace.Runs)
            {
                var st = run.Stations.FirstOrDefault(s => string.Equals(s.Uid, stationUid, StringComparison.Ordinal));
                if (st is null) continue;

                st.IsApproved = approved;
                matchedRun = run;
                runStationsSnapshot = run.Stations.ToList();
                break;
            }
        }

        if (matchedRun is null || runStationsSnapshot is null)
            return false;

        string nn = $"{matchedRun.BhaRun.RunNumber:D2}";
        var runTrajDoc = WitsmlXmlSerializer.SerializeTrajectory(
            workspace.Well,
            workspace.Wellbore,
            $"traj-{matchedRun.BhaRun.UidBhaRun}",
            $"Траектория {matchedRun.BhaRun.Name}",
            runStationsSnapshot);
        WriteXmlAtomic(Path.Combine(matchedRun.RunDirectory, $"trajectory_run{nn}.xml"), runTrajDoc);

        var summaryDoc = RebuildAndSaveSummaryTrajectory(workspace);
        SyncSummaryTrajectoryToOutbox(workspace, previousApprovedUids, summaryDoc);
        SaveOutbox(workspace);
        return true;
    }

    public bool DeleteStation(WellProjectWorkspace workspace, string stationUid)
    {
        HashSet<string> previousApprovedUids;
        RunWorkspace? matchedRun = null;
        List<TrajectoryStationRecord>? runStationsSnapshot = null;

        lock (_dataLock)
        {
            previousApprovedUids = CaptureSummaryStationUidsLocked(workspace);
            foreach (var run in workspace.Runs)
            {
                var target = run.Stations.FirstOrDefault(s => string.Equals(s.Uid, stationUid, StringComparison.Ordinal));
                if (target is null) continue;

                run.Stations.RemoveAll(s => string.Equals(s.Uid, stationUid, StringComparison.Ordinal));
                matchedRun = run;
                runStationsSnapshot = run.Stations.ToList();
                break;
            }
        }

        if (matchedRun is null || runStationsSnapshot is null)
            return false;

        string nn = $"{matchedRun.BhaRun.RunNumber:D2}";
        var runTrajDoc = WitsmlXmlSerializer.SerializeTrajectory(
            workspace.Well,
            workspace.Wellbore,
            $"traj-{matchedRun.BhaRun.UidBhaRun}",
            $"Траектория {matchedRun.BhaRun.Name}",
            runStationsSnapshot);
        WriteXmlAtomic(Path.Combine(matchedRun.RunDirectory, $"trajectory_run{nn}.xml"), runTrajDoc);

        var summaryDoc = RebuildAndSaveSummaryTrajectory(workspace);
        SyncSummaryTrajectoryToOutbox(workspace, previousApprovedUids, summaryDoc);
        SaveOutbox(workspace);
        return true;
    }

    private HashSet<string> CaptureSummaryStationUidsLocked(WellProjectWorkspace workspace)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (var st in workspace.SummaryTrajectory)
        {
            if (!string.IsNullOrEmpty(st.Uid))
                set.Add(st.Uid);
        }
        return set;
    }

    private void SyncSummaryTrajectoryToOutbox(
        WellProjectWorkspace workspace,
        HashSet<string> previousApprovedUids,
        XDocument newSummaryDoc)
    {
        List<string> removedUids;
        HashSet<string> currentUids;
        string summaryXml = WitsmlXmlSerializer.ToXmlString(newSummaryDoc);
        string wbUid = workspace.Wellbore.UidWellbore;
        string summaryKey = $"trajectory:summary:{wbUid}";

        lock (_dataLock)
        {
            currentUids = CaptureSummaryStationUidsLocked(workspace);
            removedUids = previousApprovedUids.Where(uid => !currentUids.Contains(uid)).ToList();

            // Cancel any pending delete for a station that has been restored/re-approved before flush
            if (currentUids.Count > 0)
            {
                workspace.Outbox.RemoveAll(i =>
                    i.Status != OutboxStatus.Sent &&
                    string.Equals(i.SoapMethod, "WMLS_DeleteFromStore", StringComparison.Ordinal) &&
                    currentUids.Any(uid => string.Equals(
                        i.DeduplicationKey,
                        $"trajectory:delete:{wbUid}:{uid}",
                        StringComparison.Ordinal)));
            }

            foreach (string removedUid in removedUids)
            {
                var deleteQuery = new XDocument(
                    new XDeclaration("1.0", "utf-8", null),
                    new XElement(WitsmlXmlSerializer.Ns + "trajectorys",
                        new XAttribute("version", WitsmlXmlSerializer.WitsmlVersion),
                        new XElement(WitsmlXmlSerializer.Ns + "trajectory",
                            new XAttribute("uidWell", workspace.Well.UidWell),
                            new XAttribute("uidWellbore", wbUid),
                            new XAttribute("uid", $"traj-summary-{wbUid}"),
                            new XElement(WitsmlXmlSerializer.Ns + "trajectoryStation",
                                new XAttribute("uid", removedUid)))));

                EnqueueOutboxItemLocked(
                    workspace,
                    dedupKey: $"trajectory:delete:{wbUid}:{removedUid}",
                    wmlTypeIn: "trajectory",
                    soapMethod: "WMLS_DeleteFromStore",
                    xmlIn: WitsmlXmlSerializer.ToXmlString(deleteQuery));
            }

            if (currentUids.Count > 0)
            {
                // Always enqueue recalculated summary AFTER any deletions so downstream TVD/NS/EW/DLS
                // and any newly exposed overlapped stations are updated consistently on the server.
                EnqueueOutboxItemLocked(
                    workspace,
                    dedupKey: summaryKey,
                    wmlTypeIn: "trajectory",
                    soapMethod: "WMLS_UpdateInStore",
                    xmlIn: summaryXml);
            }
            else if (removedUids.Count > 0)
            {
                // Last approved station was removed; drop any stale pending summary update.
                workspace.Outbox.RemoveAll(i =>
                    i.Status != OutboxStatus.Sent &&
                    string.Equals(i.DeduplicationKey, summaryKey, StringComparison.Ordinal));
            }
        }
    }

    public void AppendDepthLog(
        WellProjectWorkspace workspace,
        RunWorkspace run,
        DepthLogRecord record,
        bool flushImmediately = true)
    {
        lock (_dataLock)
        {
            record.RunNumber = run.BhaRun.RunNumber;
            run.DepthLogs.Add(record);
            if (record.BitMdM > run.BhaRun.EndMdM)
                run.BhaRun.EndMdM = record.BitMdM;
        }

        if (flushImmediately)
            FlushDepthLog(workspace, run);
    }

    public void FlushDepthLog(WellProjectWorkspace workspace, RunWorkspace run)
    {
        lock (_fileLock)
        {
            List<DepthLogRecord> runDepthSnapshot;
            lock (_dataLock)
            {
                runDepthSnapshot = run.DepthLogs.ToList();
            }

            string nn = $"{run.BhaRun.RunNumber:D2}";
            var depthDoc = WitsmlXmlSerializer.SerializeDepthLog(
                workspace.Well,
                workspace.Wellbore,
                $"log-depth-{run.BhaRun.UidBhaRun}",
                $"Каротаж по глубине {run.BhaRun.Name}",
                runDepthSnapshot);
            WriteXmlAtomicLocked(Path.Combine(run.RunDirectory, $"log_depth_run{nn}.xml"), depthDoc);

            var summaryDoc = RebuildAndSaveSummaryDepthLogLocked(workspace, out int summaryCount);
            if (summaryCount > 0)
            {
                EnqueueOutboxItem(
                    workspace,
                    dedupKey: $"log:depth:summary:{workspace.Wellbore.UidWellbore}",
                    wmlTypeIn: "log",
                    soapMethod: "WMLS_UpdateInStore",
                    xmlIn: WitsmlXmlSerializer.ToXmlString(summaryDoc));
                SaveOutboxLocked(workspace);
            }
        }
    }

    public void AppendTimeLog(
        WellProjectWorkspace workspace,
        RunWorkspace run,
        TimeLogRecord record,
        bool flushImmediately = false)
    {
        lock (_dataLock)
        {
            run.TimeLogs.Add(record);
        }

        if (flushImmediately)
            FlushTimeLog(workspace, run);
    }

    public void FlushTimeLog(WellProjectWorkspace workspace, RunWorkspace run)
    {
        lock (_fileLock)
        {
            List<TimeLogRecord> snapshot;
            lock (_dataLock)
            {
                snapshot = run.TimeLogs.ToList();
            }

            string nn = $"{run.BhaRun.RunNumber:D2}";
            var timeDoc = WitsmlXmlSerializer.SerializeTimeLog(
                workspace.Well,
                workspace.Wellbore,
                $"log-time-{run.BhaRun.UidBhaRun}",
                $"Телеметрия по времени {run.BhaRun.Name}",
                snapshot);
            WriteXmlAtomicLocked(Path.Combine(run.RunDirectory, $"log_time_run{nn}.xml"), timeDoc);
        }
    }

    public void AppendMessage(
        WellProjectWorkspace workspace,
        RunWorkspace run,
        RunMessageRecord message,
        bool flushImmediately = true)
    {
        lock (_dataLock)
        {
            run.Messages.Add(message);
        }

        if (flushImmediately)
            FlushMessages(workspace, run);
    }

    public void FlushMessages(WellProjectWorkspace workspace, RunWorkspace run)
    {
        lock (_fileLock)
        {
            List<RunMessageRecord> snapshot;
            lock (_dataLock)
            {
                snapshot = run.Messages.ToList();
            }

            WriteMessagesIfAnyLocked(workspace, run, snapshot);
        }
    }

    private void WriteMessagesIfAnyLocked(WellProjectWorkspace workspace, RunWorkspace run,
        IReadOnlyList<RunMessageRecord> messages)
    {
        string path = Path.Combine(run.RunDirectory, $"message_run{run.BhaRun.RunNumber:D2}.xml");
        if (messages.Count > 0)
        {
            WriteXmlAtomicLocked(path, WitsmlXmlSerializer.SerializeMessages(
                workspace.Well, workspace.Wellbore, messages));
            return;
        }

        // Normative/write XSD requires at least one message. No fictitious event on
        // run creation. Only remove the exact empty placeholder emitted by older
        // versions; never delete existing events or unfamiliar document metadata.
        if (!File.Exists(path)) return;
        var doc = XDocument.Load(path, LoadOptions.PreserveWhitespace);
        var root = doc.Root;
        if (root?.Name == WitsmlXmlSerializer.Ns + "messages" &&
            (string?)root.Attribute("version") == WitsmlXmlSerializer.WitsmlVersion &&
            root.Attributes().All(a => a.IsNamespaceDeclaration || a.Name == "version") &&
            root.Nodes().All(n => n is XText t && string.IsNullOrWhiteSpace(t.Value)) &&
            doc.Nodes().All(n => n == root || n is XText t && string.IsNullOrWhiteSpace(t.Value)))
            File.Delete(path);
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
        lock (_fileLock)
        {
            List<TrajectoryStationRecord> stitched;
            lock (_dataLock)
            {
                stitched = new List<TrajectoryStationRecord>();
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
                stitched = stitched.ToList();
            }

            var doc = WitsmlXmlSerializer.SerializeTrajectory(
                workspace.Well,
                workspace.Wellbore,
                $"traj-summary-{workspace.Wellbore.UidWellbore}",
                $"Сводная траектория ({workspace.Wellbore.Name})",
                stitched);

            WriteXmlAtomicLocked(Path.Combine(workspace.RootDirectory, SummaryTrajectoryFileName), doc);
            return doc;
        }
    }

    /// <summary>
    /// Auto-stitches depth logs across all runs into log_summary_depth.xml.
    /// </summary>
    public XDocument RebuildAndSaveSummaryDepthLog(WellProjectWorkspace workspace)
    {
        lock (_fileLock)
        {
            return RebuildAndSaveSummaryDepthLogLocked(workspace, out _);
        }
    }

    private XDocument RebuildAndSaveSummaryDepthLogLocked(WellProjectWorkspace workspace, out int summaryCount)
    {
        List<DepthLogRecord> stitched;
        lock (_dataLock)
        {
            stitched = new List<DepthLogRecord>();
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
            summaryCount = stitched.Count;
            stitched = stitched.ToList();
        }

        var doc = WitsmlXmlSerializer.SerializeDepthLog(
            workspace.Well,
            workspace.Wellbore,
            $"log-summary-depth-{workspace.Wellbore.UidWellbore}",
            $"Сводный каротаж по стволу ({workspace.Wellbore.Name})",
            stitched);

        WriteXmlAtomicLocked(Path.Combine(workspace.RootDirectory, SummaryDepthLogFileName), doc);
        return doc;
    }

    public void EnqueueOutboxItem(
        WellProjectWorkspace workspace,
        string dedupKey,
        string wmlTypeIn,
        string soapMethod,
        string xmlIn)
    {
        lock (_dataLock)
        {
            EnqueueOutboxItemLocked(workspace, dedupKey, wmlTypeIn, soapMethod, xmlIn);
        }
    }

    private static void EnqueueOutboxItemLocked(
        WellProjectWorkspace workspace,
        string dedupKey,
        string wmlTypeIn,
        string soapMethod,
        string xmlIn)
    {
        if (string.Equals(wmlTypeIn, "log", StringComparison.OrdinalIgnoreCase) && !HasLogDataRows(xmlIn))
            return;

        int existingIdx = workspace.Outbox.FindIndex(i =>
            i.Status != OutboxStatus.Sent &&
            string.Equals(i.DeduplicationKey, dedupKey, StringComparison.Ordinal));

        if (existingIdx >= 0)
        {
            var existing = workspace.Outbox[existingIdx];
            // Replace with a fresh immutable-payload version at tail so any in-flight SOAP
            // delivery holding the older snapshot can never delete or overwrite this newer update.
            var replacement = new WitsmlOutboxItem
            {
                Id = existing.Id,
                Version = Math.Max(1, existing.Version) + 1,
                DeduplicationKey = dedupKey,
                WmlTypeIn = wmlTypeIn,
                SoapMethod = soapMethod,
                XmlIn = xmlIn,
                Status = OutboxStatus.Pending,
                LastError = string.Empty,
                CreatedUtc = DateTimeOffset.UtcNow
            };
            workspace.Outbox.RemoveAt(existingIdx);
            workspace.Outbox.Add(replacement);
            return;
        }

        workspace.Outbox.Add(new WitsmlOutboxItem
        {
            Version = 1,
            DeduplicationKey = dedupKey,
            WmlTypeIn = wmlTypeIn,
            SoapMethod = soapMethod,
            XmlIn = xmlIn,
            Status = OutboxStatus.Pending,
            CreatedUtc = DateTimeOffset.UtcNow
        });
    }

    internal readonly record struct OutboxDispatchSnapshot(
        string Id,
        long Version,
        string DeduplicationKey,
        string WmlTypeIn,
        string SoapMethod,
        string XmlIn);

    // Migrate old payloads in place in the queue, not in the well/run documents. Hold the
    // file lock before the data lock (same order as SaveOutbox) and stage cloned items.
    // Publish the changed versions only AFTER atomic persistence succeeds, then snapshot
    // them for sending. The old version's in-flight acknowledgement cannot remove a new one.
    internal List<OutboxDispatchSnapshot> PrepareOutboxForDispatch(
        WellProjectWorkspace workspace, out int blockedCount, out string blockedMessage)
    {
        lock (_fileLock)
        {
            lock (_dataLock)
            {
                blockedCount = 0;
                blockedMessage = string.Empty;
                if (workspace.IsOutboxDetached) return new();

                var prepared = new List<WitsmlOutboxItem>(workspace.Outbox.Count);
                var dispatch = new List<OutboxDispatchSnapshot>(workspace.Outbox.Count);
                bool changed = false;
                foreach (var original in workspace.Outbox)
                {
                    var item = original;
                    bool blocked = false;
                    if (WitsmlOutboxPayloadMigration.AppliesTo(original))
                    {
                        var (xml, error) = WitsmlOutboxPayloadMigration.Migrate(original.XmlIn);
                        if (error is not null || (xml is not null && original.Version == long.MaxValue))
                        {
                            blocked = true;
                            blockedCount++;
                            blockedMessage = $"Миграция WITSML Outbox [{original.DeduplicationKey}]: " +
                                (error ?? "Исчерпан номер версии очереди. Требуется проверка.");
                            // Keep XML and all previous attempt metadata. Increment on first
                            // blocking decision to invalidate any older in-flight attempt.
                            if (original.Status != OutboxStatus.Failed || original.LastError != blockedMessage)
                            {
                                item = original.Clone();
                                if (item.Version != long.MaxValue) item.Version++;
                                item.Status = OutboxStatus.Failed;
                                item.LastError = blockedMessage;
                                changed = true;
                            }
                        }
                        else if (xml is not null)
                        {
                            item = original.Clone();
                            item.Version++;
                            item.XmlIn = xml;
                            // Pending/Failed, IDs, timestamps, order and attempts are retained.
                            changed = true;
                        }
                    }

                    prepared.Add(item);
                    if (!blocked && item.Status != OutboxStatus.Sent)
                        dispatch.Add(new OutboxDispatchSnapshot(item.Id, Math.Max(1, item.Version),
                            item.DeduplicationKey, item.WmlTypeIn, item.SoapMethod, item.XmlIn));
                }

                if (changed)
                {
                    string path = Path.Combine(workspace.RootDirectory, OutboxFileName);
                    string json = JsonSerializer.Serialize(prepared, JsonOptions);
                    WriteTextAtomicLocked(path, json, flushToDisk: true);
                    workspace.Outbox.Clear();
                    workspace.Outbox.AddRange(prepared);
                }
                return dispatch;
            }
        }
    }


    internal bool TryBeginOutboxAttempt(WellProjectWorkspace workspace, OutboxDispatchSnapshot snapshot)
    {
        lock (_dataLock)
        {
            var current = workspace.Outbox.FirstOrDefault(i =>
                string.Equals(i.Id, snapshot.Id, StringComparison.Ordinal));
            if (current is null || current.Status == OutboxStatus.Sent || Math.Max(1, current.Version) != snapshot.Version)
                return false;

            current.AttemptCount++;
            current.LastAttemptUtc = DateTimeOffset.UtcNow;
            return true;
        }
    }

    internal bool CompleteOutboxAttempt(
        WellProjectWorkspace workspace,
        OutboxDispatchSnapshot snapshot,
        bool succeeded,
        string errorMessage)
    {
        lock (_dataLock)
        {
            int idx = workspace.Outbox.FindIndex(i =>
                string.Equals(i.Id, snapshot.Id, StringComparison.Ordinal));
            if (idx < 0)
                return false;

            var current = workspace.Outbox[idx];
            // Only remove or mark Failed if this exact version is still the latest version.
            if (Math.Max(1, current.Version) != snapshot.Version)
                return false;

            if (succeeded)
            {
                workspace.Outbox.RemoveAt(idx);
            }
            else
            {
                current.Status = OutboxStatus.Failed;
                current.LastError = errorMessage;
            }
            return true;
        }
    }

    public int GetOutboxCount(WellProjectWorkspace workspace)
    {
        lock (_dataLock)
            return workspace.Outbox.Count;
    }

    public List<WitsmlOutboxItem> LoadOutbox(string rootDirectory) => LoadOutbox(rootDirectory, wellboreUid: null);

    public List<WitsmlOutboxItem> LoadOutbox(string rootDirectory, string? wellboreUid)
    {
        string path = Path.Combine(rootDirectory, OutboxFileName);
        if (!File.Exists(path)) return new();
        try
        {
            string json = File.ReadAllText(path, Encoding.UTF8);
            var raw = JsonSerializer.Deserialize<List<WitsmlOutboxItem>>(json, JsonOptions)
                ?? throw new JsonException("Ожидается массив элементов очереди.");
            if (raw.Any(i => i is null))
                throw new JsonException("Очередь содержит пустой элемент.");
            return MigrateAndNormalizeOutbox(raw, wellboreUid);
        }
        catch (JsonException ex)
        {
            // Refuse to open an unreadable queue: treating it as empty would overwrite
            // recoverable pending deliveries on the next save.
            throw new InvalidDataException($"Не удалось прочитать WITSML Outbox: {path}", ex);
        }
    }

    private static List<WitsmlOutboxItem> MigrateAndNormalizeOutbox(List<WitsmlOutboxItem> raw, string? wellboreUid)
    {
        var result = new List<WitsmlOutboxItem>(raw.Count);
        foreach (var item in raw)
        {
            if (item is null) continue;
            item.Version = Math.Max(1, item.Version);

            // Migrate legacy per-run depth summary keys ("log:depth:<uidBhaRun>") to wellbore-level key
            if (string.Equals(item.WmlTypeIn, "log", StringComparison.OrdinalIgnoreCase) &&
                item.DeduplicationKey.StartsWith("log:depth:", StringComparison.Ordinal) &&
                !item.DeduplicationKey.StartsWith("log:depth:summary:", StringComparison.Ordinal) &&
                item.XmlIn.Contains("log-summary-depth-", StringComparison.Ordinal))
            {
                string? targetWb = !string.IsNullOrWhiteSpace(wellboreUid)
                    ? wellboreUid
                    : TryExtractWellboreUidFromXml(item.XmlIn);
                if (!string.IsNullOrWhiteSpace(targetWb))
                    item.DeduplicationKey = $"log:depth:summary:{targetWb}";
            }

            if (string.IsNullOrWhiteSpace(item.DeduplicationKey))
            {
                result.Add(item);
                continue;
            }

            int dupIdx = result.FindIndex(x =>
                x.Status != OutboxStatus.Sent &&
                string.Equals(x.DeduplicationKey, item.DeduplicationKey, StringComparison.Ordinal));
            if (dupIdx >= 0)
            {
                // Keep the newer entry when collapsing legacy duplicate keys
                if (item.CreatedUtc >= result[dupIdx].CreatedUtc)
                    result[dupIdx] = item;
            }
            else
            {
                result.Add(item);
            }
        }
        return result;
    }

    private static string? TryExtractWellboreUidFromXml(string xml)
    {
        try
        {
            var doc = XDocument.Parse(xml);
            return doc.Descendants().FirstOrDefault(e => e.Attribute("uidWellbore") is not null)?.Attribute("uidWellbore")?.Value;
        }
        catch
        {
            return null;
        }
    }

    public void DetachWorkspaceOutbox(WellProjectWorkspace workspace)
    {
        lock (_fileLock)
        {
            workspace.IsOutboxDetached = true;
        }
    }

    /// <summary>
    /// Attach the new workspace to the latest same-directory queue and detach the old
    /// one under the same file lock. A failed reload must leave the old instance active.
    /// </summary>
    public void TransferWorkspaceOutbox(WellProjectWorkspace previous, WellProjectWorkspace next)
    {
        if (ReferenceEquals(previous, next)) return;

        lock (_fileLock)
        {
            if (string.Equals(
                    Path.GetFullPath(previous.RootDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                    Path.GetFullPath(next.RootDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                    StringComparison.OrdinalIgnoreCase))
            {
                var latest = LoadOutbox(next.RootDirectory, next.Wellbore.UidWellbore);
                lock (_dataLock)
                {
                    next.Outbox.Clear();
                    next.Outbox.AddRange(latest);
                }
            }

            previous.IsOutboxDetached = true;
        }
    }

    public void ReloadOutbox(WellProjectWorkspace workspace)
    {
        lock (_fileLock)
        {
            var latest = LoadOutbox(workspace.RootDirectory, workspace.Wellbore.UidWellbore);
            lock (_dataLock)
            {
                workspace.Outbox.Clear();
                workspace.Outbox.AddRange(latest);
            }
        }
    }

    public void SaveOutbox(WellProjectWorkspace workspace)
    {
        lock (_fileLock)
        {
            SaveOutboxLocked(workspace);
        }
    }

    private void SaveOutboxLocked(WellProjectWorkspace workspace)
    {
        if (workspace.IsOutboxDetached)
            return;

        List<WitsmlOutboxItem> snapshot;
        lock (_dataLock)
        {
            snapshot = workspace.Outbox.Select(i => i.Clone()).ToList();
        }
        string path = Path.Combine(workspace.RootDirectory, OutboxFileName);
        string json = JsonSerializer.Serialize(snapshot, JsonOptions);
        WriteTextAtomicLocked(path, json);
    }

    private void WriteXmlAtomic(string path, XDocument doc)
    {
        WriteTextAtomic(path, WitsmlXmlSerializer.ToXmlString(doc));
    }

    private void WriteXmlAtomicLocked(string path, XDocument doc)
    {
        WriteTextAtomicLocked(path, WitsmlXmlSerializer.ToXmlString(doc));
    }

    private void WriteTextAtomic(string path, string content)
    {
        lock (_fileLock)
        {
            WriteTextAtomicLocked(path, content);
        }
    }

    private static void WriteTextAtomicLocked(string path, string content, bool flushToDisk = false)
    {
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        string tmp = path + ".tmp";
        if (flushToDisk)
        {
            using var stream = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None);
            using (var writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true))
            {
                writer.Write(content);
            }
            stream.Flush(flushToDisk: true);
        }
        else
            File.WriteAllText(tmp, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        File.Move(tmp, path, overwrite: true);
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
    private readonly SemaphoreSlim _flushGate = new(1, 1);
    private readonly object _disposeLock = new();
    private int _activeFlushes;
    private bool _disposed;
    private bool _gateDisposed;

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

    private bool TryEnterFlush()
    {
        lock (_disposeLock)
        {
            if (_disposed) return false;
            _activeFlushes++;
            return true;
        }
    }

    private void ExitFlush()
    {
        bool disposeGate;
        lock (_disposeLock)
        {
            _activeFlushes--;
            disposeGate = _disposed && _activeFlushes == 0 && !_gateDisposed;
            if (disposeGate) _gateDisposed = true;
        }
        if (disposeGate)
            _flushGate.Dispose();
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
            return new OutboxSyncSummary(0, 0, store.GetOutboxCount(workspace), "URL сервера WITSML не задан.");

        const string unconfirmed = "Отправка заблокирована: не подтверждён или не сохранён паспорт скважины (<timeZone>).";
        if (!store.HasPersistedWellTimeZone(workspace))
            return new OutboxSyncSummary(0, 0, store.GetOutboxCount(workspace), unconfirmed);

        if (!TryEnterFlush())
            return new OutboxSyncSummary(0, 0, store.GetOutboxCount(workspace), "Клиент WITSML закрыт.");

        try
        {
            await _flushGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (_disposed || workspace.IsOutboxDetached)
                    return new OutboxSyncSummary(0, 0, store.GetOutboxCount(workspace), "Заезд закрыт — отправка Outbox прервана.");
                if (!store.HasPersistedWellTimeZone(workspace))
                    return new OutboxSyncSummary(0, 0, store.GetOutboxCount(workspace), unconfirmed);

                int sent = 0;
                int failed = 0;
                string lastMsg = "Очередь пуста.";

                List<WitsmlProjectStore.OutboxDispatchSnapshot> snapshot;
                string migrationError;
                try
                {
                    snapshot = store.PrepareOutboxForDispatch(workspace, out failed, out migrationError);
                    if (failed > 0) lastMsg = migrationError;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // No request can leave until the migrated queue is durably saved.
                    return new OutboxSyncSummary(0, 0, store.GetOutboxCount(workspace),
                        $"Не сохранена миграция WITSML Outbox: {ex.Message}");
                }
                try
                {
                    foreach (var entry in snapshot)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (_disposed || workspace.IsOutboxDetached)
                            break;
                        if (!store.HasPersistedWellTimeZone(workspace))
                        {
                            lastMsg = unconfirmed;
                            break;
                        }

                        if (string.Equals(entry.WmlTypeIn, "log", StringComparison.OrdinalIgnoreCase) &&
                            !WitsmlProjectStore.HasLogDataRows(entry.XmlIn))
                        {
                            // Best practice: do not push an empty logData template without <data> rows to a WITSML server.
                            continue;
                        }

                        if (!store.TryBeginOutboxAttempt(workspace, entry))
                            continue;

                        var (ok, resultCode, message) = await SendSoapPayloadAsync(
                            endpointUrl,
                            entry.SoapMethod,
                            entry.WmlTypeIn,
                            entry.XmlIn,
                            username,
                            password,
                            ct).ConfigureAwait(false);

                        if (ok && resultCode == 1)
                        {
                            store.CompleteOutboxAttempt(workspace, entry, succeeded: true, errorMessage: string.Empty);
                            sent++;
                            lastMsg = $"WITSML OK (Result=1): {entry.WmlTypeIn}";
                        }
                        else
                        {
                            store.CompleteOutboxAttempt(workspace, entry, succeeded: false, errorMessage: message);
                            failed++;
                            lastMsg = $"WITSML ошибка ({resultCode}): {message}";
                        }
                    }
                }
                finally
                {
                    if (!workspace.IsOutboxDetached)
                        store.SaveOutbox(workspace);
                }

                if (!string.IsNullOrEmpty(migrationError) && lastMsg != migrationError)
                    lastMsg += " " + migrationError;
                return new OutboxSyncSummary(sent, failed, store.GetOutboxCount(workspace), lastMsg);
            }
            finally
            {
                _flushGate.Release();
            }
        }
        finally
        {
            ExitFlush();
        }
    }

    public Task<(bool Success, int ResultCode, string Message)> SendSoapAsync(
        string endpointUrl,
        WitsmlOutboxItem item,
        string? username = null,
        string? password = null,
        CancellationToken ct = default) =>
        SendSoapPayloadAsync(endpointUrl, item.SoapMethod, item.WmlTypeIn, item.XmlIn, username, password, ct);

    private async Task<(bool Success, int ResultCode, string Message)> SendSoapPayloadAsync(
        string endpointUrl,
        string soapMethod,
        string wmlTypeIn,
        string xmlIn,
        string? username,
        string? password,
        CancellationToken ct)
    {
        string method = soapMethod is "WMLS_AddToStore" or "WMLS_UpdateInStore" or "WMLS_DeleteFromStore"
            ? soapMethod
            : "WMLS_UpdateInStore";

        string envelope = BuildSoapEnvelope(method, wmlTypeIn, xmlIn);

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
        string payloadTag = string.Equals(method, "WMLS_DeleteFromStore", StringComparison.Ordinal)
            ? "QueryIn"
            : "XMLin";
        return $"""
            <?xml version="1.0" encoding="utf-8"?>
            <soap:Envelope xmlns:soap="http://schemas.xmlsoap.org/soap/envelope/"
                           xmlns:wmls="http://www.witsml.org/message/120">
              <soap:Body>
                <wmls:{method}>
                  <WMLtypeIn>{SecurityElement.Escape(wmlTypeIn)}</WMLtypeIn>
                  <{payloadTag}>{escapedXml}</{payloadTag}>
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
        bool disposeHttp;
        bool disposeGate;
        lock (_disposeLock)
        {
            if (_disposed) return;
            _disposed = true;
            disposeHttp = _ownsClient;
            disposeGate = _activeFlushes == 0 && !_gateDisposed;
            if (disposeGate) _gateDisposed = true;
        }
        if (disposeHttp)
            _http.Dispose();
        if (disposeGate)
            _flushGate.Dispose();
    }
}
