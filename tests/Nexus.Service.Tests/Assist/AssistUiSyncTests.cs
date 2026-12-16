using System.Collections.Generic;
using System.Text;
using System.Text.Json;
using Nexus.Service.Assist.Session;
using Xunit;

namespace Nexus.Service.Tests.Assist;

public sealed class AssistUiSyncTests
{
    private static byte[] Json(string s) => Encoding.UTF8.GetBytes(s);

    [Fact]
    public void Ui_wire_parses_rep_frames_and_rejects_malformed_ones()
    {
        Assert.True(SupportUiWire.TryParse(Json("{\"t\":\"ui_nav\",\"route\":\"/lighting\",\"from\":\"rep\",\"seq\":3}"), out var nav));
        Assert.Equal(("ui_nav", "/lighting", 3L), (nav!.Type, nav.Route, nav.Seq));
        Assert.True(SupportUiWire.TryParse(Json("{\"t\":\"ui_state\",\"key\":\"nexus.mode\",\"value\":null,\"seq\":4}"), out var st));
        Assert.Equal(("nexus.mode", (string?)null), (st!.Key, st.Value));
        Assert.True(SupportUiWire.TryParse(Json("{\"t\":\"lighting\",\"on\":true}"), out var lit));
        Assert.True(lit!.On);

        Assert.False(SupportUiWire.TryParse(Json("{\"t\":\"ui_nav\",\"seq\":1}"), out _));
        Assert.False(SupportUiWire.TryParse(Json("{\"t\":\"ui_state\",\"value\":\"x\"}"), out _));
        Assert.False(SupportUiWire.TryParse(Json("{\"t\":\"req\",\"id\":1}"), out _));
    }

    [Fact]
    public void Customer_changes_reach_the_rep_and_a_reloaded_rep_gets_the_full_snapshot_and_page()
    {
        var sent = new List<JsonElement>();
        var state = new AssistViewingState();
        state.AttachSender(b => sent.Add(JsonDocument.Parse(b).RootElement.Clone()));

        state.ApplyCustomerSnapshot(new Dictionary<string, string> { ["nexus.theme"] = "dark" });
        state.SetFromCustomer("/monitoring");
        state.ApplyCustomerChanges(new Dictionary<string, string?> { ["nexus.accent"] = "blue" });
        Assert.Equal(["ui_state", "ui_nav", "ui_state"], sent.ConvertAll(e => e.GetProperty("t").GetString()));
        Assert.Equal("/monitoring", sent[1].GetProperty("route").GetString());

        sent.Clear();
        Assert.True(state.NoteRepFrame(1));
        Assert.Equal(2, sent.Count);
        Assert.Equal("blue", sent[0].GetProperty("snapshot").GetProperty("nexus.accent").GetString());
        Assert.Equal("/monitoring", sent[1].GetProperty("route").GetString());

        sent.Clear();
        Assert.False(state.NoteRepFrame(2));
        Assert.Empty(sent);
        state.NoteRepFrame(1);
        Assert.Equal(2, sent.Count);

        state.ApplyRepChange("nexus.theme", "light");
        var (ui, seq) = state.RepUi;
        Assert.Equal("light", ui["nexus.theme"]);
        Assert.Equal(1, seq);
    }
}
