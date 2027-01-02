using Nexus.Service.Deck;
using Xunit;

namespace Nexus.Service.Tests.Deck;

/// <summary>Same cases as nexus-web hotkeyCombo.test.ts "hotkeyFace", so the hardware key and the editor agree.</summary>
public sealed class DeckHotkeyFaceTests
{
    private static string Word(string name) => "<" + name + ">";

    [Theory]
    [InlineData("numlock", true)]
    [InlineData("NumLock", true)]
    [InlineData("shift+numlock", false)]
    [InlineData("numpad0", false)]
    [InlineData(null, false)]
    public void Only_a_lone_num_lock_shows_the_live_state(string? combo, bool expected) =>
        Assert.Equal(expected, DeckHotkeyFace.IsNumLock(combo));

    [Theory]
    [InlineData("numpad7", "home")]
    [InlineData("numpad8", "up")]
    [InlineData("numpad9", "pageup")]
    [InlineData("numpad4", "left")]
    [InlineData("numpad6", "right")]
    [InlineData("numpad1", "end")]
    [InlineData("numpad2", "down")]
    [InlineData("numpad3", "pagedown")]
    [InlineData("numpad0", "insert")]
    [InlineData("numpaddecimal", "delete")]
    [InlineData("Ctrl + Numpad7", "Ctrl +home")]
    public void A_keypad_digit_acts_as_its_navigation_key_with_num_lock_off(string combo, string expected)
    {
        Assert.True(DeckHotkeyFace.FollowsNumLock(combo));
        Assert.Equal(expected, DeckHotkeyFace.NumLockOffCombo(combo));
    }

    [Theory]
    [InlineData("numpad5", true)]
    [InlineData("numpadadd", false)]
    [InlineData("numpaddivide", false)]
    [InlineData("numpadenter", false)]
    [InlineData("numlock", false)]
    [InlineData("home", false)]
    [InlineData("numpad7+numpad8", false)]
    [InlineData(null, false)]
    public void Keypad_5_operators_and_other_keys_have_no_num_lock_off_combo(string? combo, bool follows)
    {
        Assert.Equal(follows, DeckHotkeyFace.FollowsNumLock(combo));
        Assert.Null(DeckHotkeyFace.NumLockOffCombo(combo));
    }

    [Theory]
    [InlineData("numpad0", "0")]
    [InlineData("f13", "F13")]
    [InlineData("numpadadd", "+")]
    [InlineData("up", "↑")]
    [InlineData("numpadenter", "<enter>")]
    [InlineData("numlock", "<numlock>")]
    [InlineData("Esc", "<escape>")]
    public void Lone_key_shows_as_the_keyboard_prints_it(string combo, string key)
    {
        var face = DeckHotkeyFace.For(combo, "windows", Word)!.Value;
        Assert.Empty(face.Mods);
        Assert.Equal(key, face.Key);
    }

    [Fact]
    public void Modifiers_go_on_their_own_line_in_canonical_order()
    {
        var combo = DeckHotkeyFace.For("shift+ctrl+m", "windows", Word)!.Value;
        Assert.Equal(new[] { "<ctrl>", "<shift>" }, combo.Mods);
        Assert.Equal("M", combo.Key);
        Assert.Equal(new[] { "Win" }, DeckHotkeyFace.For("meta+d", "windows", Word)!.Value.Mods);
        Assert.Equal(new[] { "Super" }, DeckHotkeyFace.For("meta+d", "linux", Word)!.Value.Mods);
    }

    [Fact]
    public void MacOS_puts_the_modifier_glyphs_on_one_line_over_the_key()
    {
        var face = DeckHotkeyFace.For("ctrl+shift+escape", "macos", Word)!.Value;
        Assert.Equal(new[] { "⌃⇧" }, face.Mods);
        Assert.Equal("⎋", face.Key);
        Assert.Empty(DeckHotkeyFace.For("f13", "macos", Word)!.Value.Mods);
    }

    [Fact]
    public void Layout_fits_every_line_inside_the_key_at_the_1_25_line_height()
    {
        foreach (var (mods, key) in new[]
        {
            (System.Array.Empty<string>(), "0"),
            (new[] { "Strg", "Umschalt" }, "M"),
            (new[] { "Ctrl", "Alt", "Shift", "Win" }, "Retour arrière"),
            (System.Array.Empty<string>(), "スペース"),
        })
        {
            var l = DeckHotkeyFace.Layout(mods, key);
            Assert.True(1.25f * (l.Mods.Count * l.ModsSize + l.Key.Count * l.KeySize) + (l.Mods.Count > 0 ? 0.04f : 0f) <= 0.8801f);
        }
        var zero = DeckHotkeyFace.Layout(System.Array.Empty<string>(), "0");
        Assert.Equal((0f, 0.44f), (zero.ModsSize, zero.KeySize));
    }

    [Theory]
    [InlineData("Num Lock", new[] { "Num", "Lock" })]
    [InlineData("Impr. écran", new[] { "Impr.", "écran" })]
    [InlineData("F13", new[] { "F13" })]
    public void Layout_wraps_a_two_word_key_at_the_space_nearest_its_middle(string key, string[] lines)
    {
        Assert.Equal(lines, DeckHotkeyFace.Layout(System.Array.Empty<string>(), key).Key);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("a+b")]
    [InlineData("ctrl+")]
    public void No_face_for_an_empty_or_unparsable_combo(string? combo)
    {
        Assert.Null(DeckHotkeyFace.For(combo, "windows", Word));
    }
}
