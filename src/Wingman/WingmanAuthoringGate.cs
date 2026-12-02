using Nexus.Service.Mcp;

namespace Nexus.Service.Wingman;

/// <summary>Whether the active Wingman provider may author widgets. WingmanService sets it from
/// <see cref="IWingmanProvider.SupportsAuthoring"/>; the widget tools read it, so a provider without the
/// flag never sees them advertised and cannot call them.</summary>
public sealed class WingmanAuthoringGate
{
    private volatile bool _active;

    public bool Active
    {
        get => _active;
        set => _active = value;
    }
}

/// <summary>Marks an MCP tool that exists only for a provider with authoring support, and only on the Wingman scope.</summary>
public interface IWingmanAuthoringTool : IMcpTool
{
    bool Active { get; }
}
