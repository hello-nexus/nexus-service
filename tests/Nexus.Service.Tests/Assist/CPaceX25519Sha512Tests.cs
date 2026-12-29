using System;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Security.Cryptography;
using System.Threading.Tasks;
using Nexus.Service.Assist.Crypto;
using BcX25519 = Org.BouncyCastle.Math.EC.Rfc7748.X25519;

namespace Nexus.Service.Tests.Assist;

public class CPaceX25519Sha512Tests
{
    private static readonly BigInteger PrimeP = (BigInteger.One << 255) - 19;
    private static readonly BigInteger CurveA = 486662;
    private static readonly BigInteger CurveAHalf = 243331;

    private static byte[] FromHex(string hex) =>
        Convert.FromHexString(hex.Replace(" ", "").Replace("\n", "").Replace("\r", ""));

    private static string Hex(ReadOnlySpan<byte> data) => Convert.ToHexStringLower(data);

    [Fact]
    public void Rfc7748_Section52_SingleAnd1000IterationVectors()
    {
        var s1 = FromHex("a546e36bf0527c9d3b16154b82465edd62144c0ac1fc5a18506a2244ba449ac4");
        var u1 = FromHex("e6db6867583030db3594c1a424b15f7c726624ec26b3353b10a903a6d0ab1c4c");
        Assert.Equal(
            "c3da55379de9c6908e94ea4df28d084f32eccf03491c71f754b4075577a28552",
            Hex(X25519.ScalarMult(s1, u1)));

        var s2 = FromHex("4b66e9d4d1b4673c5ad22691957d6af5c11b6421e0ea01d42ca4169e7918ba0d");
        var u2 = FromHex("e5210f12786811d3f4b7959d0538ae2c31dbe7106fc03c3efc4cd549c715a493");
        Assert.Equal(
            "95cbde9476e8907d7aade45cb4b873f88b595a68799fa152e6f8f7647aac7957",
            Hex(X25519.ScalarMult(s2, u2)));

        // RFC 7748 Section 5.2 iterative test vector (1 and 1000 iterations)
        var k = new byte[32];
        var u = new byte[32];
        k[0] = 9;
        u[0] = 9;
        var next = new byte[32];

        for (var i = 1; i <= 1000; i++)
        {
            X25519.ScalarMult(k, u, next);
            Buffer.BlockCopy(k, 0, u, 0, 32);
            Buffer.BlockCopy(next, 0, k, 0, 32);

            if (i == 1)
            {
                Assert.Equal(
                    "422c8e7a6227d7bca1350b3e2bb7279f7897b87bb6854b783c60e80311ae3079",
                    Hex(k));
            }
        }

        Assert.Equal(
            "684cf59ba83309552800ef566f2f4d3c1c3887c49360e3875f2eb94d99532c51",
            Hex(k));
    }

