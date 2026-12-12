using System.Text.RegularExpressions;

namespace Nexus.Service.Scan;

public static partial class ScanStorePackage
{
    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9.\-]*_[0-9.]+_[A-Za-z0-9]+_[A-Za-z0-9\-]*_[a-z0-9]{13}$", RegexOptions.CultureInvariant)]
    private static partial Regex FullName();

    /// <summary>A package full name is name_version_arch_resource_publisherid; anything else never reaches the remover.</summary>
    public static bool IsValidFullName(string? value) => value is { Length: > 0 and <= 200 } && FullName().IsMatch(value);
}
