using System.Collections.Generic;

namespace Nexus.Service.Scan;

/// <summary>One access-control entry reduced to what the administrator-only test needs; Rights uses the FileSystemRights bits.</summary>
public readonly record struct ScanAce(string Sid, bool Allow, int Rights, bool InheritOnly);

public static class ScanAcl
{
    private const int WriteData = 0x2;
    private const int AppendData = 0x4;
    private const int WriteExtendedAttributes = 0x10;
    private const int DeleteSubdirectoriesAndFiles = 0x40;
    private const int WriteAttributes = 0x100;
    private const int Delete = 0x10000;
    private const int ChangePermissions = 0x40000;
    private const int TakeOwnership = 0x80000;
    private const int GenericAll = 0x10000000;
    private const int GenericWrite = 0x40000000;

    private const int Modifying = WriteData | AppendData | WriteExtendedAttributes | DeleteSubdirectoriesAndFiles | WriteAttributes
        | Delete | ChangePermissions | TakeOwnership | GenericAll | GenericWrite;

    private static readonly HashSet<string> Trusted = new(System.StringComparer.OrdinalIgnoreCase)
    {
        "S-1-5-18",
        "S-1-5-32-544",
        "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464",
    };

    /// <summary>True when SYSTEM, Administrators or TrustedInstaller owns the object and no one else is allowed to modify it: an owner can always rewrite the DACL.</summary>
    public static bool IsAdminOnly(IEnumerable<ScanAce> aces, string? ownerSid)
    {
        if (ownerSid is null || !Trusted.Contains(ownerSid))
        {
            return false;
        }
        foreach (var ace in aces)
        {
            if (ace.Allow && !ace.InheritOnly && (ace.Rights & Modifying) != 0 && !Trusted.Contains(ace.Sid))
            {
                return false;
            }
        }
        return true;
    }
}
