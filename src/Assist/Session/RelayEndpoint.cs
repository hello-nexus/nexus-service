using System;
using System.Net;

namespace Nexus.Service.Assist.Session;

/// <summary>The support relay address nexus-api returns with an offer.</summary>
public readonly record struct RelayEndpoint(string Host, int Port, string Path)
{
    public const string RequiredPath = "/ws/support";

    public static bool TryParseStrictWss(string? rawUrl, out RelayEndpoint endpoint)
    {
        endpoint = default;
        if (string.IsNullOrWhiteSpace(rawUrl) || rawUrl.Length > 512)
            return false;

        // Reject any ASCII control chars, whitespace, non-ASCII, backslashes, or percent-encoding.
        for (var i = 0; i < rawUrl.Length; i++)
        {
            var ch = rawUrl[i];
            if (ch < 0x21 || ch >= 0x7F || ch == '\\' || ch == '%')
                return false;
        }

        if (rawUrl.Contains('@', StringComparison.Ordinal) ||
            rawUrl.Contains('?', StringComparison.Ordinal) ||
            rawUrl.Contains('#', StringComparison.Ordinal))
        {
            return false;
        }

        // Require exact lowercase wss:// scheme and check raw path portion before Uri.TryCreate normalizes dot-segments.
        if (!rawUrl.StartsWith("wss://", StringComparison.Ordinal))
            return false;
        var pathStart = rawUrl.IndexOf('/', "wss://".Length);
        if (pathStart < 0)
            return false;
        var rawPath = rawUrl.Substring(pathStart);
        var rawSegments = rawPath.Split('/');
        for (var i = 0; i < rawSegments.Length; i++)
        {
            if (rawSegments[i] is "." or "..")
                return false;
        }

        if (!Uri.TryCreate(rawUrl, UriKind.Absolute, out var uri))
            return false;

        if (!string.Equals(uri.Scheme, "wss", StringComparison.Ordinal))
            return false;

        // Reject userinfo (user:pass@), query strings, and fragments.
        if (!string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
            return false;

        var host = uri.Host;
        if (string.IsNullOrWhiteSpace(host))
            return false;

        var normalizedHost = host.TrimEnd('.');
        if (string.IsNullOrEmpty(normalizedHost))
            return false;

        // Reject IP literals (IPv4/IPv6) and localhost (including trailing root dot).
        if (uri.HostNameType is UriHostNameType.IPv4 or UriHostNameType.IPv6)
        {
            return false;
        }
        if (IPAddress.TryParse(normalizedHost, out _))
        {
            return false;
        }
        if (string.Equals(normalizedHost, "localhost", StringComparison.OrdinalIgnoreCase) ||
            normalizedHost.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var port = uri.IsDefaultPort ? 443 : uri.Port;
        if (port <= 0 || port > 65535)
        {
            return false;
        }

        var path = uri.AbsolutePath;
        if (!string.Equals(path, RequiredPath, StringComparison.Ordinal) ||
            !string.Equals(path, rawPath, StringComparison.Ordinal))
        {
            return false;
        }

        endpoint = new RelayEndpoint(normalizedHost.ToLowerInvariant(), port, path);
        return true;
    }
}
