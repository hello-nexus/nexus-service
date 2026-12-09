using System.Collections.Generic;
using System.Linq;

namespace Nexus.Service.Diagnostics.Storage;

/// <summary>A Storage Space volume (its disk number) and the disk numbers of its pool's physical members.</summary>
public sealed record StorageSpaceMembers(uint SpaceDiskNumber, IReadOnlyList<uint> MemberDiskNumbers);

/// <summary>A pool member no listed drive covers, to be read through its own disk under the given space entry.</summary>
public sealed record UnlistedSpaceMember(uint DiskNumber, string SpaceId);

public static class StorageSpaceLayout
{
    /// <summary>Quotes a key value for a WQL object path, escaping backslash and double quote with a backslash.</summary>
    public static string WqlKey(string value) => "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

    /// <summary>
    /// Marks each listed drive that is a pool member with the id of its space entry, and returns the members no listed
    /// drive covers. <paramref name="diskNumbers"/> holds each drive's disk number, index for index. A pool with several
    /// spaces lists its members under the lowest-numbered listed one, so each member appears once.
    /// </summary>
    public static IReadOnlyList<UnlistedSpaceMember> Assign(List<SmartDriveInfo> drives, IReadOnlyList<uint?> diskNumbers, IEnumerable<StorageSpaceMembers> spaces)
    {
        var indexByNumber = new Dictionary<uint, int>();
        for (var i = 0; i < drives.Count; i++)
        {
            if (diskNumbers[i] is uint n) indexByNumber.TryAdd(n, i);
        }

        var unlisted = new List<UnlistedSpaceMember>();
        var placed = new HashSet<uint>();
        foreach (var space in spaces.OrderBy(s => s.SpaceDiskNumber))
        {
            if (!indexByNumber.TryGetValue(space.SpaceDiskNumber, out var spaceIndex)) continue;
            var spaceId = drives[spaceIndex].Id;
            foreach (var member in space.MemberDiskNumbers.OrderBy(m => m))
            {
                if (member == space.SpaceDiskNumber || !placed.Add(member)) continue;
                if (indexByNumber.TryGetValue(member, out var memberIndex))
                    drives[memberIndex] = drives[memberIndex] with { MemberOf = spaceId };
                else
                    unlisted.Add(new UnlistedSpaceMember(member, spaceId));
            }
        }
        return unlisted;
    }

    /// <summary>Ids of the spaces whose members are listed; such a space is assessed through its members.</summary>
    public static HashSet<string> SpacesWithMembers(IEnumerable<SmartDriveInfo> drives) =>
        drives.Where(d => d.MemberOf is not null).Select(d => d.MemberOf!).ToHashSet(System.StringComparer.Ordinal);
}
