using Nexus.Service.Security;

namespace Nexus.Service.Tests.Security;

/// <summary>In-memory stand-in for the Keychain item that holds the token key.</summary>
internal sealed class FakeMacKeyStore : IMacKeyStore
{
    public byte[]? Stored { get; set; }

    /// <summary>The Keychain is locked: nothing can be read or added until it opens.</summary>
    public bool Locked { get; set; }

    /// <summary>The item exists and belongs to a differently signed build.</summary>
    public bool Refused { get; set; }

    /// <summary>The Keychain accepts no new item.</summary>
    public bool RefuseCreate { get; set; }

    /// <summary>The Keychain claims success and keeps nothing.</summary>
    public bool DropCreated { get; set; }
    public int Reads { get; private set; }
    public int Creates { get; private set; }

    public MacKeyRead Read(out byte[]? key)
    {
        Reads++;
        key = null;
        if (Locked)
        {
            return MacKeyRead.Unavailable;
        }
        if (Refused)
        {
            return MacKeyRead.Refused;
        }
        if (Stored is null)
        {
            return MacKeyRead.Missing;
        }
        key = (byte[])Stored.Clone();
        return MacKeyRead.Found;
    }

    public bool Create(byte[] key)
    {
        Creates++;
        if (RefuseCreate || Locked || Refused || Stored is not null)
        {
            return false;
        }
        if (!DropCreated)
        {
            Stored = (byte[])key.Clone();
        }
        return true;
    }
}
