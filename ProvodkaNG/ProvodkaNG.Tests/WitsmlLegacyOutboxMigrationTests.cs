using System.Net;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using System.Xml.Schema;
using ProvodkaNG.Core.Witsml;
using Xunit;

namespace ProvodkaNG.Tests;

public sealed class WitsmlLegacyOutboxMigrationTests : IDisposable
{
    private static readonly XNamespace Ns = WitsmlXmlSerializer.Ns;
    private static readonly XNamespace Png = WitsmlXmlSerializer.ExtensionAnyNs;
    private static readonly XNamespace External = "urn:fixture:other";
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"ProvodkaLegacyMigration_{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private WellProjectWorkspace Create(WitsmlProjectStore store) =>
        store.CreateProject(_root, new WellPassport
        {
            UidWell = "well-1", Name = "Well 1", TimeZone = "+05:00"
        }, new WellborePassport
        {
            UidWellbore = "wb-1", Name = "Bore 1"
        }, new BhaRunPassport
        {
            UidBhaRun = "bha-1", UidTubular = "tubular-1", RunNumber = 1, ToolfaceOffsetDeg = -15.125
        }, createNamedSubfolder: false);

    private static string LegacyPayload(WellProjectWorkspace ws)
    {
        // Start from today's actual serializer, reverse only the exact format change from v4
        // (v4 carried all 15 fields as extensionNameValue without uom).
        var doc = WitsmlXmlSerializer.SerializeTrajectory(ws.Well, ws.Wellbore, "trajectory-leg", "Legacy trajectory",
            [
                new TrajectoryStationRecord
                {
                    Uid = "st-1", TimestampUtc = DateTimeOffset.Parse("2026-12-01T10:00:00Z"),
                    RunNumber = 1, UidBhaRun = "bha-1", MdM = 1001.1, BitMdM = 1013.4,
                    AzimuthMagDeg = 81.2, AzimuthRawDeg = 79.9, AzimuthTrueDeg = 95.1,
                    InclinationDeg = 12.5, OtkStaticDeg = 280, ZuNdmDeg = 12.41,
                    GTotal = 1.0021, HTotal = 51678.3, DipCalcDeg = 71.2,
                    RefHopNt = 52000, RefGravityG = 1.0003, QualityPct = 88,
                    CrcValid = 1, IsApproved = true, Comment = "Оператор <проверил> & записал"
                },
                new TrajectoryStationRecord
                {
                    Uid = "st-2", RunNumber = 1, UidBhaRun = "bha-1", MdM = 1020,
                    AzimuthTrueDeg = 96, CrcValid = 0, IsApproved = false, Comment = "Rejected"
                }
            ]);
        foreach (var cd in doc.Descendants(Ns + "commonData").ToList())
        {
            var extAny = cd.Element(Ns + "extensionAny");
            foreach (var nonMetric in extAny?.Elements(Png + "extension").ToList() ?? [])
                cd.Add(new XElement(Ns + "extensionNameValue",
                    new XAttribute("uid", nonMetric.Attribute("uid")!.Value),
                    new XElement(Ns + "name", nonMetric.Attribute("name")!.Value),
                    new XElement(Ns + "value", nonMetric.Value),
                    new XElement(Ns + "dataType", nonMetric.Attribute("dataType")!.Value)));
            extAny?.Remove();
            foreach (var e in cd.Elements(Ns + "extensionNameValue"))
                e.Element(Ns + "value")!.Attribute("uom")?.Remove();

            // External content must NOT disappear during legacy conversion. Unknown values
            // already carrying a unit must survive; vendor namespace extensionAny untouched.
            cd.AddFirst(new XElement(Ns + "extensionAny",
                new XElement(External + "calibration", new XAttribute("opaque", "vendor"), "λ<&>")));
            cd.Add(new XElement(Ns + "extensionNameValue", new XAttribute("uid", "vendor-x"),
                new XElement(Ns + "name", "vendorX"), new XElement(Ns + "value", new XAttribute("uom", "m"), "123.45"),
                new XElement(Ns + "dataType", "double")));
        }
        doc.Root!.Element(Ns + "trajectory")!.AddFirst(new XComment("Keep external XML comment"));
        return WitsmlXmlSerializer.ToXmlString(doc);
    }

