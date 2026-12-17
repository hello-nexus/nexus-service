using System;
using System.Security.Cryptography;
using System.Text;

namespace Nexus.Service.Assist.Audit;

/// <summary>Marks whose session a receipt records, as a hash because an exported receipt may be handed to others.</summary>
public static class AuditReceiptOwner
{
    private const int TagBytes = 16;

    public static string? Tag(string? userId) => string.IsNullOrEmpty(userId)
        ? null
        : Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(userId.ToUpperInvariant())).AsSpan(0, TagBytes));
}
