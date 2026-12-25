using System.Globalization;
using System.Xml;
using System.Xml.Linq;

namespace ProvodkaNG.Core.Witsml;

/// <summary>
/// Converts only known ProvodkaNG legacy trajectory extensions in a pending/failed SOAP payload.
/// Do not regenerate the trajectory from current project state: the queued XML is the version that
/// was selected for delivery, and may contain station IDs, external fields and deletion history.
/// The official XSD is a test dependency, never a deployment prerequisite.
/// </summary>
internal static class WitsmlOutboxPayloadMigration
{
    private static readonly XNamespace Ns = WitsmlXmlSerializer.Ns;
    private static readonly XNamespace Png = WitsmlXmlSerializer.ExtensionAnyNs;

    private static readonly Dictionary<string, string> Units = new(StringComparer.Ordinal)
    {
        ["bitMdM"] = "m", ["aziMagDeg"] = "dega", ["aziRawDeg"] = "dega",
        ["zuNdmDeg"] = "dega", ["gTotalG"] = "gn", ["hTotalNt"] = "nT",
        ["dipCalcDeg"] = "dega", ["refHopNt"] = "nT", ["refGravityG"] = "gn",
        ["qualityPct"] = "%"
    };

    private static readonly Dictionary<string, string> NonMetricTypes = new(StringComparer.Ordinal)
    {
        ["runNumber"] = "double", ["uidBhaRun"] = "string", ["crcValid"] = "double",
        ["approved"] = "string", ["comment"] = "string"
    };

    internal static bool AppliesTo(WitsmlOutboxItem item) =>
        item.Status != OutboxStatus.Sent &&
        string.Equals(item.WmlTypeIn, "trajectory", StringComparison.OrdinalIgnoreCase) &&
        item.SoapMethod is "WMLS_UpdateInStore" or "WMLS_AddToStore";