    private static string DeletePayload(WellProjectWorkspace ws) =>
        WitsmlXmlSerializer.ToXmlString(new XDocument(
            new XElement(Ns + "trajectorys", new XAttribute("version", WitsmlXmlSerializer.WitsmlVersion),
                new XElement(Ns + "trajectory", new XAttribute("uidWell", ws.Well.UidWell),
                    new XAttribute("uidWellbore", ws.Wellbore.UidWellbore),
                    new XAttribute("uid", "trajectory-leg"),
                    new XElement(Ns + "trajectoryStation", new XAttribute("uid", "deleted-st"))))));

    [Theory]
    [InlineData(OutboxStatus.Pending, "double")]
    [InlineData(OutboxStatus.Failed, "double")]
    [InlineData(OutboxStatus.Failed, "integer")]
    [InlineData(OutboxStatus.Failed, "long")]
    [InlineData(OutboxStatus.Pending, "untyped")]
    public async Task LegacyTrajectory_ActualSoapMigratesOnDiskBeforeSend_AckCannotLoseNewVersion_AndRetryIsIdempotent(OutboxStatus status, string legacyType)
    {
        var store = new WitsmlProjectStore();
        var ws = Create(store);
        var oldXml = LegacyPayload(ws);
        var oldDoc = XDocument.Parse(oldXml);
        foreach (var e in oldDoc.Descendants(Ns + "extensionNameValue"))
        {
            if (legacyType == "untyped" && (string?)e.Attribute("uid") != "vendor-x")
                e.Element(Ns + "dataType")?.Remove();
            else if (e.Element(Ns + "name")!.Value is "runNumber" or "qualityPct" or "crcValid")
                e.Element(Ns + "dataType")!.Value = legacyType;
        }
        oldXml = WitsmlXmlSerializer.ToXmlString(oldDoc);
        Validate(oldDoc, "generated_update_schemas", "obj_trajectory.xsd", expectValid: false);
        var deleteXml = DeletePayload(ws);

        store.EnqueueOutboxItem(ws, "delete:old-st", "trajectory", "WMLS_DeleteFromStore", deleteXml);
        store.EnqueueOutboxItem(ws, "legacy-trajectory", "trajectory", "WMLS_UpdateInStore", oldXml);
        var queued = ws.Outbox[1];
        queued.Status = status;
        queued.Version = 17;
        queued.CreatedUtc = DateTimeOffset.Parse("2026-12-20T10:00:00Z");
        queued.LastAttemptUtc = DateTimeOffset.Parse("2026-12-20T10:01:00Z");
        queued.AttemptCount = 4;
        queued.LastError = "Previous server failure";
        string id = queued.Id;
        DateTimeOffset created = queued.CreatedUtc;
        store.SaveOutbox(ws);

        ws = store.OpenProject(_root); // read a persisted queue, not merely an in-memory object
        var stale = new WitsmlProjectStore.OutboxDispatchSnapshot(id, 17, queued.DeduplicationKey,
            queued.WmlTypeIn, queued.SoapMethod, oldXml);
        var methods = new List<string>();
        string? migratedPayload = null;
        var firstHandler = new CaptureHandler((method, xml) =>
        {
            methods.Add(method);
            var persisted = store.LoadOutbox(_root);
            // Even while sending the first (different, untouched) Delete, the complete
            // migration is committed. A simulated ACK for the previous payload cannot remove it.
            var upgraded = persisted.Single(i => i.Id == id);
            Assert.Equal(18, upgraded.Version);
            Assert.Equal(created, upgraded.CreatedUtc);
            Assert.Equal(4, upgraded.AttemptCount);
            Assert.Equal(queued.LastAttemptUtc, upgraded.LastAttemptUtc);
            Assert.Equal(status, upgraded.Status);
            Assert.False(store.CompleteOutboxAttempt(ws, stale, true, string.Empty));
            if (method == "WMLS_DeleteFromStore")
            {
                Assert.Equal(deleteXml.Replace("\r\n", "\n"), xml.Replace("\r\n", "\n"));
                Validate(XDocument.Parse(xml), "generated_delete_schemas", "obj_trajectory.xsd", true);
                return 1;
            }

            var d = XDocument.Parse(xml);
            migratedPayload = upgraded.XmlIn;
            Assert.Equal(upgraded.XmlIn.Replace("\r\n", "\n"), xml.Replace("\r\n", "\n"));
            Validate(d, "generated_update_schemas", "obj_trajectory.xsd", true);
            Validate(d, "generated_write_schemas", "obj_trajectory.xsd", true);
            Assert.Equal(oldDoc.Descendants(Ns + "trajectoryStation").Select(e => (string?)e.Attribute("uid")),
                d.Descendants(Ns + "trajectoryStation").Select(e => (string?)e.Attribute("uid")));
            var oldFields = WitsmlXmlSerializer.DeserializeTrajectory(oldDoc);
            var newFields = WitsmlXmlSerializer.DeserializeTrajectory(d);
            var options = new System.Text.Json.JsonSerializerOptions
            {
                NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals
            };
            Assert.Equal(System.Text.Json.JsonSerializer.Serialize(oldFields, options),
                System.Text.Json.JsonSerializer.Serialize(newFields, options));
            Assert.Equal(oldDoc.Descendants(External + "calibration").Select(e => e.ToString()),
                d.Descendants(External + "calibration").Select(e => e.ToString()));
            Assert.True(XNode.DeepEquals(oldDoc.Descendants(Ns + "extensionNameValue").First(e =>
                (string?)e.Attribute("uid") == "vendor-x"),
                d.Descendants(Ns + "extensionNameValue").First(e => (string?)e.Attribute("uid") == "vendor-x")));
            Assert.Contains(d.DescendantNodes().OfType<XComment>(), c => c.Value == "Keep external XML comment");
            return -405; // force real failure and reopen
        });
        using (var client = new WitsmlSoapOutboxClient(firstHandler))
        {
            var first = await client.FlushOutboxAsync(ws, store, "https://offline.invalid/");
            Assert.Equal(1, first.SentCount);
            Assert.Equal(1, first.FailedCount);
            Assert.Equal(1, first.RemainingCount);
        }
        Assert.Empty(firstHandler.Errors);
        Assert.Equal(new[] { "WMLS_DeleteFromStore", "WMLS_UpdateInStore" }, methods);
        ws = store.OpenProject(_root);
        var after = Assert.Single(ws.Outbox);
        Assert.Equal(id, after.Id);
        Assert.Equal(18, after.Version);
        Assert.Equal(5, after.AttemptCount);
        Assert.Equal(OutboxStatus.Failed, after.Status);
        Assert.Equal(migratedPayload, after.XmlIn);

        using var success = new WitsmlSoapOutboxClient(new CaptureHandler((method, xml) =>
        {
            Assert.Equal("WMLS_UpdateInStore", method);
            Assert.Equal(18, Assert.Single(store.LoadOutbox(_root)).Version);
            Assert.Equal(migratedPayload!.Replace("\r\n", "\n"), xml.Replace("\r\n", "\n"));
            return 1;
        }));
        var retry = await success.FlushOutboxAsync(ws, store, "https://offline.invalid/");
        Assert.Equal(1, retry.SentCount);
        Assert.Empty(store.OpenProject(_root).Outbox);
    }

