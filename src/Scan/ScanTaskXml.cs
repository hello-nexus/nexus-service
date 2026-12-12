using System;
using System.IO;
using System.Xml;

namespace Nexus.Service.Scan;

/// <summary>Reads the fields a scan needs out of a Task Scheduler definition file.</summary>
public static class ScanTaskXml
{
    public sealed record Parsed(string Author, string Command, string Arguments, bool Enabled, bool RunsAsSystem);

    public static Parsed? Parse(Stream xml)
    {
        try
        {
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersInDocument = 1_000_000,
                IgnoreComments = true,
            };
            using var reader = XmlReader.Create(xml, settings);
            string author = "", command = "", arguments = "", userId = "", comHandler = "";
            var enabled = true;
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
                    case "Author":
                        author = reader.ReadElementContentAsString().Trim();
                        consumed = true;
                        break;
                    case "UserId":
                        userId = reader.ReadElementContentAsString().Trim();
                        consumed = true;
                        break;
                    case "Enabled":
                        enabled = !string.Equals(reader.ReadElementContentAsString().Trim(), "false", StringComparison.OrdinalIgnoreCase);
                        consumed = true;
                        break;
                    case "Command":
                        var cmd = reader.ReadElementContentAsString().Trim();
                        consumed = true;
                        command = command.Length == 0 ? cmd : command;
                        break;
                    case "ClassId":
                        var classId = reader.ReadElementContentAsString().Trim();
                        comHandler = comHandler.Length == 0 ? classId : comHandler;
                        consumed = true;
                        break;
                    case "Arguments":
                        var args = reader.ReadElementContentAsString().Trim();
                        consumed = true;
                        arguments = arguments.Length == 0 ? args : arguments;
                        break;
                }
                if (!consumed)
                {
                    more = reader.Read();
                }
                consumed = false;
            }
            var system = userId.Equals("S-1-5-18", StringComparison.OrdinalIgnoreCase)
                || userId.Equals("SYSTEM", StringComparison.OrdinalIgnoreCase)
                || userId.Equals(@"NT AUTHORITY\SYSTEM", StringComparison.OrdinalIgnoreCase);
            return new Parsed(author, command.Length == 0 && comHandler.Length > 0 ? "comhandler:" + comHandler : command, arguments, enabled, system);
        }
        catch (Exception ex) when (ex is XmlException or IOException or InvalidOperationException)
        {
            return null;
        }
    }
}
