using System.Numerics;
using Jellyfin.Plugin.Finly.Configuration;
using Jellyfin.Plugin.Finly.Subscriptions;

namespace Jellyfin.Plugin.Finly.Tests;

/// <summary>Base64url, the public-key check and the relay's normal form.</summary>
public class EncodingTests
{
    [Theory]
    [InlineData("", new byte[0])]
    [InlineData("AA", new byte[] { 0 })]
    [InlineData("-_8", new byte[] { 0xfb, 0xff })]
    [InlineData("AQID", new byte[] { 1, 2, 3 })]
    public void Base64UrlReadsAndWritesItsOwnText(string text, byte[] bytes)
    {
        Assert.True(Base64Url.TryDecode(text, out var decoded));
        Assert.Equal(bytes, decoded);
        Assert.Equal(text, Base64Url.Encode(bytes));
    }

    [Theory]
    [InlineData("AA==")] // padding
    [InlineData("+/8")] // the standard alphabet
    [InlineData("A")] // a length no bytes encode to
    [InlineData("AB")] // trailing bits set: doesn't encode back to itself
    [InlineData("AQ I")] // a space
    [InlineData("AQ\nI")]
    [InlineData("é")]
    public void Base64UrlRefusesAnythingElse(string text)
    {
        Assert.False(Base64Url.TryDecode(text, out _));
    }

    [Fact]
    public void X25519OracleMatchesRfc7748()
    {
        // RFC 7748 § 5.2's published test scalar and u-coordinate: a test key, never used anywhere real.
        var output = X25519(
            Convert.FromHexString("a546e36bf0527c9d3b16154b82465edd62144c0ac1fc5a18506a2244ba449ac4"),
            Convert.FromHexString("e6db6867583030db3594c1a424b15f7c726624ec26b3353b10a903a6d0ab1c4c"));
        Assert.Equal("c3da55379de9c6908e94ea4df28d084f32eccf03491c71f754b4075577a28552", Convert.ToHexString(output).ToLowerInvariant());
    }

    public static TheoryData<string> LowOrderPoints() => new()
    {
        "0000000000000000000000000000000000000000000000000000000000000000",
        "0100000000000000000000000000000000000000000000000000000000000000",
        "e0eb7a7c3b41b8ae1656e3faf19fc46ada098deb9c32b1fd866205165f49b800",
        "5f9c95bca3508c24b1d0b1559c83ef5b04445cc4581c8e86d8224eddd09f1157",
        "ecffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff7f",
        "edffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff7f",
        "eeffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff7f",
    };

    [Theory]
    [MemberData(nameof(LowOrderPoints))]
    public void PublicKeyWhoseX25519OutputIsAllZerosIsRefused(string hex)
    {
        var key = Convert.FromHexString(hex);
        var highBit = (byte[])key.Clone();
        highBit[31] |= 0x80;

        foreach (var k in new[] { key, highBit })
        {
            Assert.All(X25519(Scalar(1), k), b => Assert.Equal(0, b));
            Assert.False(PublicKeys.IsUsable(k));
        }
    }

    [Fact]
    public void PublicKeyCheckAgreesWithX25519()
    {
        var random = new Random(4);
        for (var i = 0; i < 64; i++)
        {
            var key = new byte[32];
            random.NextBytes(key);
            if (i < 32)
            {
                // Small u-coordinates too, where low-order points live.
                Array.Clear(key);
                key[0] = (byte)i;
            }

            var zero = X25519(Scalar(2), key).All(b => b == 0);
            Assert.Equal(!zero, PublicKeys.IsUsable(key));
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(31)]
    [InlineData(33)]
    public void PublicKeyOfTheWrongLengthIsRefused(int length)
    {
        Assert.False(PublicKeys.IsUsable(Enumerable.Repeat((byte)9, length).ToArray()));
    }

    [Theory]
    [InlineData("https://getfinly.app/apns", "https://getfinly.app/apns")]
    [InlineData("HTTPS://GetFinly.APP:443/apns/", "https://getfinly.app/apns")]
    [InlineData("https://getfinly.app/", "https://getfinly.app")]
    [InlineData("https://getfinly.app", "https://getfinly.app")]
    [InlineData(" https://relay.example.com:8443/Push/ ", "https://relay.example.com:8443/Push")]
    public void RelayIsKeptInNormalForm(string given, string normal)
    {
        Assert.Equal(normal, RelayAddress.Normalize(given));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("getfinly.app/apns")]
    [InlineData("http://getfinly.app/apns")]
    [InlineData("ftp://getfinly.app/apns")]
    [InlineData("https://getfinly.app/apns?x=1")]
    [InlineData("https://getfinly.app/apns?")]
    [InlineData("https://getfinly.app/apns#top")]
    [InlineData("https://user:pass@getfinly.app/apns")]
    public void RelayThatIsNotHttpsIsRefused(string? given)
    {
        Assert.Null(RelayAddress.Normalize(given));
    }

    private static byte[] Scalar(byte fill) => Enumerable.Repeat(fill, 32).ToArray();

    /// <summary>X25519 from RFC 7748 § 5, written plainly as the tests' oracle.</summary>
    private static byte[] X25519(byte[] scalar, byte[] u)
    {
        var p = BigInteger.Pow(2, 255) - 19;
        var k = (byte[])scalar.Clone();
        k[0] &= 248;
        k[31] &= 127;
        k[31] |= 64;
        var uBytes = (byte[])u.Clone();
        uBytes[31] &= 127;
        var x1 = new BigInteger(uBytes, isUnsigned: true, isBigEndian: false) % p;
        var kn = new BigInteger(k, isUnsigned: true, isBigEndian: false);

        BigInteger x2 = 1, z2 = 0, x3 = x1, z3 = 1;
        var swap = 0;
        for (var t = 254; t >= 0; t--)
        {
            var bit = (int)((kn >> t) & 1);
            swap ^= bit;
            if (swap == 1)
            {
                (x2, x3) = (x3, x2);
                (z2, z3) = (z3, z2);
            }

            swap = bit;
            var a = Mod(x2 + z2, p);
            var aa = Mod(a * a, p);
            var b = Mod(x2 - z2, p);
            var bb = Mod(b * b, p);
            var e = Mod(aa - bb, p);
            var c = Mod(x3 + z3, p);
            var d = Mod(x3 - z3, p);
            var da = Mod(d * a, p);
            var cb = Mod(c * b, p);
            x3 = Mod((da + cb) * (da + cb), p);
            z3 = Mod(x1 * Mod((da - cb) * (da - cb), p), p);
            x2 = Mod(aa * bb, p);
            z2 = Mod(e * (aa + (121665 * e)), p);
        }

        if (swap == 1)
        {
            (x2, x3) = (x3, x2);
            (z2, z3) = (z3, z2);
        }

        var result = Mod(x2 * BigInteger.ModPow(z2, p - 2, p), p);
        var bytes = result.ToByteArray(isUnsigned: true, isBigEndian: false);
        var output = new byte[32];
        bytes.CopyTo(output, 0);
        return output;
    }

    private static BigInteger Mod(BigInteger value, BigInteger p)
    {
        var r = value % p;
        return r.Sign < 0 ? r + p : r;
    }
}