    [Fact]
    public async Task MalformedUnknownOrConflictingLegacyPayloads_AreRetainedAndNeverSent()
    {
        var store = new WitsmlProjectStore();
        var ws = Create(store);
        string valid = LegacyPayload(ws);
        var unknown = XDocument.Parse(valid);
        var unknownExt = unknown.Descendants(Ns + "extensionNameValue").First(e => (string?)e.Attribute("uid") == "vendor-x");
        unknownExt.Element(Ns + "value")!.Attribute("uom")!.Remove();
        var conflict = XDocument.Parse(valid);
        conflict.Descendants(Ns + "extensionAny").First().Add(new XElement(Png + "extension",
            new XAttribute("uid", "ext-comment"), new XAttribute("name", "comment"),
            new XAttribute("dataType", "string"), "Conflicting newer note"));

        var payloads = new Dictionary<string, string>
        {
            ["truncated"] = valid[..^21],
            ["unknown-unit"] = WitsmlXmlSerializer.ToXmlString(unknown),
            ["conflict"] = WitsmlXmlSerializer.ToXmlString(conflict),
            ["wrong-root"] = "<well />"
        };
        foreach (var pair in payloads)
            store.EnqueueOutboxItem(ws, pair.Key, "trajectory", "WMLS_UpdateInStore", pair.Value);
        store.SaveOutbox(ws);

        int sendCalls = 0;
        using var client = new WitsmlSoapOutboxClient(new CaptureHandler((method, xml) => { sendCalls++; return -405; }));
        for (int pass = 0; pass < 2; pass++)
        {
            ws = store.OpenProject(_root);
            var result = await client.FlushOutboxAsync(ws, store, "https://offline.invalid/");
            Assert.Equal(0, sendCalls);
            Assert.Equal(0, result.SentCount);
            Assert.Equal(4, result.FailedCount);
            Assert.Equal(4, result.RemainingCount);
            foreach (var item in store.LoadOutbox(_root))
            {
                Assert.Equal(payloads[item.DeduplicationKey], item.XmlIn);
                Assert.Equal(2, item.Version); // no new version on identical retry
                Assert.Equal(OutboxStatus.Failed, item.Status);
                Assert.Equal(0, item.AttemptCount);
                Assert.Contains("Миграция WITSML Outbox", item.LastError);
            }
        }
    }

