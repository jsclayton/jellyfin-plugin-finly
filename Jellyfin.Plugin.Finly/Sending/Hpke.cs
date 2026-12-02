using System.Security.Cryptography;
using Org.BouncyCastle.Crypto.Digests;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Macs;
using Org.BouncyCastle.Crypto.Parameters;

namespace Jellyfin.Plugin.Finly.Sending;

/// <summary>
/// HPKE (<see href="https://www.rfc-editor.org/rfc/rfc9180">RFC 9180</see>), Base mode, the sender only, in the one
/// suite the blob uses (PROTOCOL.md § 9): DHKEM(X25519, HKDF-SHA256), HKDF-SHA256, ChaCha20-Poly1305. Built on
/// BouncyCastle's X25519, HMAC, HKDF and ChaCha20-Poly1305, because BouncyCastle's C# library has no HPKE.
/// </summary>
/// <remarks>
/// <para>
/// The plugin only seals: it never holds a long-lived private key, only one ephemeral X25519 key per seal. After each
/// seal it clears the plugin's own copies of the secrets: the ephemeral key, the X25519 output, the shared secret, the
/// key schedule's secret, the AEAD key and the base nonce. BouncyCastle keeps copies of its own in the objects it
/// builds from them, which the garbage collector frees and managed code can't clear.
/// </para>
/// <para>
/// Opening exists in the tests, which check every step against RFC 9180 § A.2.1 and the protocol's own vectors.
/// </para>
/// </remarks>
internal static class Hpke
{
    /// <summary>The length of an X25519 key, of <c>enc</c>, of the shared secret, of the AEAD key and of a SHA-256 hash.</summary>
    public const int KeyLength = 32;

    /// <summary>The length of ChaCha20-Poly1305's nonce.</summary>
    public const int NonceLength = 12;

    /// <summary>The length of ChaCha20-Poly1305's tag.</summary>
    public const int TagLength = 16;

    private static readonly byte[] Label = "HPKE-v1"u8.ToArray();

    // suite_id for the KEM: "KEM" || I2OSP(kem_id, 2), with kem_id 0x0020 (RFC 9180 § 4.1).
    private static readonly byte[] KemSuiteId = [.. "KEM"u8, 0x00, 0x20];

    // suite_id for the key schedule: "HPKE" || kem_id || kdf_id || aead_id: 0x0020, 0x0001, 0x0003 (RFC 9180 § 5.1).
    private static readonly byte[] SuiteId = [.. "HPKE"u8, 0x00, 0x20, 0x00, 0x01, 0x00, 0x03];

    /// <summary>Single-shot <c>Seal</c> (RFC 9180 § 6.1) with a new, random ephemeral key.</summary>
    /// <param name="recipient">The recipient's X25519 public key, 32 bytes.</param>
    /// <param name="info">The application's <c>info</c>.</param>
    /// <param name="aad">The associated data.</param>
    /// <param name="plaintext">The plaintext.</param>
    /// <returns><c>enc</c>, and the ciphertext with its tag.</returns>
    public static (byte[] Enc, byte[] Ciphertext) Seal(byte[] recipient, byte[] info, byte[] aad, byte[] plaintext)
    {
        var ephemeral = new byte[KeyLength];
        RandomNumberGenerator.Fill(ephemeral);
        try
        {
            return Seal(recipient, info, aad, plaintext, ephemeral);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(ephemeral);
        }
    }

    /// <summary>Single-shot <c>Seal</c> with a given ephemeral private key: for the test vectors.</summary>
    /// <param name="recipient">The recipient's X25519 public key, 32 bytes.</param>
    /// <param name="info">The application's <c>info</c>.</param>
    /// <param name="aad">The associated data.</param>
    /// <param name="plaintext">The plaintext.</param>
    /// <param name="ephemeral">The ephemeral X25519 private key, 32 bytes.</param>
    /// <returns><c>enc</c>, and the ciphertext with its tag.</returns>
    internal static (byte[] Enc, byte[] Ciphertext) Seal(byte[] recipient, byte[] info, byte[] aad, byte[] plaintext, byte[] ephemeral)
    {
        var context = SetupBaseS(recipient, info, ephemeral);
        try
        {
            return (context.Enc, context.Seal(aad, plaintext));
        }
        finally
        {
            context.Clear();
        }
    }