    [Fact]
    public void Draft21_AppendixA_EncodingAndTranscriptVectors()
    {
        Assert.Equal("00", Hex(CPaceX25519Sha512.PrependLen(ReadOnlySpan<byte>.Empty)));
        Assert.Equal("0431323334", Hex(CPaceX25519Sha512.PrependLen("1234"u8)));

        var r127 = Enumerable.Range(0, 127).Select(i => (byte)i).ToArray();
        var exp127 = new byte[128];
        exp127[0] = 0x7f;
        r127.CopyTo(exp127, 1);
        Assert.Equal(Hex(exp127), Hex(CPaceX25519Sha512.PrependLen(r127)));

        var r128 = Enumerable.Range(0, 128).Select(i => (byte)i).ToArray();
        var exp128 = new byte[130];
        exp128[0] = 0x80;
        exp128[1] = 0x01;
        r128.CopyTo(exp128, 2);
        Assert.Equal(Hex(exp128), Hex(CPaceX25519Sha512.PrependLen(r128)));

        Assert.Equal(
            "043132333401350003363738",
            Hex(CPaceX25519Sha512.LvCat("1234"u8.ToArray(), "5"u8.ToArray(), Array.Empty<byte>(), "678"u8.ToArray())));

        Assert.False(CPaceX25519Sha512.LexicographicallyLarger(new byte[] { 0 }, new byte[] { 0, 0 }));
        Assert.True(CPaceX25519Sha512.LexicographicallyLarger(new byte[] { 1 }, new byte[] { 0, 0 }));
        Assert.True(CPaceX25519Sha512.LexicographicallyLarger(new byte[] { 0, 0 }, new byte[] { 0 }));
        Assert.False(CPaceX25519Sha512.LexicographicallyLarger(new byte[] { 0, 0 }, new byte[] { 1 }));
        Assert.False(CPaceX25519Sha512.LexicographicallyLarger(new byte[] { 0, 1 }, new byte[] { 1 }));
        Assert.False(CPaceX25519Sha512.LexicographicallyLarger("ABCD"u8, "BCD"u8));

        Assert.Equal("6f6342434441424344", Hex(CPaceX25519Sha512.OCat("ABCD"u8, "BCD"u8)));
        Assert.Equal("6f634243444142434445", Hex(CPaceX25519Sha512.OCat("BCD"u8, "ABCDE"u8)));

        Assert.Equal(
            "03313233065061727479410332333406506172747942",
            Hex(CPaceX25519Sha512.TranscriptIr("123"u8, "PartyA"u8, "234"u8, "PartyB"u8)));
        Assert.Equal(
            "043334353606506172747941043233343506506172747942",
            Hex(CPaceX25519Sha512.TranscriptIr("3456"u8, "PartyA"u8, "2345"u8, "PartyB"u8)));

        Assert.Equal(
            "6f6303323334065061727479420331323306506172747941",
            Hex(CPaceX25519Sha512.TranscriptOc("123"u8, "PartyA"u8, "234"u8, "PartyB"u8)));
        Assert.Equal(
            "6f63043334353606506172747941043233343506506172747942",
            Hex(CPaceX25519Sha512.TranscriptOc("3456"u8, "PartyA"u8, "2345"u8, "PartyB"u8)));
    }

