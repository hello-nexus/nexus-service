using Xunit;

namespace Nexus.Service.Tests;

/// <summary>Serializes test classes that set the static GalleryUserAccess seams.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class GalleryUserAccessCollection
{
    public const string Name = "GalleryUserAccess";
}
