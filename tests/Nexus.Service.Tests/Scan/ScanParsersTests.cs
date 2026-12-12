using System.IO;
using System.Text;
using Nexus.Service.Scan;
using Xunit;

namespace Nexus.Service.Tests.Scan;

public sealed class ScanParsersTests
{
    private static MemoryStream Utf16(string xml) => new(new UnicodeEncoding(false, true).GetBytes(xml));

    [Fact]
    public void Task_xml_yields_author_command_enabled_and_system_principal()
    {
        const string xml = """
            <?xml version="1.0" encoding="UTF-16"?>
            <Task xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo><Author>NZXT, Inc.</Author></RegistrationInfo>
              <Principals><Principal id="Author"><UserId>S-1-5-18</UserId></Principal></Principals>
              <Settings><Enabled>false</Enabled></Settings>
              <Actions><Exec><Command>"C:\x\a.exe"</Command><Arguments>-go</Arguments></Exec><Exec><Command>second.exe</Command></Exec></Actions>
            </Task>
            """;

        var parsed = ScanTaskXml.Parse(Utf16(xml));

        Assert.NotNull(parsed);
        Assert.Equal("NZXT, Inc.", parsed!.Author);
        Assert.Equal("\"C:\\x\\a.exe\"", parsed.Command);
        Assert.Equal("-go", parsed.Arguments);
        Assert.False(parsed.Enabled);
        Assert.True(parsed.RunsAsSystem);
    }

    [Fact]
    public void Task_xml_rejects_dtd_and_garbage()
    {
        Assert.Null(ScanTaskXml.Parse(new MemoryStream(Encoding.UTF8.GetBytes("<!DOCTYPE a [<!ENTITY x SYSTEM \"file:///etc/passwd\">]><a>&x;</a>"))));
        Assert.Null(ScanTaskXml.Parse(new MemoryStream(Encoding.UTF8.GetBytes("not xml"))));
    }

    [Fact]
    public void Appx_manifest_falls_back_to_identity_and_publisher_subject_for_resource_strings()
    {
        const string xml = """
            <Package xmlns="http://schemas.microsoft.com/appx/manifest/foundation/windows10">
              <Identity Name="RealtekSemiconductorCorp.RealtekAudioControl" Publisher="CN=Realtek Semiconductor Corp, O=Realtek, C=TW" />
              <Properties><DisplayName>ms-resource:AppName</DisplayName><PublisherDisplayName>ms-resource:Pub</PublisherDisplayName></Properties>
            </Package>
            """;

        var parsed = ScanAppxManifest.Parse(new MemoryStream(Encoding.UTF8.GetBytes(xml)));

        Assert.Equal("RealtekAudioControl", parsed!.DisplayName);
        Assert.Equal("Realtek Semiconductor Corp", parsed.Publisher);
        Assert.False(parsed.Framework);
    }
}