    [Fact]
    public void Draft21_AppendixB1_1To7_FullVectors()
    {
        var prs = "Password"u8.ToArray();
        var ci = FromHex("0b415f696e69746961746f720b425f726573706f6e646572");
        var sid = FromHex("7e4b4791d6a8ef019b936c79fb7f2c57");
        var adA = "ADa"u8.ToArray();
        var adB = "ADb"u8.ToArray();
        var ya = FromHex("21b4f4bd9e64ed355c3eb676a28ebedaf6d8f17bdc365995b319097153044080");
        var yb = FromHex("848b0779ff415f0af4ea14df9dd1d3c29ac41d836c7808896c4eba19c51ac40a");

        var genStr = CPaceX25519Sha512.GeneratorString(prs, ci, sid);
        Assert.Equal(
            "0843506163653235350850617373776f72646d" + new string('0', 109 * 2) +
            "180b415f696e69746961746f720b425f726573706f6e646572107e4b4791d6a8ef019b936c79fb7f2c57",
            Hex(genStr));

        var genHash = SHA512.HashData(genStr).AsSpan(0, 32).ToArray();
        Assert.Equal("03998087bdb1a2617bbe25ef5a7c18cd4f84f902328701790958755ee4aed1d3", Hex(genHash));

        var g = CPaceX25519Sha512.CalculateGenerator(prs, ci, sid);
        Assert.Equal("d04bf6d41f6a289632a2e929fa29bebd51092512a7829fdde7d314b62f05a73f", Hex(g));

        using var partyA = CPaceX25519Sha512.Party.CreateInitiatorForTesting(prs, ci, sid, adA, ya);
        using var partyB = CPaceX25519Sha512.Party.CreateResponderForTesting(prs, ci, sid, adB, yb);

        Assert.Equal("1d13c89278cdadd826f6d8d7f887701430f8380ddc17611cdd6dc989ce0c9f32", Hex(partyA.PublicShare));
        Assert.Equal("248cccf6d5cdc3646f0ad593f9e6cef4e69d4945f8372e623512ecea32185623", Hex(partyB.PublicShare));

        var kA = CPaceX25519Sha512.ScalarMultVfy(ya, partyB.PublicShare);
        var kB = CPaceX25519Sha512.ScalarMultVfy(yb, partyA.PublicShare);
        Assert.Equal("5b067effbdc0b2a0e1d907b21ebb25cfedb96a852179a847c37e43ee71322c6b", Hex(kA));
        Assert.Equal(Hex(kA), Hex(kB));

        var trIr = CPaceX25519Sha512.TranscriptIr(partyA.PublicShare, adA, partyB.PublicShare, adB);
        Assert.Equal(
            "201d13c89278cdadd826f6d8d7f887701430f8380ddc17611cdd6dc989ce0c9f320341446120248cccf6d5cdc3646f0ad593f9e6cef4e69d4945f8372e623512ecea3218562303414462",
            Hex(trIr));

        var iskA = partyA.Finish(partyB.PublicShare, adB);
        var iskB = partyB.Finish(partyA.PublicShare, adA);
        const string expectedIskIr = "6e19b875f7a561d6b3ca3dbb9ef42ac55de3e717881018204b8922b4d5e53bb2aa82c300bea7b65d2b671da71922ddf6472301b79bc270adfa8bf413285f2263";
        Assert.Equal(expectedIskIr, Hex(iskA));
        Assert.Equal(expectedIskIr, Hex(iskB));

        using var symA = CPaceX25519Sha512.Party.CreateInitiatorForTesting(prs, ci, sid, adA, ya, parallelMode: true);
        using var symB = CPaceX25519Sha512.Party.CreateResponderForTesting(prs, ci, sid, adB, yb, parallelMode: true);
        var trOc = CPaceX25519Sha512.TranscriptOc(symA.PublicShare, adA, symB.PublicShare, adB);
        Assert.Equal(
            "6f6320248cccf6d5cdc3646f0ad593f9e6cef4e69d4945f8372e623512ecea3218562303414462201d13c89278cdadd826f6d8d7f887701430f8380ddc17611cdd6dc989ce0c9f3203414461",
            Hex(trOc));

        const string expectedIskSy = "eef745e2f6e7ae2b1a1e53da340e777167a07fe150436648c51fb199c11f3cbabfc683a2b48e1af5881940dc398d375c95e6b4ae9948a45b8770de0656382be4";
        Assert.Equal(expectedIskSy, Hex(symA.Finish(symB.PublicShare, adB)));
        Assert.Equal(expectedIskSy, Hex(symB.Finish(symA.PublicShare, adA)));

        Assert.Equal(
            "cbc73f62589bbc96ab6a95ec2363df621e93bc3b0cea83ba6b9571d005fa8f5d2d08f7165622777fa484c02a9e6b20a84ee2dbebae8c53be757dcfc0eebdeb5f",
            Hex(CPaceX25519Sha512.ComputeSidOutput(trIr)));
        Assert.Equal(
            "3a504e9c7f1f7fa7314861e2c487d13f28566f3043f0ca760d22c4911aca0dd8b1f12a7ad0862eb92d08a76120140412ae6b8322e99d75cf1d20d8cfde2b40fe",
            Hex(CPaceX25519Sha512.ComputeSidOutput(trOc)));
    }

