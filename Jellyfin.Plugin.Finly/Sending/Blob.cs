namespace Jellyfin.Plugin.Finly.Sending;

/// <summary>
/// The blob (PROTOCOL.md § 9): one message sealed with HPKE to one subscription's public key. Only the app that holds
/// the private key can open it; the relay and Apple carry it.
/// </summary>
/// <remarks>
/// v1 is exactly 481 bytes: the version byte, <c>enc</c> (32 bytes), and the 432-byte message sealed with its 16-byte
/// tag. The version byte fixes the suite, <c>info</c> and the AAD, and is itself the AAD, so a changed version byte
/// fails to open. Every blob is a new <c>Seal</c> with a new ephemeral key, and is never reused for another subscription.
/// </remarks>
public static class Blob
{
    /// <summary>The blob version this plugin seals.</summary>
    public const byte Version = 1;

    /// <summary>The size of a v1 blob, in bytes.</summary>
    public const int Size = 1 + Hpke.KeyLength + PushMessage.Size + Hpke.TagLength;

    /// <summary>Gets HPKE's <c>info</c> for blob v1: the UTF-8 of <c>finly/push/v1</c>.</summary>
    internal static byte[] Info => "finly/push/v1"u8.ToArray();

    /// <summary>Gets HPKE's AAD for blob v1: the version byte.</summary>
    internal static byte[] Aad => [Version];

    /// <summary>Seals a message to a subscription's public key, with a new ephemeral key.</summary>
    /// <param name="message">The message's 432 bytes (PROTOCOL.md § 10).</param>
    /// <param name="publicKey">The subscription's X25519 public key, 32 bytes.</param>
    /// <returns>The blob's 481 bytes.</returns>
    /// <exception cref="ArgumentException">The message isn't 432 bytes, or the key isn't 32.</exception>
    /// <exception cref="InvalidOperationException">The key is of small order: X25519's output is all zeros.</exception>
    public static byte[] Seal(byte[] message, byte[] publicKey)
    {
        Check(message);
        var (enc, ciphertext) = Hpke.Seal(publicKey, Info, Aad, message);
        return Assemble(enc, ciphertext);
    }

    /// <summary>Seals a message with a given ephemeral private key: for the test vectors.</summary>
    /// <param name="message">The message's 432 bytes.</param>
    /// <param name="publicKey">The subscription's X25519 public key.</param>
    /// <param name="ephemeral">The ephemeral X25519 private key.</param>
    /// <returns>The blob's 481 bytes.</returns>
    internal static byte[] Seal(byte[] message, byte[] publicKey, byte[] ephemeral)
    {
        Check(message);
        var (enc, ciphertext) = Hpke.Seal(publicKey, Info, Aad, message, ephemeral);
        return Assemble(enc, ciphertext);
    }

    private static void Check(byte[] message)
    {
        if (message.Length != PushMessage.Size)
        {
            throw new ArgumentException("A v1 message is 432 bytes.", nameof(message));
        }
    }

    private static byte[] Assemble(byte[] enc, byte[] ciphertext)
    {
        byte[] blob = [Version, .. enc, .. ciphertext];
        return blob.Length == Size ? blob : throw new InvalidOperationException("A v1 blob is 481 bytes.");
    }
}
