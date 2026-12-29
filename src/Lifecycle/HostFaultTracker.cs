using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Nexus.Service.Lifecycle;

/// <summary>
/// Records that the host stopped because a BackgroundService threw. The host then runs a normal
/// StopApplication and the process would exit 0, which launchd (SuccessfulExit=false) and the SCM
/// recovery policy both read as a deliberate stop. A faulted host exits non-zero instead.
/// </summary>
internal sealed class HostFaultTracker
{
    internal static readonly HostFaultTracker Shared = new();

    private const string HostCategory = "Microsoft.Extensions.Hosting.Internal.Host";
    private const int BackgroundServiceStoppingHostEventId = 10;

    private volatile bool _faulted;
    private volatile bool _stopping;

    public bool Faulted => _faulted;

    public int ExitCode => _faulted ? 1 : 0;

    /// <summary>True once a deliberate stop has begun tearing the service down.</summary>
    public bool Stopping => _stopping;

    /// <summary>
    /// Freezes the verdict. A service that throws while a deliberate stop tears it down logs the same
    /// entry as a real fault; a real fault logs it before StopApplication, so it is already recorded.
    /// </summary>
    internal void BeginStopping() => _stopping = true;

    internal void LatchOnStopping(IHostApplicationLifetime lifetime) =>
        lifetime.ApplicationStopping.Register(BeginStopping);

    internal void Observe(string category, LogLevel level, EventId eventId)
    {
        if (_stopping)
        {
            return;
        }

        if (level == LogLevel.Critical && eventId.Id == BackgroundServiceStoppingHostEventId && category == HostCategory)
        {
            _faulted = true;
        }
    }

    internal sealed class Provider(HostFaultTracker tracker) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new Observer(tracker, categoryName);

        public void Dispose()
        {
        }

        private sealed class Observer(HostFaultTracker tracker, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => logLevel == LogLevel.Critical;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
                => tracker.Observe(category, logLevel, eventId);
        }
    }
}
