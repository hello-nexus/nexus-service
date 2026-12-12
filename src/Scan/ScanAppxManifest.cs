using System;
using System.IO;
using System.Xml;

namespace Nexus.Service.Scan;

/// <summary>The identity and display fields of an AppxManifest.xml.</summary>
public static class ScanAppxManifest
{
    public sealed record Parsed(string DisplayName, string Publisher, bool Framework, string IdentityName, string PublisherSubject);

    public static Parsed? Parse(Stream xml)
    {
        try
        {
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersInDocument = 2_000_000,
                IgnoreComments = true,
            };
            using var reader = XmlReader.Create(xml, settings);
            string identity = "", subject = "", display = "", publisher = "";
            var framework = false;
            var more = reader.Read();
            var consumed = false;
            while (more)
            {
                if (reader.NodeType != XmlNodeType.Element)
                {
                    more = reader.Read();
                    continue;
                }
                switch (reader.LocalName)
                {
                    case "Identity":
                        identity = reader.GetAttribute("Name") ?? "";
                        subject = reader.GetAttribute("Publisher") ?? "";
                        break;
                    case "DisplayName" when display.Length == 0:
                        display = reader.ReadElementContentAsString().Trim();
                        consumed = true;
                        break;
                    case "PublisherDisplayName" when publisher.Length == 0:
                        publisher = reader.ReadElementContentAsString().Trim();
                        consumed = true;
                        break;
                    case "Framework":
                        framework = string.Equals(reader.ReadElementContentAsString().Trim(), "true", StringComparison.OrdinalIgnoreCase);
                        consumed = true;
                        break;
                }
                if (!consumed)
                {
                    more = reader.Read();
                }
                consumed = false;
            }
            if (identity.Length == 0)
            {
                return null;
            }
            if (display.Length == 0 || display.StartsWith("ms-resource:", StringComparison.OrdinalIgnoreCase))
            {
                var dot = identity.LastIndexOf('.');
                display = dot >= 0 ? identity[(dot + 1)..] : identity;
            }
            if (publisher.Length == 0 || publisher.StartsWith("ms-resource:", StringComparison.OrdinalIgnoreCase))
            {
                publisher = CommonName(subject);
            }
            return new Parsed(display, publisher, framework, identity, subject);
        }
        catch (Exception ex) when (ex is XmlException or IOException or InvalidOperationException)
        {
            return null;
        }
    }

    private static string CommonName(string subject)
    {
        var at = subject.IndexOf("CN=", StringComparison.OrdinalIgnoreCase);
        if (at < 0)
        {
            return "";
        }
        var rest = subject[(at + 3)..];
        var end = rest.IndexOf(',');
        return (end < 0 ? rest : rest[..end]).Trim().Trim('"');
    }
}
