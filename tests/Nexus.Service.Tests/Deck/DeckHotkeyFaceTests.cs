using Nexus.Service.Deck;
using Xunit;

namespace Nexus.Service.Tests.Deck;

/// <summary>Same cases as nexus-web hotkeyCombo.test.ts "hotkeyFace", so the hardware key and the editor agree.</summary>
public sealed class DeckHotkeyFaceTests
{
    private static string Word(string name) => "<" + name + ">";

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
    public void MacOS_prefixes_glyphs_to_the_key()
    {
        var face = DeckHotkeyFace.For("ctrl+shift+escape", "macos", Word)!.Value;
        Assert.Empty(face.Mods);
        Assert.Equal("⌃⇧⎋", face.Key);
    }

    [Fact]
    public void Sizes_fit_every_line_inside_the_key()
    {
        foreach (var (mods, key) in new[] { (System.Array.Empty<string>(), "0"), (new[] { "Strg", "Umschalt" }, "M"), (new[] { "Ctrl", "Alt", "Shift", "Win" }, "Num Lock") })
        {
            var (modsSize, keySize) = DeckHotkeyFace.Sizes(mods, key);
            Assert.True(mods.Length * modsSize + (mods.Length > 0 ? 0.04f : 0f) + keySize <= 0.8801f);
        }
        Assert.Equal((0f, 0.44f), DeckHotkeyFace.Sizes(System.Array.Empty<string>(), "0"));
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
