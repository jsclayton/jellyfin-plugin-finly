using System.Security.Cryptography;
using Jellyfin.Plugin.Finly.Sending;

namespace Jellyfin.Plugin.Finly.Subscriptions;

/// <summary>
/// The plugin's own X25519 key pair for one subscription, which seals its version 2 blobs (PROTOCOL.md § 9). The app
/// gets the public half. The private half goes only to the subscriptions file: never to a log, a route's answer or text.
/// </summary>
/// <remarks>
/// A class, not a record, and the private half isn't public, so nothing that prints or serializes a subscription can
/// show it.
/// </remarks>
public sealed class SenderKey
{
    /// <summary>The length of either half, in bytes.</summary>
    public const int Length = 32;

    /// <summary>Initializes a new instance of the <see cref="SenderKey"/> class.</summary>
    /// <param name="privateKey">The private key, 32 bytes.</param>
    internal SenderKey(byte[] privateKey)
    {
        PrivateKey = privateKey;
    }

    /// <summary>Gets the private key: for sealing and for the subscriptions file only.</summary>
    internal byte[] PrivateKey { get; }

    /// <summary>Makes a new, random key pair.</summary>
    /// <returns>The key pair.</returns>
    public static SenderKey New() => new(RandomNumberGenerator.GetBytes(Length));

    /// <summary>Reads a private key as the subscriptions file holds it.</summary>
    /// <param name="text">The private key as base64url, or <c>null</c>.</param>
    /// <returns>The key pair, or <c>null</c> when the text isn't 32 bytes of base64url.</returns>
    internal static SenderKey? Read(string? text) =>
        text is not null && Base64Url.TryDecode(text, out var key) && key.Length == Length ? new SenderKey(key) : null;

    /// <summary>The public key, which the app opens this subscription's blobs with. Needs BouncyCastle.</summary>
    /// <returns>The public key, 32 bytes.</returns>
    public byte[] PublicKey() => Hpke.PublicKey(PrivateKey);

    /// <inheritdoc />
    public override string ToString() => nameof(SenderKey);
}