    /// <summary><c>SetupBaseS</c> (RFC 9180 § 5.1.1) with a given ephemeral private key.</summary>
    /// <param name="recipient">The recipient's X25519 public key, 32 bytes.</param>
    /// <param name="info">The application's <c>info</c>.</param>
    /// <param name="ephemeral">The ephemeral X25519 private key, 32 bytes.</param>
    /// <returns>The sender's context.</returns>
    /// <exception cref="ArgumentException">A key isn't 32 bytes.</exception>
    /// <exception cref="InvalidOperationException">The X25519 output is all zeros: a public key of small order.</exception>
    internal static SenderContext SetupBaseS(byte[] recipient, byte[] info, byte[] ephemeral)
    {
        var (sharedSecret, enc) = Encap(recipient, ephemeral);
        var (key, baseNonce) = KeySchedule(sharedSecret, info);
        return new SenderContext(enc, sharedSecret, key, baseNonce);
    }

    /// <summary>
    /// <c>ExtractAndExpand</c> of DHKEM (RFC 9180 § 4.1): the shared secret from the Diffie-Hellman output and
    /// <c>kem_context</c> = <c>enc</c> || <c>pkR</c>.
    /// </summary>
    /// <param name="dh">The X25519 output.</param>
    /// <param name="enc">The sender's ephemeral public key.</param>
    /// <param name="recipient">The recipient's public key.</param>
    /// <returns>The shared secret.</returns>
    internal static byte[] SharedSecret(byte[] dh, byte[] enc, byte[] recipient)
    {
        var eaePrk = LabeledExtract(KemSuiteId, [], "eae_prk"u8, dh);
        try
        {
            return LabeledExpand(KemSuiteId, eaePrk, "shared_secret"u8, [.. enc, .. recipient], KeyLength);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(eaePrk);
        }
    }

    /// <summary><c>KeySchedule</c> for <c>mode_base</c> (RFC 9180 § 5.1): no PSK, and no exporter, which the blob doesn't use.</summary>
    /// <param name="sharedSecret">The KEM's shared secret.</param>
    /// <param name="info">The application's <c>info</c>.</param>
    /// <returns>The AEAD key and the base nonce.</returns>
    internal static (byte[] Key, byte[] BaseNonce) KeySchedule(byte[] sharedSecret, byte[] info)
    {
        var pskIdHash = LabeledExtract(SuiteId, [], "psk_id_hash"u8, []);
        var infoHash = LabeledExtract(SuiteId, [], "info_hash"u8, info);
        byte[] context = [0x00, .. pskIdHash, .. infoHash];
        var secret = LabeledExtract(SuiteId, sharedSecret, "secret"u8, []);
        try
        {
            return (LabeledExpand(SuiteId, secret, "key"u8, context, KeyLength), LabeledExpand(SuiteId, secret, "base_nonce"u8, context, NonceLength));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(secret);
        }
    }

    /// <summary>ChaCha20-Poly1305, one way or the other, with the key and nonce given.</summary>
    /// <param name="encrypt">Whether to seal; otherwise open, which throws on a bad tag.</param>
    /// <param name="key">The key, 32 bytes.</param>
    /// <param name="nonce">The nonce, 12 bytes.</param>
    /// <param name="aad">The associated data.</param>
    /// <param name="input">The plaintext, or the ciphertext with its tag.</param>
    /// <returns>The ciphertext with its tag, or the plaintext.</returns>
    internal static byte[] Aead(bool encrypt, byte[] key, byte[] nonce, byte[] aad, byte[] input)
    {
        var cipher = new Org.BouncyCastle.Crypto.Modes.ChaCha20Poly1305();
        cipher.Init(encrypt, new AeadParameters(new KeyParameter(key), TagLength * 8, nonce, aad));
        var output = new byte[cipher.GetOutputSize(input.Length)];
        var length = cipher.ProcessBytes(input, 0, input.Length, output, 0);
        length += cipher.DoFinal(output, length);
        return length == output.Length ? output : output[..length];
    }

    /// <summary>DHKEM's <c>Encap</c> (RFC 9180 § 4.1) with a given ephemeral private key.</summary>
    private static (byte[] SharedSecret, byte[] Enc) Encap(byte[] recipient, byte[] ephemeral)
    {
        if (recipient.Length != KeyLength || ephemeral.Length != KeyLength)
        {
            throw new ArgumentException("An X25519 key is 32 bytes.");
        }

        var skE = new X25519PrivateKeyParameters(ephemeral);
        var dh = new byte[KeyLength];
        try
        {
            // Throws when the output is all zeros (RFC 7748 § 6.1, RFC 9180 § 7.1.4).
            skE.GenerateSecret(new X25519PublicKeyParameters(recipient), dh, 0);
            var enc = skE.GeneratePublicKey().GetEncoded();
            return (SharedSecret(dh, enc, recipient), enc);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(dh);
        }
    }