    [Fact]
    public void Draft21_AppendixB110_LowOrderAndBit255Vectors()
    {
        var s = FromHex("af46e36bf0527c9d3b16154b82465edd62144c0ac1fc5a18506a2244ba449aff");
        var sid = FromHex("7e4b4791d6a8ef019b936c79fb7f2c57");

        (string Name, string UHex, string QHex, bool MustAbort)[] cases =
        [
            ("u0", "0000000000000000000000000000000000000000000000000000000000000000", "0000000000000000000000000000000000000000000000000000000000000000", true),
            ("u1", "0100000000000000000000000000000000000000000000000000000000000000", "0000000000000000000000000000000000000000000000000000000000000000", true),
            ("u2", "ecffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff7f", "0000000000000000000000000000000000000000000000000000000000000000", true),
            ("u3", "e0eb7a7c3b41b8ae1656e3faf19fc46ada098deb9c32b1fd866205165f49b800", "0000000000000000000000000000000000000000000000000000000000000000", true),
            ("u4", "5f9c95bca3508c24b1d0b1559c83ef5b04445cc4581c8e86d8224eddd09f1157", "0000000000000000000000000000000000000000000000000000000000000000", true),
            ("u5", "edffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff7f", "0000000000000000000000000000000000000000000000000000000000000000", true),
            ("u6", "daffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff", "d8e2c776bbacd510d09fd9278b7edcd25fc5ae9adfba3b6e040e8d3b71b21806", false),
            ("u7", "eeffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff7f", "0000000000000000000000000000000000000000000000000000000000000000", true),
            ("u8", "dbffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff", "c85c655ebe8be44ba9c0ffde69f2fe10194458d137f09bbff725ce58803cdb38", false),
            ("u9", "d9ffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff", "db64dafa9b8fdd136914e61461935fe92aa372cb056314e1231bc4ec12417456", false),
            ("ua", "cdeb7a7c3b41b8ae1656e3faf19fc46ada098deb9c32b1fd866205165f49b880", "e062dcd5376d58297be2618c7498f55baa07d7e03184e8aada20bca28888bf7a", false),
            ("ub", "4c9c95bca3508c24b1d0b1559c83ef5b04445cc4581c8e86d8224eddd09f11d7", "993c6ad11c4c29da9a56f7691fd0ff8d732e49de6250b6c2e80003ff4629a175", false),
        ];

        foreach (var (_, uHex, qHex, mustAbort) in cases)
        {
            var u = FromHex(uHex);
            Assert.Equal(qHex, Hex(X25519.ScalarMult(s, u)));

            // Fresh Party per vector (single-use enforcement)
            using var party = CPaceX25519Sha512.Party.CreateResponderForTesting("Password"u8, "CI"u8, sid, "ADb"u8, s);
            if (mustAbort)
            {
                Assert.Throws<CryptographicException>(() => CPaceX25519Sha512.ScalarMultVfy(s, u));
                Assert.Throws<CryptographicException>(() => party.Finish(u, "ADa"u8));
            }
            else
            {
                Assert.Equal(qHex, Hex(CPaceX25519Sha512.ScalarMultVfy(s, u)));
                var isk = party.Finish(u, "ADa"u8);
                Assert.Equal(CPaceX25519Sha512.IskSizeBytes, isk.Length);
            }
        }

        // Spec 11.2: bit-255-set low-order points (u0, u1, u5, u7 | 0x80) MUST abort
        string[] lowOrderWithBit255 =
        [
            "0000000000000000000000000000000000000000000000000000000000000080",
            "0100000000000000000000000000000000000000000000000000000000000080",
            "edffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff",
            "eeffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff",
        ];
        foreach (var uHex in lowOrderWithBit255)
        {
            var u = FromHex(uHex);
            Assert.Throws<CryptographicException>(() => X25519.ScalarMultVfy(s, u));
            using var party = CPaceX25519Sha512.Party.CreateResponderForTesting("Password"u8, "CI"u8, sid, "ADb"u8, s);
            Assert.Throws<CryptographicException>(() => party.Finish(u, "ADa"u8));
        }

        // Spec 11.2: valid non-canonical points (p + 9, p + 18) MUST match canonical (9, 18)
        var pPlus9 = BigIntToLe32(PrimeP + 9);
        var nine = BigIntToLe32(9);
        var pPlus18 = BigIntToLe32(PrimeP + 18);
        var eighteen = BigIntToLe32(18);
        Assert.Equal(Hex(X25519.ScalarMultVfy(s, nine)), Hex(X25519.ScalarMultVfy(s, pPlus9)));
        Assert.Equal(Hex(X25519.ScalarMultVfy(s, eighteen)), Hex(X25519.ScalarMultVfy(s, pPlus18)));
    }

