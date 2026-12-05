using System;

namespace Nexus.Service.Persistence;

/// <summary>Thrown by a library mutator or export while the library awaits a decision (library_decision_pending) or a restore of the owner's profile (library_restore_pending). Not an InvalidOperationException, so a route's validation catch cannot turn it into a 400.</summary>
public sealed class LibraryDecisionPendingException : Exception
{
    public LibraryDecisionPendingException(string code = "library_decision_pending")
        : base(code)
    {
    }

    public string Code => Message;
}