    [Fact]
    public async Task LegacyMigration_AtomicWriteFailureSendsNothingAndLeavesOriginalQueue()
    {
        var store = new WitsmlProjectStore();
        var ws = Create(store);
        var old = LegacyPayload(ws);
        store.EnqueueOutboxItem(ws, "legacy", "trajectory", "WMLS_UpdateInStore", old);
        store.SaveOutbox(ws);
        string path = Path.Combine(_root, WitsmlProjectStore.OutboxFileName);
        string oldJson = File.ReadAllText(path);
        string collision = path + ".tmp";
        Directory.CreateDirectory(collision);
        int sendCalls = 0;
        using var client = new WitsmlSoapOutboxClient(new CaptureHandler((method, xml) =>
        {
            sendCalls++;
            Validate(XDocument.Parse(xml), "generated_update_schemas", "obj_trajectory.xsd", true);
            return 1;
        }));
        var failure = await client.FlushOutboxAsync(ws, store, "https://offline.invalid/");
        Assert.Equal(0, sendCalls);
        Assert.Equal(0, failure.SentCount);
        Assert.Equal(oldJson, File.ReadAllText(path));
        Assert.Equal(old, Assert.Single(ws.Outbox).XmlIn);
        Assert.Equal(1, Assert.Single(ws.Outbox).Version);

        Directory.Delete(collision);
        var success = await client.FlushOutboxAsync(ws, store, "https://offline.invalid/");
        Assert.Equal(1, success.SentCount);
        Assert.Equal(1, sendCalls);
        Assert.Empty(store.LoadOutbox(_root));
    }

    [Fact]
    public void EmptyMessages_AreAbsentUntilRealEvent_AndLegacyPlaceholderIsRemovedSafely()
    {
        var store = new WitsmlProjectStore();
        var ws = Create(store);
        var run = ws.Runs.Single();
        string path = Path.Combine(run.RunDirectory, "message_run01.xml");
        Assert.False(File.Exists(path));
        Assert.Throws<ArgumentException>(() => WitsmlXmlSerializer.SerializeMessages(ws.Well, ws.Wellbore, []));
        store.FlushMessages(ws, run);
        Assert.False(File.Exists(path));

        File.WriteAllText(path, $"<messages xmlns=\"{Ns.NamespaceName}\" version=\"1.4.1.1\" />");
        ws = store.OpenProject(_root);
        run = ws.Runs.Single();
        Assert.Empty(run.Messages);
        store.SaveRunDocuments(ws, run);
        Assert.False(File.Exists(path));

        // Do not delete unknown metadata from an existing document merely because the
        // in-memory message list is empty.
        string unfamiliar = $"<messages xmlns=\"{Ns.NamespaceName}\" version=\"1.4.1.1\"><!-- vendor annotation --></messages>";
        File.WriteAllText(path, unfamiliar);
        store.FlushMessages(ws, run);
        Assert.Equal(unfamiliar, File.ReadAllText(path));

        var real = new RunMessageRecord { Uid = "msg-first", Category = "INFO", MessageText = "First actual event" };
        store.AppendMessage(ws, run, real, flushImmediately: true);
        var doc = XDocument.Load(path);
        Validate(doc, "xsd_schemas", "obj_message.xsd", true);
        Validate(doc, "generated_write_schemas", "obj_message.xsd", true);
        var saved = Assert.Single(store.OpenProject(_root).Runs.Single().Messages);
        Assert.Equal(real.Uid, saved.Uid);
        Assert.Equal(real.MessageText, saved.MessageText);
    }

