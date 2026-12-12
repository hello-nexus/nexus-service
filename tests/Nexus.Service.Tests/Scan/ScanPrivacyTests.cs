using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Nexus.Service.Scan;
using Nexus.Service.Serialization;
using Xunit;

namespace Nexus.Service.Tests.Scan;

public sealed class ScanPrivacyTests
{
    private static readonly string[] Tokens = { "alice", "ALICE-PC" };

    [Theory]
    [InlineData(@"Report C:\Users\alice\secret\file.txt done", "Report done")]
    [InlineData("OneDrive Task-S-1-5-21-111-222-333-1001", "OneDrive Task-")]
    [InlineData("Backup for alice", "Backup for")]
    [InlineData("Sync ALICE-PC", "Sync")]
    [InlineData("Mail bob@example.com now", "Mail now")]
    public void Scrub_removes_paths_sids_user_and_machine_names_and_emails(string input, string expected) =>
        Assert.Equal(expected, ScanPrivacy.Scrub(input, Tokens));

    [Fact]
    public void Scrub_strips_control_characters_and_caps_length()
    {
        Assert.Equal("ab", ScanPrivacy.Scrub("a\u0000b", Tokens));
        Assert.Equal(ScanPrivacy.MaxFieldLength, ScanPrivacy.Scrub(new string('x', 500), Tokens).Length);
    }

    [Fact]
    public void Request_carries_names_and_file_names_only_and_skips_local_classes()
    {
        var groups = ScanGrouper.Group(ScanFixtures.Sample(), ScanFixtures.SamplePlatform());
        var batch = ScanPrivacy.Build(groups.Select(g => g.Item), Tokens);
        var json = JsonSerializer.Serialize(new ScanExplainRequest { Items = batch.Items }, AppJsonContext.Default.ScanExplainRequest);

        Assert.DoesNotContain(@"C:\", json, System.StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Users", json, System.StringComparison.Ordinal);
        Assert.DoesNotContain("alice", json, System.StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("clean.ps1", json, System.StringComparison.Ordinal);
        Assert.DoesNotContain("mytool", json, System.StringComparison.Ordinal);
        Assert.DoesNotContain(batch.Items, i => i.Name.Contains("Nexus", System.StringComparison.Ordinal));
        Assert.Contains(batch.Items, i => i.Name == "NZXT CAM 4.76.9" && i.Publisher == "NZXT, Inc." && i.Signer is null && i.Exe is null);
        Assert.Contains(batch.Items, i => i.Kind == ScanKinds.Startup && i.Exe == "Qos.exe" && i.Publisher is null);
    }

    [Fact]
    public void Key_map_translates_the_api_key_back_to_the_item_key_even_after_scrubbing()
    {
        var item = new ScanItem
        {
            Key = "original|key", Name = "Tool for alice", Publisher = "Vendor", PrimaryKind = ScanKinds.App,
        };

        var batch = ScanPrivacy.Build(new[] { item }, Tokens);
        var apiKey = ScanKey.ForRequest(batch.Items[0].Kind, batch.Items[0].Name, batch.Items[0].Publisher, batch.Items[0].Signer, batch.Items[0].Exe);

        Assert.Equal("original|key", batch.KeyMap[apiKey]);
        Assert.Equal("Tool for", batch.Items[0].Name);
    }

    [Fact]
    public void Item_with_no_name_left_after_scrubbing_is_not_sent() =>
        Assert.Empty(ScanPrivacy.Build(new[] { new ScanItem { Key = "k", Name = "alice" } }, Tokens).Items);

    [Fact]
    public void Two_items_with_the_same_api_key_send_one_request_row()
    {
        var items = new List<ScanItem>
        {
            new() { Key = "k1", Name = "Same", Publisher = "P", PrimaryKind = ScanKinds.App },
            new() { Key = "k2", Name = "Same", Publisher = "P", PrimaryKind = ScanKinds.App },
        };

        Assert.Single(ScanPrivacy.Build(items, Tokens).Items);
    }
}
