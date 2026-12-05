using System;

namespace Nexus.Service.Persistence;

/// <summary>Thrown by a profile switch, create or delete while another account's library awaits the signed-in account's decision.</summary>
public sealed class LibraryDecisionPendingException : InvalidOperationException
{
    public LibraryDecisionPendingException()
        : base("library_decision_pending")
    {
    }
}
