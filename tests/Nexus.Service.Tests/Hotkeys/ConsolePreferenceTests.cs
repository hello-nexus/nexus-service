using Nexus.Service.Helper;
using Xunit;

namespace Nexus.Service.Tests.Hotkeys;

public sealed class ConsolePreferenceTests
{
    [Fact]
    public void Prefers_the_console_helper_and_does_not_look_for_another()
    {
        var anyCalls = 0;
        var picked = ConsolePreference.Pick("console", () => { anyCalls++; return "other"; });
        Assert.Equal("console", picked);
        Assert.Equal(0, anyCalls);
    }

    [Fact]
    public void Falls_back_to_any_helper_when_the_console_has_none()
    {
        Assert.Equal("rdp", ConsolePreference.Pick<string>(null, () => "rdp"));
    }

    [Fact]
    public void Returns_null_when_no_helper_exists()
    {
        Assert.Null(ConsolePreference.Pick<string>(null, () => null));
    }

    [Fact]
    public void PickForConsole_prefers_the_console_session_over_an_earlier_entry()
    {
        // Insertion order puts the other user first, as a ConcurrentDictionary may enumerate it.
        var bySession = new List<KeyValuePair<int, string>> { new(3, "userB"), new(1, "userA") };
        Assert.Equal("userA", ConsolePreference.PickForConsole(bySession, 1));
        Assert.Equal("userB", ConsolePreference.PickForConsole(bySession, 3));
    }

    [Fact]
    public void PickForConsole_falls_back_to_the_first_entry_when_the_console_has_no_helper()
    {
        var bySession = new List<KeyValuePair<int, string>> { new(4, "rdp"), new(5, "rdp2") };
        Assert.Equal("rdp", ConsolePreference.PickForConsole(bySession, 1));
        Assert.Equal("rdp", ConsolePreference.PickForConsole(bySession, -1));
    }

    [Fact]
    public void PickForConsole_returns_null_when_empty()
    {
        Assert.Null(ConsolePreference.PickForConsole(new List<KeyValuePair<int, string>>(), 1));
    }
}