    [Fact]
    public void CorruptJsonQueue_FailsOpenInsteadOfSilentlyDiscardingFile()
    {
        var store = new WitsmlProjectStore();
        var ws = Create(store);
        string path = Path.Combine(_root, WitsmlProjectStore.OutboxFileName);
        const string broken = "[{\"Id\":\"recover-me\",\"XmlIn\":\"unfinished";
        File.WriteAllText(path, broken);
        Assert.Throws<InvalidDataException>(() => store.OpenProject(_root));
        Assert.Equal(broken, File.ReadAllText(path));
    }

    private sealed class CaptureHandler(Func<string, string, int> onRequest) : HttpMessageHandler
    {
        public List<Exception> Errors { get; } = new();
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var body = XDocument.Parse(await request.Content!.ReadAsStringAsync(token))
                .Descendants().Single(e => e.Name.LocalName == "Body").Elements().Single();
            var xml = body.Elements().Single(e => e.Name.LocalName is "XMLin" or "QueryIn").Value;
            int code;
            try { code = onRequest(body.Name.LocalName, xml); }
            catch (Exception ex) { Errors.Add(ex); throw; }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    $"<soap:Envelope xmlns:soap='http://schemas.xmlsoap.org/soap/envelope/'><soap:Body><Response><Result>{code}</Result><SuppMsgOut>fixture response</SuppMsgOut></Response></soap:Body></soap:Envelope>",
                    Encoding.UTF8, "text/xml")
            };
        }
    }

    private static void Validate(XDocument doc, string folder, string schema, bool expectValid)
    {
        string? configured = Environment.GetEnvironmentVariable("PROVODKA_WITSML_SCHEMA_ROOT");
        string? root = null;
        if (!string.IsNullOrWhiteSpace(configured))
        {
            root = Directory.Exists(Path.Combine(configured, "witsml_v1.4.1.1_data"))
                ? Path.Combine(configured, "witsml_v1.4.1.1_data") : configured;
        }
        else
        {
            for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            {
                string candidate = Path.Combine(dir.FullName, "witsml_v1.4.1.1_Schema", "witsml_v1.4.1.1_data");
                if (!Directory.Exists(candidate)) continue;
                root = candidate;
                break;
            }
        }
        Assert.True(root is not null && Directory.Exists(root), "Official WITSML XSD package missing.");
        var resolver = new LocalResolver(Directory.GetParent(Path.GetFullPath(root!))!.FullName, Path.GetFullPath(root!));
        var schemas = new XmlSchemaSet { XmlResolver = resolver };
        schemas.Add(Ns.NamespaceName, Path.Combine(root!, folder, schema));
        schemas.Compile();
        var errors = new List<string>();
        doc.Validate(schemas, (_, e) => { if (e.Severity == XmlSeverityType.Error) errors.Add(e.Message); });
        Assert.True(expectValid == (errors.Count == 0), string.Join("\n", errors));
    }

    private sealed class LocalResolver(string packageRoot, string dataRoot) : XmlUrlResolver
    {
        public override Uri ResolveUri(Uri? baseUri, string? relativeUri) =>
            relativeUri == "http://schemas.opengis.net/gml/3.2.1/coordinateReferenceSystems.xsd"
                ? new Uri(Path.Combine(dataRoot, "gml_witsml_v1.4.1_profile", "gml", "3.2.1", "gml.xsd"))
                : base.ResolveUri(baseUri, relativeUri);

        public override object? GetEntity(Uri absoluteUri, string? role, Type? ofObjectToReturn)
        {
            if (!absoluteUri.IsFile ||
                !Path.GetFullPath(absoluteUri.LocalPath).StartsWith(
                    Path.TrimEndingDirectorySeparator(packageRoot) + Path.DirectorySeparatorChar,
                    StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Outside official offline WITSML package: " + absoluteUri);
            return File.OpenRead(absoluteUri.LocalPath);
        }
    }
}
