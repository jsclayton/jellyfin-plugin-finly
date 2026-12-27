namespace Jellyfin.Plugin.Finly.Sending;

/// <summary>
/// The blob (PROTOCOL.md § 9): one message sealed with HPKE to one subscription's public key. Only the app that holds
/// the private key can open it; the relay and Apple carry it.
/// </summary>
/// <remarks>
/// <para>
/// Both versions are exactly 481 bytes: the version byte, <c>enc</c> (32 bytes), and the 432-byte message sealed with
/// its 16-byte tag. The version byte fixes the mode, the suite, <c>info</c> and the AAD, and is itself the AAD, so a
/// changed version byte fails to open. Every blob is a new <c>Seal</c> with a new ephemeral key, and is never reused
/// for another subscription.
/// </para>
/// <para>
/// Version 1 is sealed in Base mode. Version 2 is sealed in Auth mode with the subscription's sender key, so the app
/// opens it only when this plugin sealed it.
/// </para>
/// </remarks>
public static class Blob
{
    /// <summary>The blob version sealed to the app's key alone.</summary>
    public const int Version1 = 1;

    /// <summary>The blob version sealed with the plugin's sender key too, for apps that ask for it.</summary>
    public const int Version2 = 2;

    /// <summary>The size of a blob of either version, in bytes.</summary>
    public const int Size = 1 + Hpke.KeyLength + PushMessage.Size + Hpke.TagLength;

    /// <summary>Seals a version 1 blob to a subscription's public key, with a new ephemeral key.</summary>
    /// <param name="message">The message's 432 bytes (PROTOCOL.md § 10).</param>
    /// <param name="publicKey">The subscription's X25519 public key, 32 bytes.</param>
    /// <returns>The blob's 481 bytes.</returns>
    /// <exception cref="ArgumentException">The message isn't 432 bytes, or the key isn't 32.</exception>
    /// <exception cref="InvalidOperationException">The key is of small order: X25519's output is all zeros.</exception>
    public static byte[] Seal(byte[] message, byte[] publicKey)
    {
        Check(message);
        return Assemble(Version1, Hpke.Seal(publicKey, Info(Version1), Aad(Version1), message));
    }

    /// <summary>
    /// Seals a version 2 blob to a subscription's public key with its sender key, and a new ephemeral key.
    /// </summary>
    /// <param name="message">The message's 432 bytes (PROTOCOL.md § 10).</param>
    /// <param name="publicKey">The subscription's X25519 public key, 32 bytes.</param>
    /// <param name="senderPrivateKey">The subscription's sender key: an X25519 private key, 32 bytes.</param>
    /// <returns>The blob's 481 bytes.</returns>
    /// <exception cref="ArgumentException">The message isn't 432 bytes, or a key isn't 32.</exception>
    /// <exception cref="InvalidOperationException">The public key is of small order: X25519's output is all zeros.</exception>
    public static byte[] SealSigned(byte[] message, byte[] publicKey, byte[] senderPrivateKey)
    {
        Check(message);
        return Assemble(Version2, Hpke.SealAuth(publicKey, Info(Version2), Aad(Version2), message, senderPrivateKey));
    }

    /// <summary>HPKE's <c>info</c> for a blob version: the UTF-8 of <c>finly/push/v1</c> or <c>finly/push/v2</c>.</summary>
    /// <param name="version">The blob version.</param>
    /// <returns>The bytes.</returns>
    internal static byte[] Info(int version) => version switch
    {
        Version1 => "finly/push/v1"u8.ToArray(),
        Version2 => "finly/push/v2"u8.ToArray(),
        _ => throw new ArgumentOutOfRangeException(nameof(version)),
    };

    /// <summary>HPKE's AAD for a blob version: the version byte.</summary>
    /// <param name="version">The blob version.</param>
    /// <returns>The byte.</returns>
    internal static byte[] Aad(int version) => [(byte)version];

    /// <summary>Seals a version 1 blob with a given ephemeral private key: for the test vectors.</summary>
    /// <param name="message">The message's 432 bytes.</param>
    /// <param name="publicKey">The subscription's X25519 public key.</param>
    /// <param name="ephemeral">The ephemeral X25519 private key.</param>
    /// <returns>The blob's 481 bytes.</returns>
    internal static byte[] Seal(byte[] message, byte[] publicKey, byte[] ephemeral)
    {
        Check(message);
        return Assemble(Version1, Hpke.Seal(publicKey, Info(Version1), Aad(Version1), message, ephemeral));
    }

    /// <summary>Seals a version 2 blob with a given ephemeral private key: for the test vectors.</summary>
    /// <param name="message">The message's 432 bytes.</param>
    /// <param name="publicKey">The subscription's X25519 public key.</param>
    /// <param name="senderPrivateKey">The subscription's sender key.</param>
    /// <param name="ephemeral">The ephemeral X25519 private key.</param>
    /// <returns>The blob's 481 bytes.</returns>
    internal static byte[] SealSigned(byte[] message, byte[] publicKey, byte[] senderPrivateKey, byte[] ephemeral)
    {
        Check(message);
        return Assemble(Version2, Hpke.SealAuth(publicKey, Info(Version2), Aad(Version2), message, senderPrivateKey, ephemeral));
    }

    private static void Check(byte[] message)
    {
        if (message.Length != PushMessage.Size)
        {
            throw new ArgumentException("A v1 message is 432 bytes.", nameof(message));
        }
    }

    private static byte[] Assemble(int version, (byte[] Enc, byte[] Ciphertext) sealedMessage)
    {
        byte[] blob = [(byte)version, .. sealedMessage.Enc, .. sealedMessage.Ciphertext];
        return blob.Length == Size ? blob : throw new InvalidOperationException("A blob is 481 bytes.");
    }
}
