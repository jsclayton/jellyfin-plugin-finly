namespace Jellyfin.Plugin.Finly.Subscriptions;

/// <summary>Checks a subscription's X25519 public key (PROTOCOL.md § 11.2).</summary>
public static class PublicKeys
{
    /// <summary>The length of an X25519 public key.</summary>
    public const int Length = 32;

    // The u-coordinates of small order, on the curve and its twist, and their non-canonical encodings
    // below 2^255: 0, 1, the two points of order 8, and p - 1, p and p + 1. X25519 multiplies by the
    // cofactor, so for these the output is all zeros whatever the private key. X25519 ignores the top
    // bit, so it is ignored here too. The tests check the list against X25519 itself.
    private static readonly byte[][] LowOrder =
    {
        Convert.FromHexString("0000000000000000000000000000000000000000000000000000000000000000"),
        Convert.FromHexString("0100000000000000000000000000000000000000000000000000000000000000"),
        Convert.FromHexString("e0eb7a7c3b41b8ae1656e3faf19fc46ada098deb9c32b1fd866205165f49b800"),
        Convert.FromHexString("5f9c95bca3508c24b1d0b1559c83ef5b04445cc4581c8e86d8224eddd09f1157"),
        Convert.FromHexString("ecffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff7f"),
        Convert.FromHexString("edffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff7f"),
        Convert.FromHexString("eeffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff7f"),
    };

    /// <summary>
    /// Whether a key is one the plugin can seal to: exactly 32 bytes, and not a point whose X25519
    /// output is all zeros, whatever the private key.
    /// </summary>
    /// <param name="key">The key.</param>
    /// <returns>Whether it is usable.</returns>
    public static bool IsUsable(ReadOnlySpan<byte> key)
    {
        if (key.Length != Length)
        {
            return false;
        }

        Span<byte> masked = stackalloc byte[Length];
        key.CopyTo(masked);
        masked[Length - 1] &= 0x7f;
        foreach (var point in LowOrder)
        {
            if (masked.SequenceEqual(point))
            {
                return false;
            }
        }

        return true;
    }
}