    [Fact]
    public void SharedInteropVector_MatchesSpikeInteropOutJson()
    {
        var prs = "907315"u8.ToArray();
        var ci = "nexus-assist-spike-v0"u8.ToArray();
        var sid = FromHex("000102030405060708090a0b0c0d0e0f");
        var adA = "A"u8.ToArray();
        var adB = "B"u8.ToArray();
        var ya = Enumerable.Repeat((byte)0x11, 32).ToArray();
        var yb = Enumerable.Repeat((byte)0x22, 32).ToArray();

        Assert.Equal(
            "734a6682dd7e6017c2abebad28b29d970509d2ce19a9465b3ef3a4ffa953b72d",
            Hex(CPaceX25519Sha512.CalculateGenerator(prs, ci, sid)));

        using var initiator = CPaceX25519Sha512.Party.CreateInitiatorForTesting(prs, ci, sid, adA, ya);
        using var responder = CPaceX25519Sha512.Party.CreateResponderForTesting(prs, ci, sid, adB, yb);

        Assert.Equal("86937ce154c453685eb4fb629a93eec5547fc4e83a69e9cfd59445b91a728914", Hex(initiator.PublicShare));
        Assert.Equal("ce3dd6a79e1635686283c60e3c5e23cbfff43c55a219244e92d469277b243a2b", Hex(responder.PublicShare));
        Assert.Equal(
            "bdf9f6ee11df8c7b519990b538110dcd686da5e888424ee4c0a465150da22101",
            Hex(X25519.ScalarMultVfy(ya, responder.PublicShare)));

        const string expectedIsk = "fc33a8a712bbc3278d01aa4abdbce2b7604fd2f3ebec49bbd87b9dd29fe2a56f9cea7a6f115c76c78b525f5de47c85c81ac0324deb69aa6ccc89dbf243c2ce22";
        Assert.Equal(expectedIsk, Hex(initiator.Finish(responder.PublicShare, adB)));
        Assert.Equal(expectedIsk, Hex(responder.Finish(initiator.PublicShare, adA)));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(6)]
    [InlineData(116)]
    [InlineData(117)]
    [InlineData(118)]
    [InlineData(128)]
    [InlineData(129)]
    public void GeneratorString_PrsLengthBoundaries_MatchDraft21Formula(int prsLen)
    {
        var prs = Enumerable.Range(0, prsLen).Select(i => (byte)(0x30 + (i % 10))).ToArray();
        var ci = "ci-boundary"u8.ToArray();
        var sid = FromHex("000102030405060708090a0b0c0d0e0f");

        var actual = CPaceX25519Sha512.GeneratorString(prs, ci, sid);

        var dsiPrep = CPaceX25519Sha512.PrependLen("CPace255"u8);
        var prsPrep = CPaceX25519Sha512.PrependLen(prs);
        var lenZpad = Math.Max(0, 128 - 1 - prsPrep.Length - dsiPrep.Length);
        var expected = CPaceX25519Sha512.LvCat("CPace255"u8.ToArray(), prs, new byte[lenZpad], ci, sid);

        Assert.Equal(Hex(expected), Hex(actual));
    }

