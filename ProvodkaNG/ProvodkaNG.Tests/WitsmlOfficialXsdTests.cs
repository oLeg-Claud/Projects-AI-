using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using System.Xml.Schema;
using ProvodkaNG.Core;
using ProvodkaNG.Core.Models;
using ProvodkaNG.Core.Native;
using ProvodkaNG.Core.Witsml;
using ProvodkaNG.Desktop.ViewModels;
using Xunit;

namespace ProvodkaNG.Tests;

/// <summary>
/// Full offline integration validation of ProvodkaNG production WITSML 1.4.1.1 documents and
/// real WMLS SOAP payloads against the official Energistics WITSML v1.4.1.1 XSD distribution
/// (xsd_schemas, generated_write_schemas, generated_update_schemas, generated_delete_schemas).
/// Never modifies any XSD file and forbids all external network access.
/// </summary>
public sealed class WitsmlOfficialXsdTests : IDisposable
{
    private static readonly ConcurrentDictionary<string, XmlSchemaSet> CompiledSchemaCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly string _tempRoot;

    public WitsmlOfficialXsdTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"ProvodkaOfficialXsd_{Guid.NewGuid():N}");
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

    [Theory]
    [InlineData("Газпромнефть", "ХМАО-Югра", "+05:00")]
    [InlineData("", "   ", "Z")]
    public void FullOfficialXsd_AllProjectDocuments_PassNormativeWriteAndUpdateSchemas(
        string operatorName,
        string region,
        string timeZone)
    {
        string schemaDataRoot = FindOfficialWitsmlSchemaDataRoot();
        var store = new WitsmlProjectStore();
        var well = new WellPassport
        {
            Field = "Приобское",
            Pad = "Куст 12",
            Name = "Скв 1205",
            Country = "RU",
            Region = region,
            TimeZone = timeZone,
            OperatorName = operatorName,
            AltitudeM = 74.5,
            LatitudeDeg = 61.123456,
            LongitudeDeg = 71.654321
        };
        var wb = new WellborePassport
        {
            Name = "Ствол 1",
            RefHopNt = 54200.0,
            RefDipDeg = 74.25,
            RefDecDeg = 12.4,
            MeridianConvergenceDeg = -1.15,
            RefGravityG = 1.0002,
            RefAzOpDeg = 45.0,
            PlannedMdM = 3450.0,
            HasTieIn = true,
            TieInMdM = 1150.0,
            TieInInclinationDeg = 8.5,
            TieInAzimuthTrueDeg = 44.0,
            TieInTvdM = 1146.2,
            TieInNorthM = 18.4,
            TieInEastM = 17.8
        };
        var run1 = new BhaRunPassport
        {
            RunNumber = 7,
            Name = "Рейс 07",
            BhaDescription = "КНБК 215.9 ЗТС+НДМ",
            BitDiameterMm = 215.9,
            ReasonTrip = "Плановая смена КНБК",
            ToolfaceOffsetDeg = -15.125,
            StartMdM = 1200.0,
            EndMdM = 1450.0,
            DlsWarnDegPer30m = 1.8,
            DlsCriticalDegPer30m = 3.0,
            Offsets = new SensorOffsets { MkonecZtsM = 13.2, MkonecGkZtsM = 15.1, MkonecNdmM = 2.4 }
        };

        var ws = store.CreateProject(_tempRoot, well, wb, run1, createNamedSubfolder: true);
        var activeRun = ws.Runs[0];

        store.AddOrUpdateStation(ws, activeRun, new TrajectoryStationRecord
        {
            Uid = "st-01",
            RunNumber = 7,
            UidBhaRun = activeRun.BhaRun.UidBhaRun,
            MdM = 1250.0,
            BitMdM = 1263.2,
            InclinationDeg = 12.5,
            AzimuthRawDeg = 80.2,
            AzimuthMagDeg = 81.4,
            AzimuthTrueDeg = 92.6,
            OtkStaticDeg = 145.5,
            ZuNdmDeg = 12.7,
            GTotal = 1.0012,
            HTotal = 54180.5,
            DipCalcDeg = 74.18,
            Gx = 0.15,
            Gy = -0.10,
            Gz = 0.983,
            Hx = 12100.0,
            Hy = -4200.0,
            Hz = 52640.0,
            RefHopNt = 54200.0,
            RefGravityG = 1.0002,
            QualityPct = 96,
            CrcValid = 1,
            IsApproved = true,
            Comment = "Опорный замер №1"
        });
        store.AddOrUpdateStation(ws, activeRun, new TrajectoryStationRecord
        {
            Uid = "st-02",
            RunNumber = 7,
            UidBhaRun = activeRun.BhaRun.UidBhaRun,
            MdM = 1300.0,
            BitMdM = 1313.2,
            InclinationDeg = 15.0,
            AzimuthTrueDeg = 95.0,
            IsApproved = false,
            Comment = ""
        });
        store.AppendDepthLog(ws, activeRun, new DepthLogRecord
        {
            MdM = 1250.0,
            BitMdM = 1263.2,
            GkZts = 48.5,
            GkUpNdm = 51.0,
            GkDnNdm = 49.0,
            ZuZtsDeg = 12.5,
            AzTrueZtsDeg = 92.6,
            OtkZtsDeg = 145.5,
            TempZtsC = 42.3,
            VibrZts = 1.2,
            PressNdm = 14.5
        });
        store.AppendTimeLog(ws, activeRun, new TimeLogRecord
        {
            FrameNumber = 1,
            BitMdM = 1263.2,
            ZuZtsDeg = 12.5,
            AzTrueZtsDeg = 92.6,
            OtkDeg = 145.5,
            GkZts = 48.5,
            SyncCorrPct = 94
        }, flushImmediately: true);
        store.AppendMessage(ws, activeRun, new RunMessageRecord
        {
            Category = "ТЕСТ",
            MessageText = "Проверка полной официальной XSD"
        }, flushImmediately: true);

        var fileSchemaPairs = new (string Path, string XsdFile, bool AlsoValidateUpdate)[]
        {
            (Path.Combine(ws.RootDirectory, "well.xml"), "obj_well.xsd", true),
            (Path.Combine(ws.RootDirectory, "wellbore.xml"), "obj_wellbore.xsd", true),
            (Path.Combine(activeRun.RunDirectory, "bharun.xml"), "obj_bhaRun.xsd", true),
            (Path.Combine(activeRun.RunDirectory, $"trajectory_run{activeRun.BhaRun.RunNumber:D2}.xml"), "obj_trajectory.xsd", true),
            (Path.Combine(ws.RootDirectory, "trajectory_survey.xml"), "obj_trajectory.xsd", true),
            (Path.Combine(activeRun.RunDirectory, $"log_depth_run{activeRun.BhaRun.RunNumber:D2}.xml"), "obj_log.xsd", true),
            (Path.Combine(ws.RootDirectory, "log_summary_depth.xml"), "obj_log.xsd", true),
            (Path.Combine(activeRun.RunDirectory, $"log_time_run{activeRun.BhaRun.RunNumber:D2}.xml"), "obj_log.xsd", true),
            (Path.Combine(activeRun.RunDirectory, $"message_run{activeRun.BhaRun.RunNumber:D2}.xml"), "obj_message.xsd", true)
        };

        foreach (var (filePath, xsdFile, alsoUpdate) in fileSchemaPairs)
        {
            Assert.True(File.Exists(filePath), $"Expected project file missing: {filePath}");
            var doc = XDocument.Load(filePath);

            var normErrors = ValidateAgainstOfficialXsd(doc, schemaDataRoot, "xsd_schemas", xsdFile);
            Assert.True(normErrors.Count == 0, $"{Path.GetFileName(filePath)} failed normative {xsdFile}:\n{string.Join("\n", normErrors)}");

            var writeErrors = ValidateAgainstOfficialXsd(doc, schemaDataRoot, "generated_write_schemas", xsdFile);
            Assert.True(writeErrors.Count == 0, $"{Path.GetFileName(filePath)} failed write {xsdFile}:\n{string.Join("\n", writeErrors)}");

            if (alsoUpdate)
            {
                var updateErrors = ValidateAgainstOfficialXsd(doc, schemaDataRoot, "generated_update_schemas", xsdFile);
                Assert.True(updateErrors.Count == 0, $"{Path.GetFileName(filePath)} failed update {xsdFile}:\n{string.Join("\n", updateErrors)}");
            }
        }

        // Round-trip check: zero metadata loss across well, wellbore, bhaRun, and all 15 trajectory extensions
        var reopened = store.OpenProject(ws.RootDirectory);
        Assert.Equal(timeZone, reopened.Well.TimeZone);
        Assert.True(reopened.Well.IsTimeZoneConfirmed);
        Assert.Equal("Куст 12", reopened.Well.Pad);
        Assert.Equal(74.5, reopened.Well.AltitudeM, 2);
        Assert.Equal(54200.0, reopened.Wellbore.RefHopNt, 2);
        Assert.Equal(1.0002, reopened.Wellbore.RefGravityG, 4);

        var reopenedRun = Assert.Single(reopened.Runs);
        Assert.Equal(7, reopenedRun.BhaRun.RunNumber);
        Assert.Equal("Плановая смена КНБК", reopenedRun.BhaRun.ReasonTrip);
        Assert.Equal(-15.125, reopenedRun.BhaRun.ToolfaceOffsetDeg, 6);
        Assert.Equal(13.2, reopenedRun.BhaRun.Offsets.MkonecZtsM, 3);
        Assert.Equal(15.1, reopenedRun.BhaRun.Offsets.MkonecGkZtsM, 3);
        Assert.Equal(2.4, reopenedRun.BhaRun.Offsets.MkonecNdmM, 3);

        var st1 = reopenedRun.Stations.Single(s => s.Uid == "st-01");
        Assert.Equal(7, st1.RunNumber);
        Assert.Equal(activeRun.BhaRun.UidBhaRun, st1.UidBhaRun);
        Assert.Equal(1263.2, st1.BitMdM, 2);
        Assert.Equal(81.4, st1.AzimuthMagDeg, 2);
        Assert.Equal(80.2, st1.AzimuthRawDeg, 2);
        Assert.Equal(12.7, st1.ZuNdmDeg, 2);
        Assert.Equal(1.0012, st1.GTotal, 4);
        Assert.Equal(54180.5, st1.HTotal, 1);
        Assert.Equal(74.18, st1.DipCalcDeg, 2);
        Assert.Equal(54200.0, st1.RefHopNt, 1);
        Assert.Equal(1.0002, st1.RefGravityG, 4);
        Assert.Equal(96, st1.QualityPct);
        Assert.Equal(1, st1.CrcValid);
        Assert.True(st1.IsApproved);
        Assert.Equal("Опорный замер №1", st1.Comment);
    }

    [Fact]
    public async Task FullOfficialXsd_RealSoapOutboxPayloads_PassExactOperationSchemas_UpdateWriteDelete()
    {
        string schemaDataRoot = FindOfficialWitsmlSchemaDataRoot();
        var store = new WitsmlProjectStore();
        var ws = store.CreateProject(
            _tempRoot,
            new WellPassport { Field = "Приобское", Pad = "Куст 3", Name = "Скв 301", TimeZone = "+05:00" },
            new WellborePassport { Name = "Ствол 1" });
        var run1 = store.CreateNextRun(ws);

        var capturedPayloads = new List<(string Method, string WmlType, string PayloadXml)>();
        using var client = new WitsmlSoapOutboxClient(new CapturingSoapHandler(capturedPayloads));

        // 1. Add two approved stations + one rejected station + depth log row -> Update summary traj, run traj, depth log
        store.AddOrUpdateStation(ws, run1, new TrajectoryStationRecord
        {
            Uid = "st-a", RunNumber = 1, UidBhaRun = run1.BhaRun.UidBhaRun,
            MdM = 500.0, BitMdM = 512.5, InclinationDeg = 10.0, AzimuthTrueDeg = 90.0,
            GTotal = 1.001, HTotal = 51000.0, DipCalcDeg = 72.0, QualityPct = 95, CrcValid = 1,
            IsApproved = true, Comment = "Станция A"
        });
        store.AddOrUpdateStation(ws, run1, new TrajectoryStationRecord
        {
            Uid = "st-b", RunNumber = 1, UidBhaRun = run1.BhaRun.UidBhaRun,
            MdM = 550.0, BitMdM = 562.5, InclinationDeg = 12.0, AzimuthTrueDeg = 92.0,
            GTotal = 1.002, HTotal = 51100.0, DipCalcDeg = 72.1, QualityPct = 92, CrcValid = 1,
            IsApproved = true, Comment = "Станция B"
        });
        store.AddOrUpdateStation(ws, run1, new TrajectoryStationRecord
        {
            Uid = "st-rej", RunNumber = 1, UidBhaRun = run1.BhaRun.UidBhaRun,
            MdM = 560.0, BitMdM = 572.5, InclinationDeg = 12.5, AzimuthTrueDeg = 93.0,
            IsApproved = false
        });
        store.AppendDepthLog(ws, run1, new DepthLogRecord { MdM = 500.0, BitMdM = 512.5, GkZts = 44.0 });
        var s1 = await client.FlushOutboxAsync(ws, store, "https://witsml.example.local/WMLS.asmx");
        Assert.True(s1.SentCount >= 2);
        Assert.Equal(0, s1.FailedCount);

        // 2. Delete st-b -> produces Delete(st-b) + Update(summary trajectory with st-a)
        Assert.True(store.DeleteStation(ws, "st-b"));
        var s2 = await client.FlushOutboxAsync(ws, store, "https://witsml.example.local/WMLS.asmx");
        Assert.Equal(2, s2.SentCount);
        Assert.Equal(0, s2.FailedCount);

        // 3. Delete last approved station st-a -> produces Delete(st-a)
        Assert.True(store.DeleteStation(ws, "st-a"));
        var s3 = await client.FlushOutboxAsync(ws, store, "https://witsml.example.local/WMLS.asmx");
        Assert.Equal(1, s3.SentCount);
        Assert.Equal(0, s3.FailedCount);

        Assert.True(capturedPayloads.Count >= 5);
        Assert.Contains(capturedPayloads, p => p.Method == "WMLS_UpdateInStore" && p.WmlType == "trajectory");
        Assert.Contains(capturedPayloads, p => p.Method == "WMLS_UpdateInStore" && p.WmlType == "log");
        Assert.Contains(capturedPayloads, p => p.Method == "WMLS_DeleteFromStore" && p.WmlType == "trajectory");

        foreach (var (method, wmlType, payloadXml) in capturedPayloads)
        {
            string schemaFolder = method switch
            {
                "WMLS_AddToStore" => "generated_write_schemas",
                "WMLS_UpdateInStore" => "generated_update_schemas",
                "WMLS_DeleteFromStore" => "generated_delete_schemas",
                _ => throw new InvalidOperationException($"Unexpected SOAP method: {method}")
            };
            string xsdFile = wmlType switch
            {
                "trajectory" => "obj_trajectory.xsd",
                "log" => "obj_log.xsd",
                _ => throw new InvalidOperationException($"Unexpected WMLtypeIn: {wmlType}")
            };

            var payloadDoc = XDocument.Parse(payloadXml);
            var errors = ValidateAgainstOfficialXsd(payloadDoc, schemaDataRoot, schemaFolder, xsdFile);
            Assert.True(errors.Count == 0,
                $"SOAP {method} ({wmlType}) failed {schemaFolder}/{xsdFile}:\n{string.Join("\n", errors)}");

            if (method == "WMLS_UpdateInStore")
            {
                var writeErrors = ValidateAgainstOfficialXsd(payloadDoc, schemaDataRoot, "generated_write_schemas", xsdFile);
                Assert.True(writeErrors.Count == 0,
                    $"SOAP {method} ({wmlType}) also failed generated_write_schemas/{xsdFile}:\n{string.Join("\n", writeErrors)}");
            }
        }
    }

    [Fact]
    public async Task FullOfficialXsd_NegativeControls_AndLegacyWellWithoutTimeZone_RequireExplicitConfirmation()
    {
        string schemaDataRoot = FindOfficialWitsmlSchemaDataRoot();
        var ns = WitsmlXmlSerializer.Ns;

        // 1. Official XSD negative controls: missing timeZone, wrong element orders, missing uom on Update, bad PrimitiveType
        var validWell = new WellPassport
        {
            UidWell = "w-neg", Name = "Скв 1", Field = "Поле", Pad = "К1", TimeZone = "+05:00", AltitudeM = 100.0
        };
        var wellDoc = WitsmlXmlSerializer.SerializeWell(validWell);
        Assert.Empty(ValidateAgainstOfficialXsd(wellDoc, schemaDataRoot, "xsd_schemas", "obj_well.xsd"));

        var noTzDoc = new XDocument(wellDoc);
        noTzDoc.Descendants(ns + "timeZone").Single().Remove();
        Assert.NotEmpty(ValidateAgainstOfficialXsd(noTzDoc, schemaDataRoot, "xsd_schemas", "obj_well.xsd"));

        var badOrderWell = new XDocument(wellDoc);
        var elev = badOrderWell.Descendants(ns + "wellheadElevation").Single();
        var loc = badOrderWell.Descendants(ns + "wellLocation").Single();
        elev.Remove();
        loc.AddAfterSelf(elev);
        Assert.NotEmpty(ValidateAgainstOfficialXsd(badOrderWell, schemaDataRoot, "xsd_schemas", "obj_well.xsd"));

        var bhaDoc = WitsmlXmlSerializer.SerializeBhaRun(new BhaRunPassport
        {
            UidWell = "w-neg", UidWellbore = "wb-neg", UidBhaRun = "bha-1", UidTubular = "tub-1",
            RunNumber = 1, Name = "Рейс 01", ReasonTrip = "Бурение"
        }, "Скв 1", "Ствол 1");
        Assert.Empty(ValidateAgainstOfficialXsd(bhaDoc, schemaDataRoot, "xsd_schemas", "obj_bhaRun.xsd"));

        var badOrderBha = new XDocument(bhaDoc);
        var numBit = badOrderBha.Descendants(ns + "numBitRun").Single();
        var reason = badOrderBha.Descendants(ns + "reasonTrip").Single();
        numBit.Remove();
        reason.AddAfterSelf(numBit);
        Assert.NotEmpty(ValidateAgainstOfficialXsd(badOrderBha, schemaDataRoot, "xsd_schemas", "obj_bhaRun.xsd"));

        var wb = new WellborePassport { UidWell = "w-neg", UidWellbore = "wb-neg", Name = "Ствол 1" };
        var trajDoc = WitsmlXmlSerializer.SerializeTrajectory(validWell, wb, "t-1", "Traj", [
            new TrajectoryStationRecord { Uid = "s1", MdM = 500.0, BitMdM = 512.0, InclinationDeg = 10.0, AzimuthTrueDeg = 90.0 }
        ]);
        Assert.Empty(ValidateAgainstOfficialXsd(trajDoc, schemaDataRoot, "generated_update_schemas", "obj_trajectory.xsd"));

        var noUomTraj = new XDocument(trajDoc);
        noUomTraj.Descendants(ns + "extensionNameValue").First().Element(ns + "value")!.Attribute("uom")!.Remove();
        Assert.NotEmpty(ValidateAgainstOfficialXsd(noUomTraj, schemaDataRoot, "generated_update_schemas", "obj_trajectory.xsd"));

        foreach (string badType in new[] { "hexBinary", "integer", "long" })
        {
            var badPrimTraj = new XDocument(trajDoc);
            badPrimTraj.Descendants(ns + "extensionNameValue").First().Element(ns + "dataType")!.Value = badType;
            Assert.NotEmpty(ValidateAgainstOfficialXsd(badPrimTraj, schemaDataRoot, "xsd_schemas", "obj_trajectory.xsd"));
        }

        // 2. Programmatic SerializeWell MUST refuse empty/invalid TimeZone (never fabricate PC timezone)
        Assert.Throws<InvalidOperationException>(() =>
            WitsmlXmlSerializer.SerializeWell(new WellPassport { UidWell = "w-empty", Name = "W", TimeZone = "" }));
        Assert.Throws<InvalidOperationException>(() =>
            WitsmlXmlSerializer.SerializeWell(new WellPassport { UidWell = "w-bad", Name = "W", TimeZone = "UTC+5" }));

        // 3. Legacy pre-fix well.xml without <timeZone> and with legacy <extensionNameValue> pad:
        //    MUST open safely with IsTimeZoneConfirmed == false, block Save & Outbox until confirmed, then save valid XSD!
        string legacyDir = Path.Combine(_tempRoot, "LegacyProjectNoTz");
        Directory.CreateDirectory(legacyDir);
        File.WriteAllText(Path.Combine(legacyDir, "well.xml"), """
            <?xml version="1.0" encoding="utf-8" standalone="yes"?>
            <wells xmlns="http://www.witsml.org/schemas/1series" version="1.4.1.1">
              <well uid="well-legacy-1">
                <name>Старая_Скв</name>
                <field>Самотлор</field>
                <country>RU</country>
                <wellLocation uid="loc-1">
                  <latitude uom="dega">61.000000</latitude>
                  <longitude uom="dega">76.000000</longitude>
                </wellLocation>
                <wellheadElevation uom="m">65.00</wellheadElevation>
                <commonData>
                  <dTimCreation>2026-01-01T00:00:00.000Z</dTimCreation>
                  <dTimLastChange>2026-01-01T00:00:00.000Z</dTimLastChange>
                  <extensionNameValue uid="ext-pad">
                    <name>pad</name>
                    <value>Куст_Старый</value>
                    <dataType>string</dataType>
                  </extensionNameValue>
                </commonData>
              </well>
            </wells>
            """, new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(legacyDir, "wellbore.xml"),
            WitsmlXmlSerializer.ToXmlString(WitsmlXmlSerializer.SerializeWellbore(
                new WellborePassport { UidWell = "well-legacy-1", UidWellbore = "wb-legacy-1", Name = "Ствол 1" },
                "Старая_Скв")),
            new UTF8Encoding(false));

        using var vm = new MainWindowViewModel(
            engineFactory: _ => new StubEngine(),
            uiDispatcher: a => a(),
            usoScanner: () => new UsoProbeResult("COM1", false, 0, DspStatusCode.PortOpenError),
            autoStart: false,
            stateFilePath: Path.Combine(_tempRoot, "state_legacy_tz.json"));

        var loaded = vm.LoadProjectFromDirectory(legacyDir);
        Assert.Equal("Куст_Старый", loaded.Well.Pad);
        Assert.Equal(string.Empty, loaded.Well.TimeZone);
        Assert.False(loaded.Well.IsTimeZoneConfirmed);
        Assert.True(vm.WellTimeZoneMissing);
        Assert.False(vm.CanSaveProjectDocuments);
        Assert.False(string.IsNullOrWhiteSpace(vm.WellTimeZoneError));

        // Outbox flush is blocked while timeZone is unconfirmed
        vm.ProjectStore.EnqueueOutboxItem(loaded, "trajectory:summary:wb-legacy-1", "trajectory", "WMLS_UpdateInStore", "<trajectorys version=\"1.4.1.1\"/>");
        var blockedPayloads = new List<(string Method, string WmlType, string PayloadXml)>();
        using (var client = new WitsmlSoapOutboxClient(new CapturingSoapHandler(blockedPayloads)))
        {
            var blocked = await client.FlushOutboxAsync(loaded, vm.ProjectStore, "https://witsml.example.local/WMLS.asmx");
            Assert.Equal(0, blocked.SentCount);
            Assert.Empty(blockedPayloads);
            Assert.Contains("timeZone", blocked.LastStatusMessage);
        }

        // Creating a run before confirming timeZone is refused cleanly
        var runDlg = vm.BuildCreateRunDialogViewModel();
        runDlg.ToolfaceOffsetText = "0";
        runDlg.ToolfaceOffsetConfirmed = true;
        Assert.True(runDlg.TryBuildResult(out var runRes));
        Assert.Throws<InvalidOperationException>(() => vm.CreateRunFromDialogResult(runRes!));

        // Operator confirms standard well timeZone -> SaveProjectDocuments writes XSD-valid well.xml
        vm.WellTimeZone = "+05:00";
        Assert.True(vm.CanSaveProjectDocuments);
        vm.SaveProjectDocumentsCommand.Execute(null);
        Assert.False(vm.WellTimeZoneMissing);
        Assert.True(loaded.Well.IsTimeZoneConfirmed);
        Assert.Equal("+05:00", loaded.Well.TimeZone);
        var migratedWellDoc = XDocument.Load(Path.Combine(legacyDir, "well.xml"));
        Assert.Empty(ValidateAgainstOfficialXsd(migratedWellDoc, schemaDataRoot, "xsd_schemas", "obj_well.xsd"));

        // 4. Dual-read backward compatibility for legacy trajectory XML (all extensions in extensionNameValue without uom)
        var legacyTrajDoc = XDocument.Parse("""
            <trajectorys xmlns="http://www.witsml.org/schemas/1series" version="1.4.1.1">
              <trajectory uidWell="w1" uidWellbore="wb1" uid="t1">
                <trajectoryStation uid="st-leg">
                  <dTimStn>2026-12-01T10:00:00.000Z</dTimStn>
                  <typeTrajStation>magnetic MWD</typeTrajStation>
                  <md uom="m">500.00</md>
                  <incl uom="dega">11.00</incl>
                  <azi uom="dega">88.00</azi>
                  <statusTrajStation>position</statusTrajStation>
                  <commonData>
                    <extensionNameValue uid="ext-runNumber"><name>runNumber</name><value>3</value><dataType>double</dataType></extensionNameValue>
                    <extensionNameValue uid="ext-uidBhaRun"><name>uidBhaRun</name><value>bha-leg-3</value><dataType>string</dataType></extensionNameValue>
                    <extensionNameValue uid="ext-crcValid"><name>crcValid</name><value>1</value><dataType>double</dataType></extensionNameValue>
                    <extensionNameValue uid="ext-approved"><name>approved</name><value>1</value><dataType>string</dataType></extensionNameValue>
                    <extensionNameValue uid="ext-comment"><name>comment</name><value>Legacy note</value><dataType>string</dataType></extensionNameValue>
                    <extensionNameValue uid="ext-gTotalG"><name>gTotalG</name><value>1.0040</value><dataType>double</dataType></extensionNameValue>
                  </commonData>
                </trajectoryStation>
              </trajectory>
            </trajectorys>
            """);
        var legStation = WitsmlXmlSerializer.DeserializeTrajectory(legacyTrajDoc).Single();
        Assert.Equal(3, legStation.RunNumber);
        Assert.Equal("bha-leg-3", legStation.UidBhaRun);
        Assert.Equal(1, legStation.CrcValid);
        Assert.True(legStation.IsApproved);
        Assert.Equal("Legacy note", legStation.Comment);
        Assert.Equal(1.0040, legStation.GTotal, 4);
    }

    private static string FindOfficialWitsmlSchemaDataRoot()
    {
        const string variable = "PROVODKA_WITSML_SCHEMA_ROOT";
        string? configured = Environment.GetEnvironmentVariable(variable);
        if (!string.IsNullOrWhiteSpace(configured))
        {
            string root = Path.GetFullPath(configured.Trim());
            string candidate = Path.Combine(root, "witsml_v1.4.1.1_data");
            if (Directory.Exists(candidate)) root = candidate;
            if (Directory.Exists(root) && Directory.Exists(Path.Combine(root, "xsd_schemas")))
                return root;
            throw new DirectoryNotFoundException($"{variable} does not point to the official WITSML 1.4.1.1 schema package or its data directory: {root}");
        }
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            string candidate = Path.Combine(dir.FullName, "witsml_v1.4.1.1_Schema", "witsml_v1.4.1.1_data");
            if (Directory.Exists(candidate))
                return candidate;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Official witsml_v1.4.1.1_Schema/witsml_v1.4.1.1_data directory not found (set PROVODKA_WITSML_SCHEMA_ROOT or follow the root README.md) above " + AppContext.BaseDirectory);
    }

    private static List<string> ValidateAgainstOfficialXsd(
        XDocument doc,
        string schemaDataRoot,
        string schemaFolder,
        string xsdFileName)
    {
        string xsdPath = Path.Combine(schemaDataRoot, schemaFolder, xsdFileName);
        var schemas = CompiledSchemaCache.GetOrAdd(xsdPath, path => CompileOfficialSchema(schemaDataRoot, path));
        var errors = new List<string>();
        doc.Validate(schemas, (_, e) => errors.Add($"{e.Severity}: {e.Message}"), addSchemaInfo: false);
        return errors;
    }

    private static XmlSchemaSet CompileOfficialSchema(string schemaDataRoot, string xsdPath)
    {
        string schemaPackageRoot = Directory.GetParent(schemaDataRoot)!.FullName;
        var resolver = new OfflineWitsmlXmlResolver(schemaPackageRoot, schemaDataRoot);
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = resolver
        };

        var set = new XmlSchemaSet { XmlResolver = resolver };
        var compileErrors = new List<string>();
        set.ValidationEventHandler += (_, e) =>
        {
            if (e.Severity == XmlSeverityType.Error)
                compileErrors.Add(e.Message);
        };
        using var reader = XmlReader.Create(xsdPath, settings);
        set.Add(WitsmlXmlSerializer.Ns.NamespaceName, reader);
        set.Compile();
        if (compileErrors.Count > 0)
            throw new InvalidOperationException($"Failed to compile official XSD {xsdPath}:\n{string.Join("\n", compileErrors)}");
        return set;
    }

    /// <summary>
    /// Strict offline resolver for the Energistics WITSML 1.4.1.1 schema package.
    /// Maps only the standard GML 3.2.1 CRS import URL to the bundled gml_witsml_v1.4.1_profile/gml/3.2.1/gml.xsd
    /// and rejects every other external URI so validation never touches the network.
    /// </summary>
    private sealed class OfflineWitsmlXmlResolver : XmlResolver
    {
        private readonly string _allowedRoot;
        private readonly Uri _bundledGmlUri;

        public OfflineWitsmlXmlResolver(string schemaPackageRoot, string schemaDataRoot)
        {
            _allowedRoot = Path.GetFullPath(schemaPackageRoot).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            string gmlPath = Path.Combine(schemaDataRoot, "gml_witsml_v1.4.1_profile", "gml", "3.2.1", "gml.xsd");
            if (!File.Exists(gmlPath))
                throw new FileNotFoundException("Bundled GML profile schema missing.", gmlPath);
            _bundledGmlUri = new Uri(Path.GetFullPath(gmlPath));
        }

        public override Uri ResolveUri(Uri? baseUri, string? relativeUri)
        {
            if (string.Equals(relativeUri, "http://schemas.opengis.net/gml/3.2.1/coordinateReferenceSystems.xsd", StringComparison.OrdinalIgnoreCase))
                return _bundledGmlUri;

            Uri resolved = base.ResolveUri(baseUri, relativeUri);
            if (!resolved.IsFile)
                throw new NotSupportedException($"External network schema access is forbidden: {resolved}");

            string fullPath = Path.GetFullPath(resolved.LocalPath);
            if (!fullPath.StartsWith(_allowedRoot, StringComparison.OrdinalIgnoreCase))
                throw new UnauthorizedAccessException($"Schema access outside official WITSML package is forbidden: {fullPath}");

            return resolved;
        }

        public override object GetEntity(Uri absoluteUri, string? role, Type? ofObjectToReturn)
        {
            if (!absoluteUri.IsFile)
                throw new NotSupportedException($"External network schema access is forbidden: {absoluteUri}");
            return File.OpenRead(absoluteUri.LocalPath);
        }
    }

    private sealed class CapturingSoapHandler : HttpMessageHandler
    {
        private readonly List<(string Method, string WmlType, string PayloadXml)> _captured;

        public CapturingSoapHandler(List<(string Method, string WmlType, string PayloadXml)> captured) => _captured = captured;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string body = await request.Content!.ReadAsStringAsync(cancellationToken);
            var env = XDocument.Parse(body);
            var bodyEl = env.Descendants().First(e => e.Name.LocalName == "Body");
            var methodEl = bodyEl.Elements().First();
            string method = methodEl.Name.LocalName;
            string wmlType = methodEl.Elements().First(e => e.Name.LocalName == "WMLtypeIn").Value;
            string payloadXml = methodEl.Elements().First(e => e.Name.LocalName is "XMLin" or "QueryIn").Value;
            _captured.Add((method, wmlType, payloadXml));

            string responseXml = $"<soap:Envelope xmlns:soap='http://schemas.xmlsoap.org/soap/envelope/'><soap:Body><{method}Response><Result>1</Result><SuppMsgOut>OK</SuppMsgOut></{method}Response></soap:Body></soap:Envelope>";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(responseXml, Encoding.UTF8, "text/xml")
            };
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
