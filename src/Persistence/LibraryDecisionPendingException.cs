using System;

namespace Nexus.Service.Persistence;

/// <summary>Thrown by a library mutator or export while another account's library awaits the signed-in account's decision. Not an InvalidOperationException, so a route's validation catch cannot turn it into a 400.</summary>
public sealed class LibraryDecisionPendingException : Exception
{
    public LibraryDecisionPendingException()
        : base("library_decision_pending")
    {
    }
}
