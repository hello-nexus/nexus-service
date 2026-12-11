using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using Nexus.Service.Platform;

namespace Nexus.Service.QSeries;

internal enum AdbKeyState { Valid, Missing, Invalid, Unknown }

/// <summary>Locates and checks the host adb user key (<c>adbkey</c>) the adb server signs with.</summary>
internal static class AdbUserKey
{
    internal const string KeyFileName = "adbkey";
    internal const string AsideSuffix = ".nexus-bad";
    private const ushort DosMagic = 0x5A4D;
    private const uint PeMagic = 0x00004550;
    private const ushort MachineI386 = 0x14c;
    private const string BeginMarker = "-----BEGIN ";

    /// <summary>The labels BoringSSL's <c>check_pem</c> accepts for <c>PEM_read_PrivateKey</c>; blocks with any other label are skipped.</summary>
    private static readonly HashSet<string> PrivateKeyLabels = new(StringComparer.Ordinal)
    {
        "PRIVATE KEY", "ENCRYPTED PRIVATE KEY", "RSA PRIVATE KEY", "EC PRIVATE KEY", "DSA PRIVATE KEY", "ANY PRIVATE KEY",
    };

    /// <summary>The <c>.android</c> directory the adb at <paramref name="adbPath"/> really reads.</summary>
    internal static string ResolveKeyDirectory(string adbPath)
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!OperatingSystem.IsWindows()) return Path.Combine(profile, ".android");
        return MapKeyDirectory(
            profile,
            Environment.GetFolderPath(Environment.SpecialFolder.System),
            Environment.GetFolderPath(Environment.SpecialFolder.SystemX86),
            Environment.Is64BitOperatingSystem,
            IsPe32I386(adbPath));
    }

    /// <summary>
    /// A 32-bit adb on 64-bit Windows runs under WOW64 file-system redirection, so the
    /// LocalSystem profile it names under system32 is stored under SysWOW64.
    /// </summary>
    internal static string MapKeyDirectory(string userProfile, string systemDir, string systemX86Dir, bool is64BitOs, bool adbIs32Bit)
    {
        var dir = Path.Combine(userProfile, ".android");
        if (!is64BitOs || !adbIs32Bit || string.IsNullOrEmpty(systemDir) || string.IsNullOrEmpty(systemX86Dir))
            return dir;
        var prefix = systemDir.TrimEnd('\\', '/');
        if (!userProfile.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return dir;
        var rest = userProfile.Substring(prefix.Length);
        if (rest.Length > 0 && rest[0] is not ('\\' or '/')) return dir;
        return Path.Combine(systemX86Dir.TrimEnd('\\', '/') + rest, ".android");
    }

    /// <summary>True when the file is a PE image whose COFF machine field is i386.</summary>
    internal static bool IsPe32I386(string path)
    {
        try
        {
            using var fs = File.OpenRead(path);
            using var reader = new BinaryReader(fs);
            if (fs.Length < 0x40 || reader.ReadUInt16() != DosMagic) return false;
            fs.Position = 0x3C;
            var peOffset = reader.ReadInt32();
            if (peOffset <= 0 || peOffset > fs.Length - 6) return false;
            fs.Position = peOffset;
            if (reader.ReadUInt32() != PeMagic) return false;
            return reader.ReadUInt16() == MachineI386;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Whether adb can load <c>adbkey</c> in <paramref name="keyDir"/>.</summary>
    internal static AdbKeyState Check(string keyDir, out string reason)
    {
        reason = string.Empty;
        var path = Path.Combine(keyDir, KeyFileName);
        if (!File.Exists(path)) return AdbKeyState.Missing;
        byte[] bytes;
        try
        {
            bytes = File.ReadAllBytes(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            reason = $"{ex.GetType().Name}: {ex.Message}";
            return AdbKeyState.Unknown;
        }
        return Classify(Encoding.Latin1.GetString(bytes), out reason);
    }

    /// <summary>
    /// Mirrors adb's BoringSSL <c>PEM_read_PrivateKey</c>: the first block whose BEGIN line starts a
    /// line and carries a private-key label is the key; other blocks are skipped; a BOM or UTF-16
    /// text hides every BEGIN line (NO_START_LINE). adb then requires RSA.
    /// </summary>
    internal static AdbKeyState Classify(string text, out string reason)
    {
        reason = string.Empty;
        if (text.Length == 0)
        {
            reason = "empty file";
            return AdbKeyState.Invalid;
        }
        for (var i = 0; i < text.Length; i = NextLine(text, i))
        {
            if (string.CompareOrdinal(text, i, BeginMarker, 0, BeginMarker.Length) != 0) continue;
            var labelEnd = text.IndexOf("-----", i + BeginMarker.Length, StringComparison.Ordinal);
            if (labelEnd < 0) break;
            var label = text.Substring(i + BeginMarker.Length, labelEnd - i - BeginMarker.Length);
            if (!PrivateKeyLabels.Contains(label)) continue;
            if (!PemEncoding.TryFind(text.AsSpan(i), out var fields) || fields.Location.Start.Value != 0)
            {
                if (text.IndexOf($"-----END {label}-----", i, StringComparison.Ordinal) < 0)
                {
                    reason = $"'{label}' block has no END line";
                    return AdbKeyState.Invalid;
                }
                reason = $"'{label}' block uses PEM features this check does not parse";
                return AdbKeyState.Unknown;
            }
            using var rsa = RSA.Create();
            try
            {
                rsa.ImportFromPem(text.AsSpan(i, fields.Location.End.Value));
                return AdbKeyState.Valid;
            }
            catch (Exception ex) when (ex is CryptographicException or ArgumentException)
            {
                reason = $"'{label}' block does not load as an RSA private key ({ex.GetType().Name})";
                return AdbKeyState.Invalid;
            }
        }
        reason = "no private key PEM block at a line start";
        return AdbKeyState.Invalid;
    }

    private static int NextLine(string text, int from)
    {
        var nl = text.IndexOf('\n', from);
        return nl < 0 ? text.Length : nl + 1;
    }

    /// <summary>
    /// Renames <c>adbkey</c> then <c>adbkey.pub</c> to the first free <c>.nexus-bad</c> name pair,
    /// recording each completed move in <paramref name="moved"/> (filled even when a later move throws).
    /// </summary>
    internal static void MoveAside(string keyDir, List<string> moved)
    {
        var key = Path.Combine(keyDir, KeyFileName);
        var pub = key + ".pub";
        static string Target(string file, int n) => file + AsideSuffix + (n == 1 ? string.Empty : "-" + n);
        var free = 1;
        while (File.Exists(Target(key, free)) || File.Exists(Target(pub, free))) free++;
        foreach (var file in new[] { key, pub })
        {
            if (!File.Exists(file)) continue;
            var target = Target(file, free);
            File.Move(file, target);
            moved.Add($"{Path.GetFileName(file)} -> {Path.GetFileName(target)}");
        }
    }
}

/// <summary>
/// Run-scoped policy: a Valid, Missing or Unknown key is left alone; an Invalid one
/// is moved aside at most once per run, since adb only generates a key when none exists.
/// </summary>
internal sealed class AdbUserKeyGuard
{
    private readonly Action<string> _log;
    private readonly HashSet<string> _loggedStates = new(StringComparer.Ordinal);
    private readonly HashSet<string> _unauthorizedChecked = new(StringComparer.OrdinalIgnoreCase);
    private bool _moveAttempted;

    internal AdbUserKeyGuard(Action<string>? log = null) => _log = log ?? ServiceLog.Info;

    /// <summary>True when an invalid key was moved aside and the adb server must (re)start to generate a new one.</summary>
    internal bool EnsureUsable(string keyDir)
    {
        var state = AdbUserKey.Check(keyDir, out var reason);
        if (state != AdbKeyState.Invalid || _moveAttempted)
        {
            var detail = reason.Length > 0 ? $" ({reason})" : string.Empty;
            var left = state == AdbKeyState.Invalid ? "; already set aside once this run, leaving it" : string.Empty;
            if (_loggedStates.Add($"{state}|{keyDir}"))
                _log($"[qseries-adb-key] dir={keyDir} state={state}{detail}{left}");
            return false;
        }
        _moveAttempted = true;
        var moved = new List<string>();
        try
        {
            AdbUserKey.MoveAside(keyDir, moved);
            _log($"[qseries-adb-key] dir={keyDir} state=Invalid ({reason}); moved {string.Join(", ", moved)}; adb server restarts to generate a new key");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log($"[qseries-adb-key] dir={keyDir} state=Invalid ({reason}); moved [{string.Join(", ", moved)}], then failed: {ex.GetType().Name}: {ex.Message}");
        }
        return !File.Exists(Path.Combine(keyDir, AdbUserKey.KeyFileName));
    }

    /// <summary>First unauthorized sighting of <paramref name="serial"/> this run: checks the key and calls <paramref name="restartServer"/> after a move.</summary>
    internal void NoteUnauthorized(string serial, Func<string> keyDir, Action restartServer)
    {
        if (!_unauthorizedChecked.Add(serial)) return;
        if (EnsureUsable(keyDir())) restartServer();
    }
}