    // Null Xml means the original is already compatible with this specific migration.
    // On Error the complete original payload must be retained, and must not be sent.
    internal static (string? Xml, string? Error) Migrate(string xml)
    {
        try
        {
            using var input = new StringReader(xml ?? string.Empty);
            using var reader = XmlReader.Create(input, new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null
            });
            var doc = XDocument.Load(reader, LoadOptions.PreserveWhitespace);
            var root = doc.Root;
            if (root?.Name != Ns + "trajectorys" ||
                (string?)root.Attribute("version") != WitsmlXmlSerializer.WitsmlVersion ||
                !root.Elements(Ns + "trajectory").Any())
                return (null, "Ожидается WITSML 1.4.1.1 <trajectorys> с записью trajectory.");

            bool changed = false;
            foreach (var ext in doc.Descendants(Ns + "extensionNameValue").ToList())
            {
                var valueElements = ext.Elements(Ns + "value").ToArray();
                if (valueElements.Length == 0) continue; // legal partial Update without a value
                if (valueElements.Length != 1)
                    return (null, "Некорректный extensionNameValue: ожидается один элемент value.");

                var value = valueElements[0];
                // A supplied unit belongs to the source document; never silently reinterpret it.
                if (!string.IsNullOrWhiteSpace((string?)value.Attribute("uom")))
                    continue;

                var name = ext.Element(Ns + "name")?.Value;
                string field = string.IsNullOrWhiteSpace(name) ? "(без имени)" : name;
                var parent = ext.Parent;
                if (parent?.Name != Ns + "commonData" ||
                    parent.Parent?.Name != Ns + "trajectoryStation" ||
                    parent.Parent.Parent?.Name != Ns + "trajectory" ||
                    parent.Parent.Parent.Parent != root ||
                    !HasIdentifier(parent.Parent, "uid") ||
                    !HasIdentifier(parent.Parent.Parent, "uid") ||
                    !HasIdentifier(parent.Parent.Parent, "uidWell") ||
                    !HasIdentifier(parent.Parent.Parent, "uidWellbore") ||
                    name is null || (string?)ext.Attribute("uid") != $"ext-{name}")
                    return (null, $"Нельзя однозначно восстановить единицу/формат поля {field}.");

                var type = ext.Elements(Ns + "dataType").ToArray();
                if (ext.Elements(Ns + "name").Count() != 1 || type.Length > 1 ||
                    parent.Elements(Ns + "extensionNameValue").Count(e => e.Element(Ns + "name")?.Value == name) != 1)
                    return (null, $"Неоднозначное расширение {field}.");

                var typeElement = type.SingleOrDefault();
                string? oldType = typeElement?.Value;
                bool integerField = name is "runNumber" or "crcValid" or "qualityPct";
                // Audited intermediate serializers used integer/long for these three
                // Int32 fields; XSD PrimitiveType does not admit those spellings.
                bool legacyInteger = integerField && oldType is "long" or "integer" or "int";
                if (integerField && !int.TryParse(value.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
                    return (null, $"Некорректное целое значение поля {field}.");

                if (Units.TryGetValue(name, out var uom))
                {
                    if (oldType is not null && oldType != "double" && !legacyInteger ||
                        value.HasElements || !double.TryParse(value.Value, NumberStyles.Float,
                            CultureInfo.InvariantCulture, out double numeric) || !double.IsFinite(numeric))
                        return (null, $"Неожиданный тип или значение метрического поля {field}.");
                    value.SetAttributeValue("uom", uom);
                    if (typeElement is null)
                        value.AddAfterSelf(new XElement(Ns + "dataType", "double"));
                    else if (legacyInteger)
                        typeElement.Value = "double";
                    changed = true;
                    continue;
                }

                if (!NonMetricTypes.TryGetValue(name, out var expectedType) ||
                    (oldType is not null && oldType != expectedType && !legacyInteger))
                    return (null, $"Неизвестное расширение без обязательной единицы uom: {field}.");

                // A new namespace can carry arbitrary values; however, only the exact old
                // ProvodkaNG shape is known to map losslessly. Preserve unfamiliar attributes,
                // elements and comments by refusing conversion, not by dropping them.
                if (ext.Attributes().Any(a => !a.IsNamespaceDeclaration && a.Name != "uid") ||
                    ext.Elements().Count() != (typeElement is null ? 2 : 3) ||
                    ext.Nodes().Any(n => n is not XElement && (n is not XText t || !string.IsNullOrWhiteSpace(t.Value))) ||
                    ext.Elements().Any(e => e.HasElements || e.Nodes().Any(n => n is not XText) ||
                        e.Attributes().Any(a => !a.IsNamespaceDeclaration && !(e == value && a.Name == "uom"))))
                    return (null, $"Расширение {field} имеет дополнительные данные, перенос которых неоднозначен.");

                var anyElements = parent.Elements(Ns + "extensionAny").ToArray();
                if (anyElements.Length > 1)
                    return (null, $"Несколько extensionAny для поля {field}.");
                var any = anyElements.SingleOrDefault();
                var modern = new XElement(Png + "extension",
                    new XAttribute("uid", ext.Attribute("uid")!.Value),
                    new XAttribute("name", name),
                    new XAttribute("dataType", expectedType),
                    value.Value);
                if (any is null)
                {
                    any = new XElement(Ns + "extensionAny",
                        new XAttribute(XNamespace.Xmlns + "png", Png.NamespaceName));
                    parent.Elements(Ns + "extensionNameValue").First().AddBeforeSelf(any);
                }
                else
                {
                    // extensionAny must precede all extensionNameValue elements. If the external
                    // document mixes formats in an unsupported order, leave it untouched.
                    if (any.ElementsBeforeSelf(Ns + "extensionNameValue").Any())
                        return (null, $"Нарушен порядок extensionAny для поля {field}.");
                }

                var already = any.Elements(Png + "extension")
                    .Where(e => (string?)e.Attribute("name") == name).ToArray();
                if (already.Length > 0)
                {
                    if (already.Length != 1 || !XNode.DeepEquals(already[0], modern))
                        return (null, $"Конфликт старого и нового значения поля {field}.");
                }
                else
                    any.Add(modern);

                ext.Remove();
                changed = true;
            }

            return (changed ? WitsmlXmlSerializer.ToXmlString(doc) : null, null);
        }
        catch (XmlException ex)
        {
            return (null, $"Некорректный XML: {ex.Message}");
        }
    }

    private static bool HasIdentifier(XElement el, string attribute) =>
        !string.IsNullOrWhiteSpace((string?)el.Attribute(attribute));
}
