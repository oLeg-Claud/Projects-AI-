using ProvodkaNG.Core.Models;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace ProvodkaNG.Core.Witsml;

/// <summary>
/// Strict Energistics WITSML 1.4.1.1 XML serializer / deserializer for all project documents:
/// well.xml, wellbore.xml, bharun.xml, trajectory_runXX.xml, trajectory_survey.xml,
/// log_depth_runXX.xml, log_summary_depth.xml, log_time_runXX.xml, message_runXX.xml.
/// Uses CultureInfo.InvariantCulture everywhere for decimal dot compliance.
/// </summary>
public static class WitsmlXmlSerializer
{
    public const string WitsmlVersion = "1.4.1.1";
    public static readonly XNamespace Ns = "http://www.witsml.org/schemas/1series";
    public static readonly XNamespace ExtensionAnyNs = "urn:provodka-ng:witsml:1";

    private static readonly XNamespace RunExtensionNs = "urn:provodka-ng:run:1";
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    // Official WITSML 1.4.1.1 typ_baseType.xsd abstractTimeZone pattern:
    // [Z]|([\-+](([01][0-9])|(2[0-3])):[0-5][0-9])
    private static readonly Regex TimeZonePattern =
        new(@"^(?:Z|[\-+](?:[01][0-9]|2[0-3]):[0-5][0-9])$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static bool IsValidTimeZone(string? value) =>
        !string.IsNullOrWhiteSpace(value) && TimeZonePattern.IsMatch(value.Trim());

    // -------------------------------------------------------------------------
    // well.xml
    // -------------------------------------------------------------------------
    public static XDocument SerializeWell(WellPassport well)
    {
        if (!IsValidTimeZone(well.TimeZone))
        {
            throw new InvalidOperationException(
                "Не задан или некорректен стандартный часовой пояс скважины (<timeZone>, допустим формат Z или ±HH:MM).");
        }

        string wellName = string.IsNullOrWhiteSpace(well.Name) ? "Well" : well.Name.Trim();
        var el = new XElement(Ns + "well",
            new XAttribute("uid", well.UidWell),
            new XElement(Ns + "name", wellName),
            OptStr("field", well.Field),
            OptStr("country", well.Country),
            OptStr("region", well.Region),
            new XElement(Ns + "timeZone", well.TimeZone.Trim()),
            OptStr("operator", well.OperatorName),
            new XElement(Ns + "wellheadElevation", new XAttribute("uom", "m"), Fmt(well.AltitudeM, 2)),
            new XElement(Ns + "wellLocation",
                new XAttribute("uid", "loc-1"),
                new XElement(Ns + "latitude", new XAttribute("uom", "dega"), Fmt(well.LatitudeDeg, 6)),
                new XElement(Ns + "longitude", new XAttribute("uom", "dega"), Fmt(well.LongitudeDeg, 6))),
            new XElement(Ns + "commonData",
                new XElement(Ns + "dTimCreation", Iso(well.CreatedUtc)),
                new XElement(Ns + "dTimLastChange", Iso(well.LastModifiedUtc)),
                BuildExtensionAny(ExtAny("pad", well.Pad, "string"))));

        return Wrap("wells", el);
    }

    public static WellPassport DeserializeWell(XDocument doc)
    {
        var el = doc.Root?.Element(Ns + "well") ?? throw new InvalidDataException("Missing <well> element.");
        var loc = el.Element(Ns + "wellLocation");
        var cd = el.Element(Ns + "commonData");
        string rawTimeZone = Str(el, "timeZone", string.Empty).Trim();
        return new WellPassport
        {
            UidWell = (string?)el.Attribute("uid") ?? string.Empty,
            Name = Str(el, "name", "Скважина 1"),
            Field = Str(el, "field", "Месторождение"),
            OperatorName = Str(el, "operator"),
            Country = Str(el, "country", "RU"),
            Region = Str(el, "region"),
            TimeZone = IsValidTimeZone(rawTimeZone) ? rawTimeZone : string.Empty,
            AltitudeM = Dbl(el, "wellheadElevation", 0.0),
            LatitudeDeg = loc is not null ? Dbl(loc, "latitude", 0.0) : 0.0,
            LongitudeDeg = loc is not null ? Dbl(loc, "longitude", 0.0) : 0.0,
            Pad = ReadExt(cd, "pad", "Куст 1"),
            CreatedUtc = ParseIso(cd?.Element(Ns + "dTimCreation")?.Value) ?? DateTimeOffset.UtcNow,
            LastModifiedUtc = ParseIso(cd?.Element(Ns + "dTimLastChange")?.Value) ?? DateTimeOffset.UtcNow
        };
    }

    // -------------------------------------------------------------------------
    // wellbore.xml
    // -------------------------------------------------------------------------
    public static XDocument SerializeWellbore(WellborePassport wb, string wellName)
    {
        var el = new XElement(Ns + "wellbore",
            new XAttribute("uidWell", wb.UidWell),
            new XAttribute("uid", wb.UidWellbore),
            new XElement(Ns + "nameWell", string.IsNullOrWhiteSpace(wellName) ? "Well" : wellName.Trim()),
            new XElement(Ns + "name", string.IsNullOrWhiteSpace(wb.Name) ? "Wellbore" : wb.Name.Trim()),
            OptStr("statusWellbore", wb.Status),
            OptStr("typeWellbore", wb.WellboreType),
            new XElement(Ns + "mdKickoff", new XAttribute("uom", "m"), Fmt(wb.KickoffMdM, 2)),
            new XElement(Ns + "mdPlanned", new XAttribute("uom", "m"), Fmt(wb.PlannedMdM, 2)),
            new XElement(Ns + "commonData",
                new XElement(Ns + "dTimLastChange", Iso(wb.LastModifiedUtc)),
                ExtMeasure("refHopNt", Fmt(wb.RefHopNt, 2), "nT", "double"),
                ExtMeasure("refDipDeg", Fmt(wb.RefDipDeg, 3), "dega", "double"),
                ExtMeasure("refDecDeg", Fmt(wb.RefDecDeg, 3), "dega", "double"),
                ExtMeasure("meridianConvergenceDeg", Fmt(wb.MeridianConvergenceDeg, 3), "dega", "double"),
                ExtMeasure("refGravityG", Fmt(wb.RefGravityG, 4), "gn", "double"),
                ExtMeasure("refAzOpDeg", Fmt(wb.RefAzOpDeg, 2), "dega", "double"),
                wb.HasTieIn ? ExtMeasure("hasTieIn", "1", "unitless", "double") : null,
                wb.HasTieIn ? ExtMeasure("tieInMdM", Fmt(wb.TieInMdM, 2), "m", "double") : null,
                wb.HasTieIn ? ExtMeasure("tieInIncDeg", Fmt(wb.TieInInclinationDeg, 3), "dega", "double") : null,
                wb.HasTieIn ? ExtMeasure("tieInAzDeg", Fmt(wb.TieInAzimuthTrueDeg, 3), "dega", "double") : null,
                wb.HasTieIn ? ExtMeasure("tieInTvdM", Fmt(wb.TieInTvdM, 2), "m", "double") : null,
                wb.HasTieIn ? ExtMeasure("tieInNorthM", Fmt(wb.TieInNorthM, 2), "m", "double") : null,
                wb.HasTieIn ? ExtMeasure("tieInEastM", Fmt(wb.TieInEastM, 2), "m", "double") : null));

        return Wrap("wellbores", el);
    }

    public static WellborePassport DeserializeWellbore(XDocument doc)
    {
        var el = doc.Root?.Element(Ns + "wellbore") ?? throw new InvalidDataException("Missing <wellbore> element.");
        var cd = el.Element(Ns + "commonData");
        return new WellborePassport
        {
            UidWell = (string?)el.Attribute("uidWell") ?? string.Empty,
            UidWellbore = (string?)el.Attribute("uid") ?? string.Empty,
            Name = Str(el, "name", "Ствол 1"),
            Status = Str(el, "statusWellbore", "active"),
            WellboreType = Str(el, "typeWellbore", "initial"),
            KickoffMdM = Dbl(el, "mdKickoff", 0.0),
            PlannedMdM = Dbl(el, "mdPlanned", 3000.0),
            RefHopNt = ParseDbl(ReadExt(cd, "refHopNt", "46500"), 46500.0),
            RefDipDeg = ParseDbl(ReadExt(cd, "refDipDeg", "71"), 71.0),
            RefDecDeg = ParseDbl(ReadExt(cd, "refDecDeg", "0"), 0.0),
            MeridianConvergenceDeg = ParseDbl(ReadExt(cd, "meridianConvergenceDeg", "0"), 0.0),
            RefGravityG = ParseDbl(ReadExt(cd, "refGravityG", "1"), 1.0),
            RefAzOpDeg = ParseDbl(ReadExt(cd, "refAzOpDeg", "0"), 0.0),
            HasTieIn = ReadExt(cd, "hasTieIn", "0") is "1" or "true" or "True",
            TieInMdM = ParseDbl(ReadExt(cd, "tieInMdM", "0"), 0.0),
            TieInInclinationDeg = ParseDbl(ReadExt(cd, "tieInIncDeg", "0"), 0.0),
            TieInAzimuthTrueDeg = ParseDbl(ReadExt(cd, "tieInAzDeg", "0"), 0.0),
            TieInTvdM = ParseDbl(ReadExt(cd, "tieInTvdM", "0"), 0.0),
            TieInNorthM = ParseDbl(ReadExt(cd, "tieInNorthM", "0"), 0.0),
            TieInEastM = ParseDbl(ReadExt(cd, "tieInEastM", "0"), 0.0),
            LastModifiedUtc = ParseIso(cd?.Element(Ns + "dTimLastChange")?.Value) ?? DateTimeOffset.UtcNow
        };
    }

    // -------------------------------------------------------------------------
    // bharun.xml (BhaRun + Tubular sensor offsets)
    // -------------------------------------------------------------------------
    public static XDocument SerializeBhaRun(BhaRunPassport bha, string wellName, string wellboreName)
    {
        var bhaEl = new XElement(Ns + "bhaRun",
            new XAttribute("uidWell", bha.UidWell),
            new XAttribute("uidWellbore", bha.UidWellbore),
            new XAttribute("uid", bha.UidBhaRun),
            new XElement(Ns + "nameWell", wellName),
            new XElement(Ns + "nameWellbore", wellboreName),
            new XElement(Ns + "name", bha.Name),
            new XElement(Ns + "tubular",
                new XAttribute("uidRef", bha.UidTubular),
                bha.BhaDescription),
            new XElement(Ns + "dTimStart", Iso(bha.StartTimeUtc)),
            bha.EndTimeUtc.HasValue ? new XElement(Ns + "dTimStop", Iso(bha.EndTimeUtc.Value)) : null,
            new XElement(Ns + "numBitRun", bha.RunNumber.ToString(Inv)),
            OptStr("reasonTrip", bha.ReasonTrip),
            new XElement(Ns + "customData",
                new XElement(RunExtensionNs + "toolfaceOffsetDeg",
                    new XAttribute(XNamespace.Xmlns + "png", RunExtensionNs.NamespaceName),
                    new XAttribute("uom", "dega"), bha.ToolfaceOffsetDeg.ToString("R", Inv)),
                new XElement(RunExtensionNs + "dlsWarnDegPer30m",
                    new XAttribute(XNamespace.Xmlns + "png", RunExtensionNs.NamespaceName),
                    new XAttribute("uom", "dega/30m"), Fmt(bha.DlsWarnDegPer30m, 2)),
                new XElement(RunExtensionNs + "dlsCriticalDegPer30m",
                    new XAttribute(XNamespace.Xmlns + "png", RunExtensionNs.NamespaceName),
                    new XAttribute("uom", "dega/30m"), Fmt(bha.DlsCriticalDegPer30m, 2)),
                new XElement(Ns + "bitDiameterMm", Fmt(bha.BitDiameterMm, 2)),
                new XElement(Ns + "startMdM", Fmt(bha.StartMdM, 2)),
                new XElement(Ns + "endMdM", Fmt(bha.EndMdM, 2)),
                new XElement(Ns + "tubularSensorOffsets",
                    new XElement(Ns + "sensor",
                        new XAttribute("uid", "mkonec_zts"),
                        new XElement(Ns + "typeMeasurement", "directional"),
                        new XElement(Ns + "offsetBot", new XAttribute("uom", "m"), Fmt(bha.Offsets.MkonecZtsM, 3))),
                    new XElement(Ns + "sensor",
                        new XAttribute("uid", "mkonec_gkzts"),
                        new XElement(Ns + "typeMeasurement", "gamma ray"),
                        new XElement(Ns + "offsetBot", new XAttribute("uom", "m"), Fmt(bha.Offsets.MkonecGkZtsM, 3))),
                    new XElement(Ns + "sensor",
                        new XAttribute("uid", "mkonec_ndm"),
                        new XElement(Ns + "typeMeasurement", "near-bit MWD"),
                        new XElement(Ns + "offsetBot", new XAttribute("uom", "m"), Fmt(bha.Offsets.MkonecNdmM, 3))))));

        return Wrap("bhaRuns", bhaEl);
    }

    private static double ReadToolfaceOffset(XElement? custom)
    {
        var fields = custom?.Elements(RunExtensionNs + "toolfaceOffsetDeg").ToArray();
        if (fields is not { Length: > 0 }) return 0.0; // compatibility with unshifted historical runs
        if (fields.Length != 1 || (string?)fields[0].Attribute("uom") != "dega" ||
            !double.TryParse(fields[0].Value, NumberStyles.Float, Inv, out double offset) || !double.IsFinite(offset))
            throw new InvalidDataException("Некорректный сдвиг метки отклонителя в bharun.xml.");
        return offset;
    }

    public static BhaRunPassport DeserializeBhaRun(XDocument doc)
    {
        var el = doc.Root?.Element(Ns + "bhaRun") ?? throw new InvalidDataException("Missing <bhaRun> element.");
        var tub = el.Element(Ns + "tubular");
        var custom = el.Element(Ns + "customData");
        var offsets = new SensorOffsets();

        var sensorsEl = custom?.Element(Ns + "tubularSensorOffsets");
        if (sensorsEl is not null)
        {
            foreach (var s in sensorsEl.Elements(Ns + "sensor"))
            {
                string uid = (string?)s.Attribute("uid") ?? string.Empty;
                double val = Dbl(s, "offsetBot", 0.0);
                switch (uid)
                {
                    case "mkonec_zts": offsets.MkonecZtsM = val; break;
                    case "mkonec_gkzts": offsets.MkonecGkZtsM = val; break;
                    case "mkonec_ndm": offsets.MkonecNdmM = val; break;
                }
            }
        }

        return new BhaRunPassport
        {
            UidWell = (string?)el.Attribute("uidWell") ?? string.Empty,
            UidWellbore = (string?)el.Attribute("uidWellbore") ?? string.Empty,
            UidBhaRun = (string?)el.Attribute("uid") ?? string.Empty,
            UidTubular = (string?)tub?.Attribute("uidRef") ?? string.Empty,
            RunNumber = Int(el, "numBitRun", 1),
            Name = Str(el, "name", "Рейс 01"),
            ReasonTrip = Str(el, "reasonTrip", "Бурение"),
            BhaDescription = tub?.Value ?? "КНБК ЗТС + НДМ",
            ToolfaceOffsetDeg = ReadToolfaceOffset(custom),
            BitDiameterMm = custom is not null ? Dbl(custom, "bitDiameterMm", 215.9) : 215.9,
            StartMdM = custom is not null ? Dbl(custom, "startMdM", 0.0) : 0.0,
            EndMdM = custom is not null ? Dbl(custom, "endMdM", 0.0) : 0.0,
            StartTimeUtc = ParseIso(el.Element(Ns + "dTimStart")?.Value) ?? DateTimeOffset.UtcNow,
            EndTimeUtc = ParseIso(el.Element(Ns + "dTimStop")?.Value),
            Offsets = offsets,
            DlsWarnDegPer30m = ParseDbl(custom?.Element(RunExtensionNs + "dlsWarnDegPer30m")?.Value, 2.0),
            DlsCriticalDegPer30m = ParseDbl(custom?.Element(RunExtensionNs + "dlsCriticalDegPer30m")?.Value, 3.5)
        };
    }

    // -------------------------------------------------------------------------
    // trajectory_runXX.xml and trajectory_survey.xml
    // -------------------------------------------------------------------------
    public static XDocument SerializeTrajectory(
        WellPassport well,
        WellborePassport wellbore,
        string uidTrajectory,
        string trajectoryName,
        IReadOnlyList<TrajectoryStationRecord> stations)
    {
        var computed = TrajectoryCalculator.ComputeMinimumCurvature(stations, wellbore.RefAzOpDeg, wellbore.ToTieIn());
        var computedByUid = computed.ToDictionary(c => c.Station.Uid, StringComparer.Ordinal);

        var ordered = stations.OrderBy(s => s.MdM).ThenBy(s => s.TimestampUtc).ToList();
        double mdMin = ordered.Count > 0 ? ordered[0].MdM : 0.0;
        double mdMax = ordered.Count > 0 ? ordered[^1].MdM : 0.0;

        var trajEl = new XElement(Ns + "trajectory",
            new XAttribute("uidWell", well.UidWell),
            new XAttribute("uidWellbore", wellbore.UidWellbore),
            new XAttribute("uid", uidTrajectory),
            new XElement(Ns + "nameWell", well.Name),
            new XElement(Ns + "nameWellbore", wellbore.Name),
            new XElement(Ns + "name", trajectoryName),
            new XElement(Ns + "mdMn", new XAttribute("uom", "m"), Fmt(mdMin, 2)),
            new XElement(Ns + "mdMx", new XAttribute("uom", "m"), Fmt(mdMax, 2)),
            new XElement(Ns + "magDeclUsed", new XAttribute("uom", "dega"), Fmt(wellbore.RefDecDeg, 3)),
            new XElement(Ns + "gridCorUsed", new XAttribute("uom", "dega"), Fmt(wellbore.MeridianConvergenceDeg, 3)),
            new XElement(Ns + "aziRef", "true north"));

        foreach (var st in ordered)
        {
            computedByUid.TryGetValue(st.Uid, out var calc);
            var stEl = new XElement(Ns + "trajectoryStation",
                new XAttribute("uid", st.Uid),
                new XElement(Ns + "dTimStn", Iso(st.TimestampUtc)),
                new XElement(Ns + "typeTrajStation", "magnetic MWD"),
                new XElement(Ns + "md", new XAttribute("uom", "m"), Fmt(st.MdM, 2)),
                new XElement(Ns + "tvd", new XAttribute("uom", "m"), Fmt(calc?.TvdM ?? 0.0, 2)),
                new XElement(Ns + "incl", new XAttribute("uom", "dega"), Fmt(st.InclinationDeg, 2)),
                new XElement(Ns + "azi", new XAttribute("uom", "dega"), Fmt(st.AzimuthTrueDeg, 2)),
                ToolfaceCorrection.IsMeasured(st.OtkStaticDeg) ? new XElement(Ns + "mtf", new XAttribute("uom", "dega"), Fmt(ToolfaceCorrection.Rounded(st.OtkStaticDeg, 2), 2)) : null,
                new XElement(Ns + "dispNs", new XAttribute("uom", "m"), Fmt(calc?.NorthM ?? 0.0, 2)),
                new XElement(Ns + "dispEw", new XAttribute("uom", "m"), Fmt(calc?.EastM ?? 0.0, 2)),
                new XElement(Ns + "vertSect", new XAttribute("uom", "m"), Fmt(calc?.VerticalSectionM ?? 0.0, 2)),
                new XElement(Ns + "dls", new XAttribute("uom", "dega/30m"), Fmt(calc?.DoglegDegPer30M ?? 0.0, 3)),
                new XElement(Ns + "statusTrajStation", st.IsApproved ? "position" : "rejected"),
                new XElement(Ns + "rawData",
                    new XElement(Ns + "gravAxialRaw", new XAttribute("uom", "gn"), Fmt(st.Gz, 4)),
                    new XElement(Ns + "gravTran1Raw", new XAttribute("uom", "gn"), Fmt(st.Gx, 4)),
                    new XElement(Ns + "gravTran2Raw", new XAttribute("uom", "gn"), Fmt(st.Gy, 4)),
                    new XElement(Ns + "magAxialRaw", new XAttribute("uom", "nT"), Fmt(st.Hz, 1)),
                    new XElement(Ns + "magTran1Raw", new XAttribute("uom", "nT"), Fmt(st.Hx, 1)),
                    new XElement(Ns + "magTran2Raw", new XAttribute("uom", "nT"), Fmt(st.Hy, 1))),
                new XElement(Ns + "commonData",
                    BuildExtensionAny(
                        ExtAny("runNumber", st.RunNumber.ToString(Inv), "double"),
                        ExtAny("uidBhaRun", st.UidBhaRun, "string"),
                        ExtAny("crcValid", st.CrcValid.ToString(Inv), "double"),
                        ExtAny("approved", st.IsApproved ? "1" : "0", "string"),
                        ExtAny("comment", st.Comment, "string")),
                    ExtMeasure("bitMdM", Fmt(st.BitMdM, 2), "m", "double"),
                    ExtMeasure("aziMagDeg", Fmt(st.AzimuthMagDeg, 2), "dega", "double"),
                    ExtMeasure("aziRawDeg", Fmt(st.AzimuthRawDeg, 2), "dega", "double"),
                    ExtMeasure("zuNdmDeg", double.IsNaN(st.ZuNdmDeg) ? "" : Fmt(st.ZuNdmDeg, 2), "dega", "double"),
                    ExtMeasure("gTotalG", Fmt(st.GTotal, 4), "gn", "double"),
                    ExtMeasure("hTotalNt", Fmt(st.HTotal, 1), "nT", "double"),
                    ExtMeasure("dipCalcDeg", Fmt(st.DipCalcDeg, 2), "dega", "double"),
                    ExtMeasure("refHopNt", Fmt(st.RefHopNt, 1), "nT", "double"),
                    ExtMeasure("refGravityG", Fmt(st.RefGravityG, 4), "gn", "double"),
                    ExtMeasure("qualityPct", st.QualityPct.ToString(Inv), "%", "double")));

            trajEl.Add(stEl);
        }

        return Wrap("trajectorys", trajEl);
    }

    public static List<TrajectoryStationRecord> DeserializeTrajectory(XDocument doc)
    {
        var traj = doc.Root?.Element(Ns + "trajectory");
        var list = new List<TrajectoryStationRecord>();
        if (traj is null) return list;

        foreach (var st in traj.Elements(Ns + "trajectoryStation"))
        {
            var raw = st.Element(Ns + "rawData");
            var cd = st.Element(Ns + "commonData");
            string zuNdmStr = ReadExt(cd, "zuNdmDeg", "");
            double zuNdm = string.IsNullOrWhiteSpace(zuNdmStr) ? double.NaN : ParseDbl(zuNdmStr, double.NaN);
            string approvedExt = ReadExt(cd, "approved", "");
            bool approved = !string.IsNullOrEmpty(approvedExt)
                ? approvedExt == "1"
                : !string.Equals(Str(st, "statusTrajStation", "position"), "rejected", StringComparison.OrdinalIgnoreCase);

            double gx = raw is not null ? Dbl(raw, "gravTran1Raw", 0.0) : 0.0;
            double gy = raw is not null ? Dbl(raw, "gravTran2Raw", 0.0) : 0.0;
            double gz = raw is not null ? Dbl(raw, "gravAxialRaw", 0.0) : 0.0;
            double hx = raw is not null ? Dbl(raw, "magTran1Raw", 0.0) : 0.0;
            double hy = raw is not null ? Dbl(raw, "magTran2Raw", 0.0) : 0.0;
            double hz = raw is not null ? Dbl(raw, "magAxialRaw", 0.0) : 0.0;

            // Backward-compatible read: prefer explicit extensionNameValue fields; fall back to
            // legacy *Uncert elements ONLY when ProvodkaNG-authored extension markers are present
            // so external WITSML uncertainty values are never misinterpreted as measured field totals.
            bool isLegacyOwnDoc = !string.IsNullOrEmpty(ReadExt(cd, "uidBhaRun"))
                               || !string.IsNullOrEmpty(ReadExt(cd, "aziRawDeg"))
                               || !string.IsNullOrEmpty(ReadExt(cd, "refHopNt"));
            string gTotExt = ReadExt(cd, "gTotalG", "");
            string hTotExt = ReadExt(cd, "hTotalNt", "");
            string dipExt = ReadExt(cd, "dipCalcDeg", "");

            double rawG = Math.Sqrt(gx * gx + gy * gy + gz * gz);
            double rawH = Math.Sqrt(hx * hx + hy * hy + hz * hz);
            double gTotal = !string.IsNullOrWhiteSpace(gTotExt)
                ? ParseDbl(gTotExt, 1.0)
                : isLegacyOwnDoc ? Dbl(st, "gravTotalUncert", rawG > 0.0 ? rawG : 1.0)
                : (rawG > 0.0 ? rawG : 1.0);
            double hTotal = !string.IsNullOrWhiteSpace(hTotExt)
                ? ParseDbl(hTotExt, 0.0)
                : isLegacyOwnDoc ? Dbl(st, "magTotalUncert", rawH)
                : rawH;
            double dipCalc = !string.IsNullOrWhiteSpace(dipExt)
                ? ParseDbl(dipExt, 0.0)
                : isLegacyOwnDoc ? Dbl(st, "dipAngleUncert", 0.0)
                : 0.0;

            list.Add(new TrajectoryStationRecord
            {
                Uid = (string?)st.Attribute("uid") ?? Guid.NewGuid().ToString("N")[..12],
                TimestampUtc = ParseIso(st.Element(Ns + "dTimStn")?.Value) ?? DateTimeOffset.UtcNow,
                MdM = Dbl(st, "md", 0.0),
                InclinationDeg = Dbl(st, "incl", 0.0),
                AzimuthTrueDeg = Dbl(st, "azi", 0.0),
                OtkStaticDeg = Dbl(st, "mtf", double.NaN),
                GTotal = gTotal,
                HTotal = hTotal,
                DipCalcDeg = dipCalc,
                Gx = gx,
                Gy = gy,
                Gz = gz,
                Hx = hx,
                Hy = hy,
                Hz = hz,
                RunNumber = ParseInt(ReadExt(cd, "runNumber", "1"), 1),
                UidBhaRun = ReadExt(cd, "uidBhaRun"),
                BitMdM = ParseDbl(ReadExt(cd, "bitMdM", Fmt(Dbl(st, "md", 0.0), 2)), Dbl(st, "md", 0.0)),
                AzimuthMagDeg = ParseDbl(ReadExt(cd, "aziMagDeg", Fmt(Dbl(st, "azi", 0.0), 2)), Dbl(st, "azi", 0.0)),
                AzimuthRawDeg = ParseDbl(ReadExt(cd, "aziRawDeg", Fmt(Dbl(st, "azi", 0.0), 2)), Dbl(st, "azi", 0.0)),
                ZuNdmDeg = zuNdm,
                RefHopNt = ParseDbl(ReadExt(cd, "refHopNt", "46500"), 46500.0),
                RefGravityG = ParseDbl(ReadExt(cd, "refGravityG", "1"), 1.0),
                QualityPct = ParseInt(ReadExt(cd, "qualityPct", "100"), 100),
                CrcValid = ParseInt(ReadExt(cd, "crcValid", "1"), 1),
                IsApproved = approved,
                Comment = ReadExt(cd, "comment")
            });
        }

        return list;
    }

    // -------------------------------------------------------------------------
    // log_depth_runXX.xml and log_summary_depth.xml
    // -------------------------------------------------------------------------
    private static readonly (string Mnemonic, string Unit, string Desc)[] DepthCurves =
    [
        ("DEPTH", "m", "Measured depth (ZTS sensor)"),
        ("BIT_MD", "m", "Bit measured depth"),
        ("BH_MD", "m", "Bottom-hole measured depth"),
        ("GK_MD", "m", "Gamma-ray sensor measured depth"),
        ("NDM_MD", "m", "Near-bit module measured depth"),
        ("ZENIT_ZTS", "dega", "Inclination ZTS"),
        ("AZmag_ZTS", "dega", "Magnetic azimuth ZTS"),
        ("AZist_ZTS", "dega", "True azimuth ZTS"),
        ("OTK_ZTS", "dega", "Toolface ZTS"),
        ("GK_ZTS", "uR/hr", "Gamma ray ZTS"),
        ("TEMP_ZTS", "degC", "Temperature ZTS"),
        ("RPM_ZTS", "rpm", "RPM ZTS"),
        ("VIBR_ZTS", "unitless", "Vibration ZTS"),
        ("ZENIT_NDM", "dega", "Inclination NDM"),
        ("GK_UP_NDM", "uR/hr", "Upper gamma ray NDM"),
        ("GK_DN_NDM", "uR/hr", "Lower gamma ray NDM"),
        ("WOB_NDM", "t", "Weight on bit NDM"),
        ("TRQ_NDM", "kN.m", "Torque NDM"),
        ("PRESS_NDM", "MPa", "Annular/internal pressure NDM"),
        ("RUN_NO", "unitless", "BHA run number"),
        ("TIME_UTC", "", "Timestamp ISO-8601"),
        ("VIBR_BAT_STATUS", "", "BAT vibration status")
    ];

    public static XDocument SerializeDepthLog(
        WellPassport well,
        WellborePassport wellbore,
        string uidLog,
        string logName,
        IReadOnlyList<DepthLogRecord> rows)
    {
        var ordered = rows.OrderBy(r => r.MdM).ThenBy(r => r.TimestampUtc).ToList();
        double startIdx = ordered.Count > 0 ? ordered[0].MdM : 0.0;
        double endIdx = ordered.Count > 0 ? ordered[^1].MdM : 0.0;

        var logEl = new XElement(Ns + "log",
            new XAttribute("uidWell", well.UidWell),
            new XAttribute("uidWellbore", wellbore.UidWellbore),
            new XAttribute("uid", uidLog),
            new XElement(Ns + "nameWell", well.Name),
            new XElement(Ns + "nameWellbore", wellbore.Name),
            new XElement(Ns + "name", logName),
            new XElement(Ns + "indexType", "measured depth"),
            new XElement(Ns + "startIndex", new XAttribute("uom", "m"), Fmt(startIdx, 2)),
            new XElement(Ns + "endIndex", new XAttribute("uom", "m"), Fmt(endIdx, 2)),
            new XElement(Ns + "direction", "increasing"),
            new XElement(Ns + "indexCurve", "DEPTH"),
            new XElement(Ns + "nullValue", "-9999.000"));

        foreach (var c in DepthCurves)
        {
            logEl.Add(new XElement(Ns + "logCurveInfo",
                new XAttribute("uid", c.Mnemonic),
                new XElement(Ns + "mnemonic", c.Mnemonic),
                !string.IsNullOrEmpty(c.Unit) ? new XElement(Ns + "unit", c.Unit) : null,
                new XElement(Ns + "curveDescription", c.Desc),
                new XElement(Ns + "typeLogData", c.Mnemonic == "TIME_UTC" ? "date time" : c.Mnemonic == "VIBR_BAT_STATUS" ? "string" : "double")));
        }

        var logDataEl = new XElement(Ns + "logData",
            new XElement(Ns + "mnemonicList", string.Join(",", DepthCurves.Select(c => c.Mnemonic))),
            new XElement(Ns + "unitList", string.Join(",", DepthCurves.Select(c => c.Unit))));

        foreach (var r in ordered)
        {
            string line = string.Join(",",
                FmtOpt(r.MdM, 2),
                FmtOpt(r.BitMdM, 2),
                FmtOpt(r.BottomHoleMdM, 2),
                FmtOpt(r.GkZtsMdM, 2),
                FmtOpt(r.NdmMdM, 2),
                FmtOpt(r.ZuZtsDeg, 2),
                FmtOpt(r.AzMagZtsDeg, 2),
                FmtOpt(r.AzTrueZtsDeg, 2),
                FmtOpt(ToolfaceCorrection.Rounded(r.OtkZtsDeg, 2), 2),
                FmtOpt(r.GkZts, 2),
                FmtOpt(r.TempZtsC, 1),
                FmtOpt(r.RpmZts, 0),
                FmtOpt(r.VibrZts, 0),
                FmtOpt(r.ZuNdmDeg, 2),
                FmtOpt(r.GkUpNdm, 2),
                FmtOpt(r.GkDnNdm, 2),
                FmtOpt(r.WobNdm, 2),
                FmtOpt(r.TorqueNdm, 2),
                FmtOpt(r.PressNdm, 2),
                r.RunNumber.ToString(Inv),
                Iso(r.TimestampUtc),
                BatTelemetry.StatusText(r.VibrStatus));

            logDataEl.Add(new XElement(Ns + "data", line));
        }

        logEl.Add(logDataEl);
        return Wrap("logs", logEl);
    }

    public static List<DepthLogRecord> DeserializeDepthLog(XDocument doc)
    {
        var list = new List<DepthLogRecord>();
        var dataEl = doc.Root?.Element(Ns + "log")?.Element(Ns + "logData");
        if (dataEl is null) return list;

        foreach (var rowEl in dataEl.Elements(Ns + "data"))
        {
            var p = rowEl.Value.Split(',');
            if (p.Length < 10) continue;

            list.Add(new DepthLogRecord
            {
                MdM = ParseDbl(p[0], 0.0),
                BitMdM = ParseDbl(p[1], 0.0),
                BottomHoleMdM = ParseDbl(p[2], 0.0),
                GkZtsMdM = ParseDbl(p[3], 0.0),
                NdmMdM = ParseDbl(p[4], 0.0),
                ZuZtsDeg = ParseOptDbl(p[5]),
                AzMagZtsDeg = ParseOptDbl(p[6]),
                AzTrueZtsDeg = ParseOptDbl(p[7]),
                OtkZtsDeg = ParseOptDbl(p[8]),
                GkZts = ParseOptDbl(p[9]),
                TempZtsC = p.Length > 10 ? ParseOptDbl(p[10]) : double.NaN,
                RpmZts = p.Length > 11 ? ParseOptDbl(p[11]) : double.NaN,
                VibrZts = p.Length > 12 ? ParseOptDbl(p[12]) : double.NaN,
                VibrStatus = ReadBatStatus(dataEl, p, "VIBR_BAT_STATUS",
                    BatTelemetry.Vibration(p.Length > 12 ? ParseOptDbl(p[12]) : double.NaN).Status),
                ZuNdmDeg = p.Length > 13 ? ParseOptDbl(p[13]) : double.NaN,
                GkUpNdm = p.Length > 14 ? ParseOptDbl(p[14]) : double.NaN,
                GkDnNdm = p.Length > 15 ? ParseOptDbl(p[15]) : double.NaN,
                WobNdm = p.Length > 16 ? ParseOptDbl(p[16]) : double.NaN,
                TorqueNdm = p.Length > 17 ? ParseOptDbl(p[17]) : double.NaN,
                PressNdm = p.Length > 18 ? ParseOptDbl(p[18]) : double.NaN,
                RunNumber = p.Length > 19 ? ParseInt(p[19], 1) : 1,
                TimestampUtc = p.Length > 20 ? (ParseIso(p[20]) ?? DateTimeOffset.UtcNow) : DateTimeOffset.UtcNow
            });
        }

        return list;
    }

    // -------------------------------------------------------------------------
    // log_time_runXX.xml
    // -------------------------------------------------------------------------
    private static readonly (string Mnemonic, string Unit)[] TimeCurves =
    [
        ("TIME", ""),
        ("FRAME", "unitless"),
        ("STATIC", "unitless"),
        ("BIT_MD", "m"),
        ("BH_MD", "m"),
        ("ZENIT_ZTS", "dega"),
        ("AZist_ZTS", "dega"),
        ("OTK_ZTS", "dega"),
        ("GK_ZTS", "uR/hr"),
        ("TEMP_ZTS", "degC"),
        ("VOLT_ZTS", "V"),
        ("RPM_ZTS", "rpm"),
        ("VIBR_ZTS", "unitless"),
        ("BATT_PCT", "%"),
        ("SYNC_PCT", "%"),
        ("ZENIT_NDM", "dega"),
        ("GK_UP_NDM", "uR/hr"),
        ("GK_DN_NDM", "uR/hr"),
        ("VIBR_BAT_STATUS", ""),
        ("BATT_STATUS", "")
    ];

    public static XDocument SerializeTimeLog(
        WellPassport well,
        WellborePassport wellbore,
        string uidLog,
        string logName,
        IReadOnlyList<TimeLogRecord> rows)
    {
        var logEl = new XElement(Ns + "log",
            new XAttribute("uidWell", well.UidWell),
            new XAttribute("uidWellbore", wellbore.UidWellbore),
            new XAttribute("uid", uidLog),
            new XElement(Ns + "nameWell", well.Name),
            new XElement(Ns + "nameWellbore", wellbore.Name),
            new XElement(Ns + "name", logName),
            new XElement(Ns + "indexType", "date time"),
            rows.Count > 0 ? new XElement(Ns + "startDateTimeIndex", Iso(rows[0].TimestampUtc)) : null,
            rows.Count > 0 ? new XElement(Ns + "endDateTimeIndex", Iso(rows[^1].TimestampUtc)) : null,
            new XElement(Ns + "direction", "increasing"),
            new XElement(Ns + "indexCurve", "TIME"),
            new XElement(Ns + "nullValue", "-9999.000"));

        bool hasWits = rows.Any(r => r.DepthReceivedUtc.HasValue);
        (string Mnemonic, string Unit)[] curves = hasWits
            ? [.. TimeCurves, ("GTI_UTC", ""), ("DEPTH_RX_UTC", ""), ("DEPTH_PC_UTC", "")]
            : TimeCurves;
        static string Stamp(DateTimeOffset? stamp) =>
            stamp?.UtcDateTime.ToString("O", Inv) ?? "-9999.000";

        foreach (var c in curves)
        {
            logEl.Add(new XElement(Ns + "logCurveInfo",
                new XAttribute("uid", c.Mnemonic),
                new XElement(Ns + "mnemonic", c.Mnemonic),
                !string.IsNullOrEmpty(c.Unit) ? new XElement(Ns + "unit", c.Unit) : null,
                new XElement(Ns + "typeLogData", c.Mnemonic is "TIME" or "GTI_UTC" or "DEPTH_RX_UTC" or "DEPTH_PC_UTC" ? "date time" : c.Mnemonic is "VIBR_BAT_STATUS" or "BATT_STATUS" ? "string" : "double")));
        }

        var logDataEl = new XElement(Ns + "logData",
            new XElement(Ns + "mnemonicList", string.Join(",", curves.Select(c => c.Mnemonic))),
            new XElement(Ns + "unitList", string.Join(",", curves.Select(c => c.Unit))));

        foreach (var r in rows)
        {
            string line = string.Join(",",
                Iso(r.TimestampUtc),
                r.FrameNumber.ToString(Inv),
                r.IsStaticMode ? "1" : "0",
                FmtOpt(r.BitMdM, 2),
                FmtOpt(r.BottomHoleMdM, 2),
                FmtOpt(r.ZuZtsDeg, 2),
                FmtOpt(r.AzTrueZtsDeg, 2),
                FmtOpt(ToolfaceCorrection.Rounded(r.OtkDeg, 2), 2),
                FmtOpt(r.GkZts, 2),
                FmtOpt(r.TempZtsC, 1),
                FmtOpt(r.VoltZts, 2),
                FmtOpt(r.RpmZts, 0),
                FmtOpt(r.VibrZts, 0),
                FmtOpt(r.BatteryPct, 0),
                r.SyncCorrPct.ToString(Inv),
                FmtOpt(r.ZuNdmDeg, 2),
                FmtOpt(r.GkUpNdm, 2),
                FmtOpt(r.GkDnNdm, 2),
                BatTelemetry.StatusText(r.VibrStatus),
                BatTelemetry.StatusText(r.BatteryStatus));

            if (hasWits)
                line += $",{Stamp(r.GtiTimestampUtc)},{Stamp(r.DepthReceivedUtc)},{Stamp(r.DepthTimeUtc)}";
            logDataEl.Add(new XElement(Ns + "data", line));
        }

        logEl.Add(logDataEl);
        return Wrap("logs", logEl);
    }

    public static List<TimeLogRecord> DeserializeTimeLog(XDocument doc)
    {
        var list = new List<TimeLogRecord>();
        var dataEl = doc.Root?.Element(Ns + "log")?.Element(Ns + "logData");
        if (dataEl is null) return list;

        var names = dataEl.Element(Ns + "mnemonicList")?.Value.Split(',') ?? [];
        DateTimeOffset? ReadStamp(string[] fields, string name)
        {
            int index = Array.IndexOf(names, name);
            return index >= 0 && index < fields.Length ? ParseIso(fields[index]) : null;
        }
        foreach (var rowEl in dataEl.Elements(Ns + "data"))
        {
            var p = rowEl.Value.Split(',');
            if (p.Length < 15) continue;

            list.Add(new TimeLogRecord
            {
                TimestampUtc = ParseIso(p[0]) ?? DateTimeOffset.UtcNow,
                GtiTimestampUtc = ReadStamp(p, "GTI_UTC"),
                DepthReceivedUtc = ReadStamp(p, "DEPTH_RX_UTC"),
                DepthTimeUtc = ReadStamp(p, "DEPTH_PC_UTC"),
                FrameNumber = ParseInt(p[1], 0),
                IsStaticMode = p[2] == "1",
                BitMdM = ParseDbl(p[3], 0.0),
                BottomHoleMdM = ParseDbl(p[4], 0.0),
                ZuZtsDeg = ParseOptDbl(p[5]),
                AzTrueZtsDeg = ParseOptDbl(p[6]),
                OtkDeg = ParseOptDbl(p[7]),
                GkZts = ParseOptDbl(p[8]),
                TempZtsC = ParseOptDbl(p[9]),
                VoltZts = ParseOptDbl(p[10]),
                RpmZts = ParseOptDbl(p[11]),
                VibrZts = ParseOptDbl(p[12]),
                VibrStatus = ReadBatStatus(dataEl, p, "VIBR_BAT_STATUS", BatTelemetry.Vibration(ParseOptDbl(p[12])).Status),
                BatteryPct = ParseOptDbl(p[13]),
                BatteryStatus = ReadBatStatus(dataEl, p, "BATT_STATUS", BatTelemetry.Battery(ParseOptDbl(p[13])).Status),
                SyncCorrPct = ParseInt(p[14], 0),
                ZuNdmDeg = p.Length > 15 ? ParseOptDbl(p[15]) : double.NaN,
                GkUpNdm = p.Length > 16 ? ParseOptDbl(p[16]) : double.NaN,
                GkDnNdm = p.Length > 17 ? ParseOptDbl(p[17]) : double.NaN
            });
        }

        return list;
    }

    // -------------------------------------------------------------------------
    // message_runXX.xml
    // -------------------------------------------------------------------------
    public static XDocument SerializeMessages(
        WellPassport well,
        WellborePassport wellbore,
        IReadOnlyList<RunMessageRecord> messages)
    {
        if (messages.Count == 0)
            throw new ArgumentException("Для документа WITSML messages требуется хотя бы одно сообщение.", nameof(messages));
        var root = new XElement(Ns + "messages", new XAttribute("version", WitsmlVersion));
        foreach (var m in messages)
        {
            root.Add(new XElement(Ns + "message",
                new XAttribute("uidWell", well.UidWell),
                new XAttribute("uidWellbore", wellbore.UidWellbore),
                new XAttribute("uid", m.Uid),
                new XElement(Ns + "nameWell", well.Name),
                new XElement(Ns + "nameWellbore", wellbore.Name),
                new XElement(Ns + "name", m.Category),
                new XElement(Ns + "dTim", Iso(m.TimestampUtc)),
                m.MdM.HasValue ? new XElement(Ns + "md", new XAttribute("uom", "m"), Fmt(m.MdM.Value, 2)) : null,
                new XElement(Ns + "typeMessage", m.Severity),
                new XElement(Ns + "messageText", m.MessageText)));
        }
        return new XDocument(new XDeclaration("1.0", "utf-8", "yes"), root);
    }

    public static List<RunMessageRecord> DeserializeMessages(XDocument doc)
    {
        var list = new List<RunMessageRecord>();
        if (doc.Root is null) return list;

        foreach (var m in doc.Root.Elements(Ns + "message"))
        {
            var mdEl = m.Element(Ns + "md");
            list.Add(new RunMessageRecord
            {
                Uid = (string?)m.Attribute("uid") ?? Guid.NewGuid().ToString("N")[..12],
                TimestampUtc = ParseIso(m.Element(Ns + "dTim")?.Value) ?? DateTimeOffset.UtcNow,
                MdM = mdEl is not null ? ParseDbl(mdEl.Value, 0.0) : null,
                Category = Str(m, "name", "ИНФО"),
                Severity = Str(m, "typeMessage", "informational"),
                MessageText = Str(m, "messageText")
            });
        }

        return list;
    }

    public static string ToXmlString(XDocument doc)
    {
        var sb = new StringBuilder();
        using var sw = new Utf8StringWriter(sb);
        doc.Save(sw, SaveOptions.None);
        return sb.ToString();
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------
    private static BatStatus ReadBatStatus(XElement data, string[] fields, string name, BatStatus fallback)
    {
        var names = data.Element(Ns + "mnemonicList")?.Value.Split(',') ?? [];
        int index = Array.IndexOf(names, name);
        return index >= 0 && index < fields.Length ? BatTelemetry.ParseStatus(fields[index], fallback) : fallback;
    }

    private static XDocument Wrap(string pluralRoot, XElement child) =>
        new(
            new XDeclaration("1.0", "utf-8", "yes"),
            new XElement(Ns + pluralRoot,
                new XAttribute("version", WitsmlVersion),
                child));

    private static XElement? OptStr(string name, string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : new XElement(Ns + name, value.Trim());

    private static XElement? ExtMeasure(string name, string? value, string uom, string dataType = "double") =>
        string.IsNullOrWhiteSpace(value)
            ? null
            : new XElement(Ns + "extensionNameValue",
                new XAttribute("uid", $"ext-{name}"),
                new XElement(Ns + "name", name),
                new XElement(Ns + "value", new XAttribute("uom", uom), value.Trim()),
                new XElement(Ns + "dataType", dataType));

    private static XElement? ExtAny(string name, string? value, string dataType = "string") =>
        string.IsNullOrWhiteSpace(value)
            ? null
            : new XElement(ExtensionAnyNs + "extension",
                new XAttribute("uid", $"ext-{name}"),
                new XAttribute("name", name),
                new XAttribute("dataType", dataType),
                value.Trim());

    private static XElement? BuildExtensionAny(params XElement?[] items)
    {
        var nonNull = items.Where(x => x is not null).ToArray();
        if (nonNull.Length == 0) return null;
        return new XElement(Ns + "extensionAny",
            new XAttribute(XNamespace.Xmlns + "png", ExtensionAnyNs.NamespaceName),
            nonNull);
    }

    private static string ReadExt(XElement? commonData, string name, string fallback = "")
    {
        if (commonData is null) return fallback;

        // 1. Prefer structured non-metric extensions in commonData/extensionAny (urn:provodka-ng:witsml:1)
        var extAny = commonData.Element(Ns + "extensionAny");
        if (extAny is not null)
        {
            foreach (var e in extAny.Elements(ExtensionAnyNs + "extension"))
            {
                if (string.Equals((string?)e.Attribute("name"), name, StringComparison.Ordinal))
                    return e.Value;
            }
        }

        // 2. Metric extensions & backward-compatible read of legacy extensionNameValue entries
        foreach (var e in commonData.Elements(Ns + "extensionNameValue"))
        {
            if (string.Equals(e.Element(Ns + "name")?.Value, name, StringComparison.Ordinal))
                return e.Element(Ns + "value")?.Value ?? fallback;
        }
        return fallback;
    }

    private static string Str(XElement parent, string name, string fallback = "") =>
        parent.Element(Ns + name)?.Value ?? fallback;

    private static double Dbl(XElement parent, string name, double fallback) =>
        ParseDbl(parent.Element(Ns + name)?.Value, fallback);

    private static int Int(XElement parent, string name, int fallback) =>
        ParseInt(parent.Element(Ns + name)?.Value, fallback);

    private static double ParseDbl(string? text, double fallback) =>
        double.TryParse(text, NumberStyles.Float, Inv, out double v) ? v : fallback;

    private static double ParseOptDbl(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return double.NaN;
        if (!double.TryParse(text, NumberStyles.Float, Inv, out double v)) return double.NaN;
        return Math.Abs(v + 9999.0) < 1e-3 ? double.NaN : v;
    }

    private static int ParseInt(string? text, int fallback) =>
        int.TryParse(text, NumberStyles.Integer, Inv, out int v) ? v : fallback;

    private static DateTimeOffset? ParseIso(string? text) =>
        !string.IsNullOrWhiteSpace(text) && DateTimeOffset.TryParse(text, Inv, DateTimeStyles.RoundtripKind, out var dto)
            ? dto
            : null;

    private static string Iso(DateTimeOffset dto) =>
        dto.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", Inv);

    private static string Fmt(double value, int decimals) =>
        (double.IsNaN(value) || double.IsInfinity(value) ? 0.0 : value).ToString($"F{decimals}", Inv);

    private static string FmtOpt(double value, int decimals) =>
        (double.IsNaN(value) || double.IsInfinity(value)) ? "" : value.ToString($"F{decimals}", Inv);

    private sealed class Utf8StringWriter : StringWriter
    {
        public Utf8StringWriter(StringBuilder sb) : base(sb, Inv) { }
        public override Encoding Encoding => Encoding.UTF8;
    }
}
