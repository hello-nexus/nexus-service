using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using Nexus.Service.QSeries;
using Xunit;

namespace Nexus.Service.Tests.QSeries;

public sealed class AdbUserKeyTests : IDisposable
{
    private const string Sys32 = @"C:\WINDOWS\system32";
    private const string SysWow = @"C:\WINDOWS\SysWOW64";
    private const string SystemProfile = @"C:\WINDOWS\system32\config\systemprofile";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "nexus-adbkey-" + Guid.NewGuid().ToString("N"));

    public AdbUserKeyTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private string KeyPath => Path.Combine(_dir, AdbUserKey.KeyFileName);

    private static string ValidPem()
    {
        using var rsa = RSA.Create(2048);
        return rsa.ExportPkcs8PrivateKeyPem();
    }

    [Fact]
    public void Thirty_two_bit_adb_on_64_bit_os_maps_the_system_profile_to_syswow64()
    {
        var dir = AdbUserKey.MapKeyDirectory(SystemProfile, Sys32, SysWow, is64BitOs: true, adbIs32Bit: true);
        Assert.Equal(Path.Combine(@"C:\WINDOWS\SysWOW64\config\systemprofile", ".android"), dir);
    }

    [Fact]
    public void Sixty_four_bit_adb_keeps_the_system_profile()
    {
        var dir = AdbUserKey.MapKeyDirectory(SystemProfile, Sys32, SysWow, is64BitOs: true, adbIs32Bit: false);
        Assert.Equal(Path.Combine(SystemProfile, ".android"), dir);
    }

    [Fact]
    public void Thirty_two_bit_os_keeps_the_system_profile()
    {
        var dir = AdbUserKey.MapKeyDirectory(SystemProfile, Sys32, Sys32, is64BitOs: false, adbIs32Bit: true);
        Assert.Equal(Path.Combine(SystemProfile, ".android"), dir);
    }

    [Theory]
    [InlineData(@"C:\Users\alice")]
    [InlineData(@"C:\WINDOWS\system32x\profile")]
    public void Profile_outside_system32_is_unchanged(string profile)
    {
        var dir = AdbUserKey.MapKeyDirectory(profile, Sys32, SysWow, is64BitOs: true, adbIs32Bit: true);
        Assert.Equal(Path.Combine(profile, ".android"), dir);
    }

    [Fact]
    public void Pe_header_machine_field_identifies_i386()
    {
        var pe32 = Path.Combine(_dir, "x86.exe");
        var pe64 = Path.Combine(_dir, "x64.exe");
        File.WriteAllBytes(pe32, FakePe(0x14c));
        File.WriteAllBytes(pe64, FakePe(0x8664));
        File.WriteAllText(Path.Combine(_dir, "text.exe"), "not a pe");

        Assert.True(AdbUserKey.IsPe32I386(pe32));
        Assert.False(AdbUserKey.IsPe32I386(pe64));
        Assert.False(AdbUserKey.IsPe32I386(Path.Combine(_dir, "text.exe")));
        Assert.False(AdbUserKey.IsPe32I386(Path.Combine(_dir, "missing.exe")));
    }

    private static byte[] FakePe(ushort machine)
    {
        var bytes = new byte[0x100];
        bytes[0] = (byte)'M';
        bytes[1] = (byte)'Z';
        BitConverter.GetBytes(0x80).CopyTo(bytes, 0x3C);
        "PE\0\0"u8.ToArray().CopyTo(bytes, 0x80);
        BitConverter.GetBytes(machine).CopyTo(bytes, 0x84);
        return bytes;
    }

    [Fact]
    public void Generated_pkcs8_key_is_valid()
    {
        File.WriteAllText(KeyPath, ValidPem());
        Assert.Equal(AdbKeyState.Valid, AdbUserKey.Check(_dir, out _));
    }

    [Fact]
    public void Missing_key_is_missing()
    {
        Assert.Equal(AdbKeyState.Missing, AdbUserKey.Check(_dir, out _));
    }

    [Fact]
    public void Empty_key_is_invalid()
    {
        File.WriteAllText(KeyPath, string.Empty);
        Assert.Equal(AdbKeyState.Invalid, AdbUserKey.Check(_dir, out _));
    }

    [Fact]
    public void Truncated_key_is_invalid()
    {
        var pem = ValidPem();
        File.WriteAllText(KeyPath, pem[..(pem.Length / 2)]);
        Assert.Equal(AdbKeyState.Invalid, AdbUserKey.Check(_dir, out _));
    }

    [Fact]
    public void Key_with_truncated_body_but_both_armor_lines_is_invalid()
    {
        var lines = ValidPem().Split('\n');
        File.WriteAllText(KeyPath, string.Join('\n', lines[0], lines[1], lines[^2], lines[^1]));
        Assert.Equal(AdbKeyState.Invalid, AdbUserKey.Check(_dir, out _));
    }

    [Fact]
    public void Pkcs1_and_crlf_keys_are_valid()
    {
        using var rsa = RSA.Create(2048);
        Assert.Equal(AdbKeyState.Valid, AdbUserKey.Classify(rsa.ExportRSAPrivateKeyPem(), out _));
        Assert.Equal(AdbKeyState.Valid, AdbUserKey.Classify(ValidPem().Replace("\n", "\r\n"), out _));
    }

    [Fact]
    public void First_private_key_block_wins_and_other_blocks_are_skipped()
    {
        using var rsa = RSA.Create(2048);
        var pub = rsa.ExportSubjectPublicKeyInfoPem();
        var key = rsa.ExportPkcs8PrivateKeyPem();
        Assert.Equal(AdbKeyState.Valid, AdbUserKey.Classify(pub + "\n" + key, out _));
        Assert.Equal(AdbKeyState.Valid, AdbUserKey.Classify("comment line\n" + key + "\n" + pub + "\n", out _));
    }

    [Fact]
    public void Private_block_with_a_label_adb_skips_does_not_hide_the_key()
    {
        const string openssh = "-----BEGIN OPENSSH PRIVATE KEY-----\nAAAA\n-----END OPENSSH PRIVATE KEY-----\n";
        Assert.Equal(AdbKeyState.Valid, AdbUserKey.Classify(openssh + ValidPem(), out _));
        Assert.Equal(AdbKeyState.Invalid, AdbUserKey.Classify(openssh, out _));
    }

    [Fact]
    public void Bom_or_utf16_text_hides_the_begin_line()
    {
        var pem = ValidPem();
        var bom = new byte[] { 0xEF, 0xBB, 0xBF };
        File.WriteAllBytes(KeyPath, [.. bom, .. System.Text.Encoding.ASCII.GetBytes(pem)]);
        Assert.Equal(AdbKeyState.Invalid, AdbUserKey.Check(_dir, out _));
        File.WriteAllBytes(KeyPath, System.Text.Encoding.Unicode.GetBytes(pem));
        Assert.Equal(AdbKeyState.Invalid, AdbUserKey.Check(_dir, out _));
    }

    [Fact]
    public void Non_rsa_private_key_is_invalid()
    {
        using var ec = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Assert.Equal(AdbKeyState.Invalid, AdbUserKey.Classify(ec.ExportPkcs8PrivateKeyPem(), out _));
    }

    [Fact]
    public void Block_with_pem_headers_is_unknown_and_left_alone()
    {
        var lines = ValidPem().Replace("PRIVATE KEY", "RSA PRIVATE KEY").Split('\n');
        var withHeader = string.Join('\n', [lines[0], "Comment: x", "", .. lines[1..]]);
        Assert.Equal(AdbKeyState.Unknown, AdbUserKey.Classify(withHeader, out _));
    }

    [Fact]
    public void Valid_key_is_left_byte_and_time_identical()
    {
        File.WriteAllText(KeyPath, ValidPem());
        File.WriteAllText(KeyPath + ".pub", "pub");
        var stamp = new DateTime(2024, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(KeyPath, stamp);
        var before = File.ReadAllBytes(KeyPath);
        var log = new List<string>();
        var guard = new AdbUserKeyGuard(log.Add);
        var restarts = 0;

        Assert.False(guard.EnsureUsable(_dir));
        guard.NoteUnauthorized("SERIAL", () => _dir, () => restarts++);

        Assert.Equal(before, File.ReadAllBytes(KeyPath));
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(KeyPath));
        Assert.True(File.Exists(KeyPath + ".pub"));
        Assert.Equal(0, restarts);
        Assert.Equal([$"[qseries-adb-key] dir={_dir} state=Valid"], log);
    }

    [Fact]
    public void Missing_key_is_left_alone()
    {
        var guard = new AdbUserKeyGuard(_ => { });
        var restarts = 0;
        guard.NoteUnauthorized("SERIAL", () => _dir, () => restarts++);
        Assert.Equal(0, restarts);
        Assert.Empty(Directory.GetFiles(_dir));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Invalid_key_is_moved_aside_once_and_restart_requested(bool empty)
    {
        var pem = ValidPem();
        File.WriteAllText(KeyPath, empty ? string.Empty : pem[..40]);
        File.WriteAllText(KeyPath + ".pub", "pub");
        var guard = new AdbUserKeyGuard(_ => { });
        var restarts = 0;

        guard.NoteUnauthorized("SERIAL", () => _dir, () => restarts++);

        Assert.Equal(1, restarts);
        Assert.False(File.Exists(KeyPath));
        Assert.False(File.Exists(KeyPath + ".pub"));
        Assert.True(File.Exists(KeyPath + AdbUserKey.AsideSuffix));
        Assert.True(File.Exists(KeyPath + ".pub" + AdbUserKey.AsideSuffix));

        File.WriteAllText(KeyPath, string.Empty);
        guard.NoteUnauthorized("OTHER", () => _dir, () => restarts++);
        Assert.False(guard.EnsureUsable(_dir));
        Assert.Equal(1, restarts);
        Assert.True(File.Exists(KeyPath));
    }

    [Fact]
    public void Repeat_sightings_of_one_serial_check_once()
    {
        var guard = new AdbUserKeyGuard(_ => { });
        var probes = 0;
        guard.NoteUnauthorized("SERIAL", () => { probes++; return _dir; }, () => { });
        guard.NoteUnauthorized("SERIAL", () => { probes++; return _dir; }, () => { });
        Assert.Equal(1, probes);
    }

    [Fact]
    public void Move_aside_takes_the_next_free_name()
    {
        File.WriteAllText(KeyPath + AdbUserKey.AsideSuffix, "old");
        File.WriteAllText(KeyPath, string.Empty);

        var moved = new List<string>();
        AdbUserKey.MoveAside(_dir, moved);

        Assert.Equal(["adbkey -> adbkey.nexus-bad-2"], moved);
        Assert.Equal("old", File.ReadAllText(KeyPath + AdbUserKey.AsideSuffix));
        Assert.True(File.Exists(KeyPath + AdbUserKey.AsideSuffix + "-2"));
    }
}