    /// <summary><c>LabeledExtract</c> (RFC 9180 § 4): HKDF-Extract over "HPKE-v1" || suite_id || label || ikm.</summary>
    private static byte[] LabeledExtract(byte[] suiteId, byte[] salt, ReadOnlySpan<byte> label, byte[] ikm)
    {
        // HKDF-Extract is HMAC with the salt as its key; an empty salt is a string of HashLen zeros (RFC 5869 § 2.2).
        var hmac = new HMac(new Sha256Digest());
        hmac.Init(new KeyParameter(salt.Length == 0 ? new byte[KeyLength] : salt));
        hmac.BlockUpdate(Label);
        hmac.BlockUpdate(suiteId);
        hmac.BlockUpdate(label);
        hmac.BlockUpdate(ikm);
        var prk = new byte[KeyLength];
        hmac.DoFinal(prk, 0);
        return prk;
    }

    /// <summary>
    /// <c>LabeledExpand</c> (RFC 9180 § 4): HKDF-Expand with info = I2OSP(L, 2) || "HPKE-v1" || suite_id || label || info.
    /// </summary>
    private static byte[] LabeledExpand(byte[] suiteId, byte[] prk, ReadOnlySpan<byte> label, byte[] info, int length)
    {
        byte[] labeledInfo = [(byte)(length >> 8), (byte)length, .. Label, .. suiteId, .. label, .. info];
        var hkdf = new HkdfBytesGenerator(new Sha256Digest());
        hkdf.Init(HkdfParameters.SkipExtractParameters(prk, labeledInfo));
        var okm = new byte[length];
        hkdf.GenerateBytes(okm, 0, length);
        return okm;
    }

    /// <summary>A sender's context (RFC 9180 § 5.2): its key, base nonce and sequence number.</summary>
    internal sealed class SenderContext
    {
        private ulong _sequence;

        /// <summary>Initializes a new instance of the <see cref="SenderContext"/> class.</summary>
        /// <param name="enc">The ephemeral public key.</param>
        /// <param name="sharedSecret">The KEM's shared secret.</param>
        /// <param name="key">The AEAD key.</param>
        /// <param name="baseNonce">The base nonce.</param>
        public SenderContext(byte[] enc, byte[] sharedSecret, byte[] key, byte[] baseNonce)
        {
            Enc = enc;
            SharedSecret = sharedSecret;
            Key = key;
            BaseNonce = baseNonce;
        }

        /// <summary>Gets <c>enc</c>: the ephemeral public key.</summary>
        public byte[] Enc { get; }

        /// <summary>Gets the KEM's shared secret.</summary>
        public byte[] SharedSecret { get; }

        /// <summary>Gets the AEAD key.</summary>
        public byte[] Key { get; }

        /// <summary>Gets the base nonce.</summary>
        public byte[] BaseNonce { get; }

        /// <summary><c>ContextS.Seal</c> (RFC 9180 § 5.2): seals with the next nonce.</summary>
        /// <param name="aad">The associated data.</param>
        /// <param name="plaintext">The plaintext.</param>
        /// <returns>The ciphertext with its tag.</returns>
        public byte[] Seal(byte[] aad, byte[] plaintext)
        {
            if (_sequence == ulong.MaxValue)
            {
                throw new InvalidOperationException("The context has sealed all it may.");
            }

            var nonce = (byte[])BaseNonce.Clone();
            for (var i = 0; i < sizeof(ulong); i++)
            {
                nonce[NonceLength - 1 - i] ^= (byte)(_sequence >> (8 * i));
            }

            var sealedBytes = Aead(true, Key, nonce, aad, plaintext);
            _sequence++;
            return sealedBytes;
        }

        /// <summary>Clears the plugin's own copies of the secrets.</summary>
        public void Clear()
        {
            CryptographicOperations.ZeroMemory(SharedSecret);
            CryptographicOperations.ZeroMemory(Key);
            CryptographicOperations.ZeroMemory(BaseNonce);
        }
    }
}
