using System.Collections.Generic;
using Nexus.Service.Deck;
using Nexus.Service.Hotkeys;

namespace Nexus.Service.Tests.Deck;

public sealed class DeckActionPolicyTests
{
    private static DeckAction Action(string type) => new() { Type = type };

    private static DeckAction Sequence(params DeckAction[] steps)
    {
        var action = Action("sequence");
        action.Steps = new List<DeckSequenceStep>();
        foreach (var step in steps)
            action.Steps.Add(new DeckSequenceStep { Action = step });
        return action;
    }

    private static DeckAction Toggle(DeckAction on, DeckAction off)
    {
        var action = Action("toggle");
        action.On = on;
        action.Off = off;
        return action;
    }

    private static DeckConfig Deck(params DeckAction[] actions)
    {
        var page = new DeckPage();
        foreach (var action in actions)
            page.Slots.Add(new DeckSlot { Action = action });
        return new DeckConfig { Pages = { page } };
    }

    [Theory]
    [InlineData("launchApp")]
    [InlineData("openFile")]
    [InlineData("openFolder")]
    [InlineData("openUrl")]
    [InlineData("hotkey")]
    [InlineData("hotkeySwitch")]
    [InlineData("text")]
    [InlineData("power")]
    [InlineData("playAudio")]
    [InlineData("soundpad")]
    public void OS_action_types_touch_the_OS(string type)
    {
        Assert.True(DeckActionPolicy.TouchesOs(Action(type)));
    }

    [Theory]
    [InlineData("audioOutput")]
    [InlineData("deckBrightness")]
    [InlineData("page")]
    [InlineData("nexus")]
    [InlineData("monitoring")]
    [InlineData("")]
    public void Nexus_action_types_do_not_touch_the_OS(string type)
    {
        Assert.False(DeckActionPolicy.TouchesOs(Action(type)));
    }

    [Theory]
    [InlineData("openSettings", true)]
    [InlineData("screenshot", true)]
    [InlineData("screenRecord", true)]
    [InlineData("taskManager", true)]
    [InlineData("volumeUp", false)]
    [InlineData("muteToggle", false)]
    [InlineData("mediaNext", true)]
    [InlineData("mediaPrev", true)]
    [InlineData("mediaPlayPause", true)]
    public void System_actions_touch_the_OS_only_for_the_ops_that_leave_Nexus(string op, bool expected)
    {
        var action = Action("system");
        action.SystemAction = new DeckSystemAction { Op = op };
        Assert.Equal(expected, DeckActionPolicy.TouchesOs(action));
    }

    [Fact]
    public void A_monitoring_key_that_opens_task_manager_touches_the_OS()
    {
        var action = Action("monitoring");
        action.Press = "taskManager";
        Assert.True(DeckActionPolicy.TouchesOs(action));
    }

    [Fact]
    public void Sequence_and_toggle_children_are_searched_recursively()
    {
        Assert.True(DeckActionPolicy.TouchesOs(Sequence(Action("page"), Action("launchApp"))));
        Assert.True(DeckActionPolicy.TouchesOs(Toggle(Action("page"), Sequence(Action("audioInput"), Action("openUrl")))));
        Assert.True(DeckActionPolicy.TouchesOs(Sequence(Toggle(Action("page"), Toggle(Action("page"), Action("power"))))));
        Assert.False(DeckActionPolicy.TouchesOs(Sequence(Action("page"), Toggle(Action("audioOutput"), Action("deckSleep")))));
        Assert.False(DeckActionPolicy.TouchesOs(null));
    }

    [Fact]
    public void A_tree_deeper_than_the_bound_is_treated_as_touching_the_OS()
    {
        var action = Action("page");
        for (var i = 0; i < 40; i++)
            action = Sequence(action);
        Assert.True(DeckActionPolicy.TouchesOs(action));
    }

    [Fact]
    public void A_save_introduces_an_OS_action_only_when_the_stored_config_does_not_already_hold_it_verbatim()
    {
        var stored = Deck(Action("page"), new DeckAction { Type = "launchApp", AppId = "notepad" });

        Assert.False(DeckActionPolicy.IntroducesOsTouching(
            Deck(new DeckAction { Type = "launchApp", AppId = "notepad" }, Action("page")), stored));
        Assert.True(DeckActionPolicy.IntroducesOsTouching(
            Deck(new DeckAction { Type = "launchApp", AppId = "calc" }), stored));
        Assert.True(DeckActionPolicy.IntroducesOsTouching(Deck(Sequence(Action("openUrl"))), stored: null));
        Assert.False(DeckActionPolicy.IntroducesOsTouching(Deck(Action("page"), Action("deckSleep")), stored: null));
    }

    [Fact]
    public void Slots_inside_folders_are_checked()
    {
        var folderSlot = new DeckSlot { Folder = new DeckFolder { Slots = { new DeckSlot { Action = Action("openFile") } } } };
        var config = new DeckConfig { Pages = { new DeckPage { Slots = { folderSlot } } } };

        Assert.True(DeckActionPolicy.IntroducesOsTouching(config, stored: null));
    }

    [Fact]
    public void A_hotkey_binding_is_compared_to_its_stored_binding()
    {
        HotkeyBinding Binding(string appId) => new() { Id = "h", Target = new HotkeyTarget { Kind = HotkeyTarget.KindAction, Action = new DeckAction { Type = "launchApp", AppId = appId } } };

        Assert.False(DeckActionPolicy.IntroducesOsTouching(Binding("a"), Binding("a")));
        Assert.True(DeckActionPolicy.IntroducesOsTouching(Binding("b"), Binding("a")));
        Assert.True(DeckActionPolicy.IntroducesOsTouching(Binding("a"), stored: null));
    }

    [Fact]
    public void An_OS_action_inside_a_page_s_kept_dials_counts_as_introduced()
    {
        var dial = new DeckDial { Action = new DeckDialAction { Type = "custom", Push = new DeckAction { Type = "launchApp", AppId = "calc" } } };
        var withKept = new DeckConfig { Pages = { new DeckPage(), new DeckPage { KeptDials = new() { dial } } } };

        Assert.True(DeckActionPolicy.IntroducesOsTouching(withKept, stored: null));
        Assert.False(DeckActionPolicy.IntroducesOsTouching(withKept, withKept));
    }
}