    [Fact]
    public void Party_Misuse_DoubleFinish_UseAfterDispose_AndPublicSurfaceChecks()
    {
        var prs = "907315"u8.ToArray();
        var ci = "nexus-assist-test-ci"u8.ToArray();
        var sid = FromHex("000102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f");

        using var peer = CPaceX25519Sha512.Party.CreateResponder(prs, ci, sid, "ADb"u8);
        var peerShare = peer.PublicShare;

        // Double Finish throws InvalidOperationException
        using (var party = CPaceX25519Sha512.Party.CreateInitiator(prs, ci, sid, "ADa"u8))
        {
            var isk = party.Finish(peerShare, "ADb"u8);
            Assert.Equal(64, isk.Length);
            Assert.Throws<InvalidOperationException>(() => party.Finish(peerShare, "ADb"u8));
        }

        // Finish after Dispose throws ObjectDisposedException
        var disposedParty = CPaceX25519Sha512.Party.CreateInitiator(prs, ci, sid, "ADa"u8);
        disposedParty.Dispose();
        Assert.Throws<ObjectDisposedException>(() => disposedParty.Finish(peerShare, "ADb"u8));

        // Double Dispose is idempotent
        disposedParty.Dispose();

        // Empty required inputs rejected
        Assert.Throws<ArgumentException>(() => CPaceX25519Sha512.Party.CreateInitiator(ReadOnlySpan<byte>.Empty, ci, sid, "ADa"u8));
        Assert.Throws<ArgumentException>(() => CPaceX25519Sha512.Party.CreateInitiator(prs, ReadOnlySpan<byte>.Empty, sid, "ADa"u8));
        Assert.Throws<ArgumentException>(() => CPaceX25519Sha512.Party.CreateInitiator(prs, ci, ReadOnlySpan<byte>.Empty, "ADa"u8));

        // Mutating returned PublicShare copy does not affect Party internal share
        using (var a = CPaceX25519Sha512.Party.CreateInitiator(prs, ci, sid, "ADa"u8))
        using (var b = CPaceX25519Sha512.Party.CreateResponder(prs, ci, sid, "ADb"u8))
        {
            var shareA = a.PublicShare;
            var shareACopy = (byte[])shareA.Clone();
            shareA[0] ^= 0xFF;
            Assert.Equal(shareACopy, a.PublicShare);
            Assert.Equal(a.Finish(b.PublicShare, "ADb"u8), b.Finish(shareACopy, "ADa"u8));
        }

        // Public API surface check: no public Generator property, no public explicitScalar parameter
        var partyType = typeof(CPaceX25519Sha512.Party);
        Assert.Null(partyType.GetProperty("Generator", BindingFlags.Public | BindingFlags.Instance));
        var createInit = partyType.GetMethod("CreateInitiator", BindingFlags.Public | BindingFlags.Static);
        var createResp = partyType.GetMethod("CreateResponder", BindingFlags.Public | BindingFlags.Static);
        Assert.NotNull(createInit);
        Assert.NotNull(createResp);
        Assert.Equal(4, createInit!.GetParameters().Length);
        Assert.Equal(4, createResp!.GetParameters().Length);
    }

    [Fact]
    public void Party_FreshInstances_GenerateDistinctCsprngPublicShares()
    {
        var prs = "907315"u8.ToArray();
        var ci = "nexus-assist-csprng-ci"u8.ToArray();
        var sid = FromHex("000102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f");

        var shares = new System.Collections.Generic.HashSet<string>();
        for (var i = 0; i < 16; i++)
        {
            using var initiator = CPaceX25519Sha512.Party.CreateInitiator(prs, ci, sid, "ADa"u8);
            using var responder = CPaceX25519Sha512.Party.CreateResponder(prs, ci, sid, "ADb"u8);
            Assert.True(shares.Add(Hex(initiator.PublicShare)));
            Assert.True(shares.Add(Hex(responder.PublicShare)));
        }

        Assert.Equal(32, shares.Count);
    }

    [Fact]
    public async Task Party_ConcurrentFinishAndDispose_SingleOwnerSafety()
    {
        var prs = "907315"u8.ToArray();
        var ci = "nexus-assist-race-ci"u8.ToArray();
        var sid = FromHex("000102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f");
        var zeroScalar = new byte[32];

        for (var i = 0; i < 64; i++)
        {
            using var responder = CPaceX25519Sha512.Party.CreateResponder(prs, ci, sid, "ADb"u8);
            var party = CPaceX25519Sha512.Party.CreateInitiator(prs, ci, sid, "ADa"u8);
            var responderShare = responder.PublicShare;
            var expectedIsk = responder.Finish(party.PublicShare, "ADa"u8);
            var zeroScalarK = X25519.ScalarMult(zeroScalar, responderShare);

            byte[]? finishedIsk = null;
            var disposedCaught = false;

            var tFinish = Task.Run(() =>
            {
                try
                {
                    finishedIsk = party.Finish(responderShare, "ADb"u8);
                }
                catch (ObjectDisposedException)
                {
                    disposedCaught = true;
                }
            });
            var tDispose = Task.Run(() => party.Dispose());

            await Task.WhenAll(tFinish, tDispose);

            Assert.True((finishedIsk is not null) ^ disposedCaught);
            if (finishedIsk is not null)
            {
                Assert.Equal(expectedIsk, finishedIsk);
                var zeroTr = CPaceX25519Sha512.TranscriptIr(party.PublicShare, "ADa"u8, responderShare, "ADb"u8);
                Assert.NotEqual(CPaceX25519Sha512.DeriveIsk(sid, zeroScalarK, zeroTr), finishedIsk);
            }
        }
    }

