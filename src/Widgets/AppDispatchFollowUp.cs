using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Nexus.Service.Widgets;

/// <summary>
/// Work a host action wants to run only after its reply has reached the app. The dispatch route runs
/// it from <c>Response.OnCompleted</c>, which fires once the response has been written. An action whose
/// effect restarts the calling app (a profile switch) uses it so the app sees its result first.
/// One instance per request.
/// </summary>
public sealed class AppDispatchFollowUp
{
    private readonly List<Func<Task>> _work = new();

    public void Add(Func<Task> work)
    {
        lock (_work)
        {
            _work.Add(work);
        }
    }

    public async Task RunAsync()
    {
        Func<Task>[] work;
        lock (_work)
        {
            work = _work.ToArray();
            _work.Clear();
        }
        foreach (var w in work)
        {
            try
            {
                await w().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Nexus.Service.Platform.ServiceLog.Warn($"[apps] a follow-up after a host action failed: {ex.Message}");
            }
        }
    }
}
