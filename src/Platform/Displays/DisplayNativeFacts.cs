using System;
using System.Text;

namespace Nexus.Service.Platform.Displays;

/// <summary>What a display states about itself, unlike the current OS mode, which the user can change.</summary>
public sealed class DisplayNativeFacts
{
    /// <summary>Native pixels; 0 when unreadable.</summary>
    public int Width { get; set; }
    public int Height { get; set; }
    /// <summary>The product name in the EDID, which Windows does not report as the display's name; "" when absent.</summary>
    public string ProductName { get; set; } = "";
    /// <summary>The Meridian's USB touch digitizer is attached. Read only when the native size is not.</summary>
    public bool MeridianTouchPresent { get; set; }

    public bool HasSize => Width > 0 && Height > 0;

    /// <summary>Size from the preferred detailed timing and name from the 0xFC descriptor; empty when the blob is not a base EDID block.</summary>
    public static DisplayNativeFacts FromEdid(ReadOnlySpan<byte> edid)
    {
        var facts = new DisplayNativeFacts();
        if (EdidFingerprint.FromEdid(edid) is null) return facts;
        // A zero pixel clock marks a display descriptor, not a timing.
        if (edid[54] != 0 || edid[55] != 0)
        {
            facts.Width = edid[56] | ((edid[58] & 0xF0) << 4);
            facts.Height = edid[59] | ((edid[61] & 0xF0) << 4);
        }
        for (var offset = 54; offset <= 108; offset += 18)
        {
            if (edid[offset] != 0 || edid[offset + 1] != 0 || edid[offset + 2] != 0 || edid[offset + 3] != 0xFC) continue;
            facts.ProductName = Encoding.ASCII.GetString(edid.Slice(offset + 5, 13)).Split('\n', '\0')[0].Trim();
            break;
        }
        return facts;
    }
}