    [Fact]
    public void X25519_DifferentialAgainstBouncyCastle_RandomAndBoundaryCases()
    {
        var rng = new Random(20261215);
        var scalar = new byte[32];
        var point = new byte[32];
        var actual = new byte[32];
        var expected = new byte[32];

        byte[][] edgePoints =
        [
            BigIntToLe32(0),
            BigIntToLe32(1),
            BigIntToLe32(9),
            BigIntToLe32(PrimeP - 1),
            BigIntToLe32(PrimeP),
            BigIntToLe32(PrimeP + 9),
            BigIntToLe32((BigInteger.One << 255) - 1),
            WithBit255(BigIntToLe32(0)),
            WithBit255(BigIntToLe32(9)),
            WithBit255(BigIntToLe32(PrimeP - 1)),
            WithBit255(BigIntToLe32((BigInteger.One << 255) - 1)),
        ];

        foreach (var edge in edgePoints)
        {
            rng.NextBytes(scalar);
            X25519.ScalarMult(scalar, edge, actual);
            BcX25519.ScalarMult(scalar, 0, edge, 0, expected, 0);
            Assert.Equal(expected, actual);
        }

        for (var i = 0; i < 100; i++)
        {
            rng.NextBytes(scalar);
            rng.NextBytes(point);
            X25519.ScalarMult(scalar, point, actual);
            BcX25519.ScalarMult(scalar, 0, point, 0, expected, 0);
            Assert.Equal(expected, actual);
        }
    }

    [Fact]
    public void Elligator2_DifferentialAgainstBigIntegerReference_RandomAndBoundaryCases()
    {
        var rng = new Random(20261216);
        var input = new byte[32];
        var actual = new byte[32];

        byte[][] boundaries =
        [
            BigIntToLe32(0),
            BigIntToLe32(1),
            BigIntToLe32(PrimeP - 1),
            BigIntToLe32(PrimeP),
            BigIntToLe32((BigInteger.One << 255) - 1),
            WithBit255(BigIntToLe32(0)),
            WithBit255(BigIntToLe32(PrimeP - 1)),
        ];

        foreach (var b in boundaries)
        {
            X25519.Elligator2(b, actual);
            Assert.Equal(Elligator2Reference(b), actual);
        }

        for (var i = 0; i < 100; i++)
        {
            rng.NextBytes(input);
            X25519.Elligator2(input, actual);
            Assert.Equal(Elligator2Reference(input), actual);
        }
    }

    private static byte[] Elligator2Reference(byte[] rBytes)
    {
        var masked = (byte[])rBytes.Clone();
        masked[31] &= 0x7F;
        var r = new BigInteger(masked, isUnsigned: true, isBigEndian: false) % PrimeP;
        var denom = (1 + 2 * r * r) % PrimeP;
        var denomInv = BigInteger.ModPow(denom, PrimeP - 2, PrimeP);
        var v = ModP(-CurveA * denomInv);
        var rhs = ModP(BigInteger.ModPow(v, 3, PrimeP) + CurveA * v * v + v);
        var eps = BigInteger.ModPow(rhs, (PrimeP - 1) / 2, PrimeP);
        var x = ModP(eps * v - ModP(1 - eps) * CurveAHalf);
        return BigIntToLe32(x);
    }

    private static BigInteger ModP(BigInteger v)
    {
        var r = v % PrimeP;
        return r < 0 ? r + PrimeP : r;
    }

    private static byte[] BigIntToLe32(BigInteger value)
    {
        var raw = value.ToByteArray(isUnsigned: true, isBigEndian: false);
        var buf = new byte[32];
        raw.AsSpan(0, Math.Min(32, raw.Length)).CopyTo(buf);
        return buf;
    }

    private static byte[] WithBit255(byte[] src)
    {
        var copy = (byte[])src.Clone();
        copy[31] |= 0x80;
        return copy;
    }
}
