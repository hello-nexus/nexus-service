namespace Nexus.Service.Lifecycle;

/// <summary>What this build ships. The csproj WINGMAN define is the only source; source gates use
/// <c>#if WINGMAN</c> where code must not compile into a public build, and this flag where a test
/// or a runtime check needs to read the same answer.</summary>
public static class BuildFlavor
{
#if WINGMAN
    public static bool Wingman { get; } = true;
#else
    public static bool Wingman { get; } = false;
#endif
}
