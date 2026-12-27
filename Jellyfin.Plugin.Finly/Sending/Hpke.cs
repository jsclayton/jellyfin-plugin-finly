using System.Security.Cryptography;
using Org.BouncyCastle.Crypto.Digests;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Macs;
using Org.BouncyCastle.Crypto.Parameters;

namespace Jellyfin.Plugin.Finly.Sending;

/// <summary>
/// HPKE (<see href="https://www.rfc-editor.org/rfc/rfc9180">RFC 9180</see>), Base and Auth modes, the sender only, in the one
/// suite the blob uses (PROTOCOL.md § 9): DHKEM(X25519, HKDF-SHA256), HKDF-SHA256, ChaCha20-Poly1305. Built on
/// BouncyCastle's X25519, HMAC, HKDF and ChaCha20-Poly1305, because BouncyCastle's C# library has no HPKE.
/// </summary>
/// <remarks>
/// <para>
/// The plugin only seals. Each seal has an ephemeral X25519 key of its own, and Auth mode also takes the sender's own
/// private key, which the caller keeps. After each seal it clears the plugin's own copies of the other secrets: the
/// ephemeral key, the X25519 outputs, the shared secret, the key schedule's secret, the AEAD key and the base nonce.
/// BouncyCastle keeps copies of its own in the objects it builds from them, which the garbage collector frees and
/// managed code can't clear.
/// </para>
/// <para>
/// Opening exists in the tests, which check every step against RFC 9180 § A.2.1 and § A.2.3 and the protocol's own
/// vectors.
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

    /// <summary>RFC 9180's <c>mode_base</c>: anyone who knows the recipient's public key can seal.</summary>
    internal const byte ModeBase = 0x00;

    /// <summary>RFC 9180's <c>mode_auth</c>: the recipient opens only what the holder of the sender's private key sealed.</summary>
    internal const byte ModeAuth = 0x02;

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

    /// <summary>Single-shot <c>SealAuth</c> (RFC 9180 § 6.1) with a new, random ephemeral key.</summary>
    /// <param name="recipient">The recipient's X25519 public key, 32 bytes.</param>
    /// <param name="info">The application's <c>info</c>.</param>
    /// <param name="aad">The associated data.</param>
    /// <param name="plaintext">The plaintext.</param>
    /// <param name="sender">The sender's X25519 private key, 32 bytes.</param>
    /// <returns><c>enc</c>, and the ciphertext with its tag.</returns>
    public static (byte[] Enc, byte[] Ciphertext) SealAuth(byte[] recipient, byte[] info, byte[] aad, byte[] plaintext, byte[] sender)
    {
        var ephemeral = new byte[KeyLength];
        RandomNumberGenerator.Fill(ephemeral);
        try
        {
            return SealAuth(recipient, info, aad, plaintext, sender, ephemeral);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(ephemeral);
        }
    }

    /// <summary>Single-shot <c>SealAuth</c> with a given ephemeral private key: for the test vectors.</summary>
    /// <param name="recipient">The recipient's X25519 public key, 32 bytes.</param>
    /// <param name="info">The application's <c>info</c>.</param>
    /// <param name="aad">The associated data.</param>
    /// <param name="plaintext">The plaintext.</param>
    /// <param name="sender">The sender's X25519 private key, 32 bytes.</param>
    /// <param name="ephemeral">The ephemeral X25519 private key, 32 bytes.</param>
    /// <returns><c>enc</c>, and the ciphertext with its tag.</returns>
    internal static (byte[] Enc, byte[] Ciphertext) SealAuth(byte[] recipient, byte[] info, byte[] aad, byte[] plaintext, byte[] sender, byte[] ephemeral)
    {
        var context = SetupAuthS(recipient, info, sender, ephemeral);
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
        var (key, baseNonce) = KeySchedule(ModeBase, sharedSecret, info);
        return new SenderContext(enc, sharedSecret, key, baseNonce);
    }

    /// <summary><c>SetupAuthS</c> (RFC 9180 § 5.1.3) with a given ephemeral private key.</summary>
    /// <param name="recipient">The recipient's X25519 public key, 32 bytes.</param>
    /// <param name="info">The application's <c>info</c>.</param>
    /// <param name="sender">The sender's X25519 private key, 32 bytes.</param>
    /// <param name="ephemeral">The ephemeral X25519 private key, 32 bytes.</param>
    /// <returns>The sender's context.</returns>
    /// <exception cref="ArgumentException">A key isn't 32 bytes.</exception>
    /// <exception cref="InvalidOperationException">An X25519 output is all zeros: a public key of small order.</exception>
    internal static SenderContext SetupAuthS(byte[] recipient, byte[] info, byte[] sender, byte[] ephemeral)
    {
        var (sharedSecret, enc) = AuthEncap(recipient, sender, ephemeral);
        var (key, baseNonce) = KeySchedule(ModeAuth, sharedSecret, info);
        return new SenderContext(enc, sharedSecret, key, baseNonce);
    }

    /// <summary>The public half of an X25519 private key.</summary>
    /// <param name="privateKey">The private key, 32 bytes.</param>
    /// <returns>The public key, 32 bytes.</returns>
    internal static byte[] PublicKey(byte[] privateKey) => new X25519PrivateKeyParameters(privateKey).GeneratePublicKey().GetEncoded();

    /// <summary>
    /// X25519, for every Diffie-Hellman of either mode. It never gives an output of all zeros, which would say nothing
    /// of the private key (RFC 7748 § 6.1, RFC 9180 § 7.1.4).
    /// </summary>
    /// <param name="privateKey">The private key, 32 bytes.</param>
    /// <param name="publicKey">The public key, 32 bytes.</param>
    /// <returns>The output. The caller clears it.</returns>
    /// <exception cref="ArgumentException">A key isn't 32 bytes.</exception>
    /// <exception cref="InvalidOperationException">The output is all zeros: a public key of small order.</exception>
    internal static byte[] DiffieHellman(byte[] privateKey, byte[] publicKey)
    {
        if (privateKey.Length != KeyLength || publicKey.Length != KeyLength)
        {
            throw new ArgumentException("An X25519 key is 32 bytes.");
        }

        // BouncyCastle throws when the output is all zeros.
        var output = new byte[KeyLength];
        new X25519PrivateKeyParameters(privateKey).GenerateSecret(new X25519PublicKeyParameters(publicKey), output, 0);
        return output;
    }

    /// <summary>
    /// <c>ExtractAndExpand</c> of DHKEM (RFC 9180 § 4.1): the shared secret from the Diffie-Hellman output and
    /// <c>kem_context</c>.
    /// </summary>
    /// <param name="dh">The X25519 output, or in Auth mode the two outputs, one after the other.</param>
    /// <param name="kemContext"><c>enc</c> || <c>pkR</c>, and in Auth mode || <c>pkS</c>.</param>
    /// <returns>The shared secret.</returns>
    internal static byte[] SharedSecret(byte[] dh, byte[] kemContext)
    {
        var eaePrk = LabeledExtract(KemSuiteId, [], "eae_prk"u8, dh);
        try
        {
            return LabeledExpand(KemSuiteId, eaePrk, "shared_secret"u8, kemContext, KeyLength);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(eaePrk);
        }
    }

    /// <summary><c>KeySchedule</c> (RFC 9180 § 5.1): no PSK, and no exporter, which the blob doesn't use.</summary>
    /// <param name="mode"><see cref="ModeBase"/> or <see cref="ModeAuth"/>.</param>
    /// <param name="sharedSecret">The KEM's shared secret.</param>
    /// <param name="info">The application's <c>info</c>.</param>
    /// <returns>The AEAD key and the base nonce.</returns>
    internal static (byte[] Key, byte[] BaseNonce) KeySchedule(byte mode, byte[] sharedSecret, byte[] info)
    {
        var pskIdHash = LabeledExtract(SuiteId, [], "psk_id_hash"u8, []);
        var infoHash = LabeledExtract(SuiteId, [], "info_hash"u8, info);
        byte[] context = [mode, .. pskIdHash, .. infoHash];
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
        var dh = DiffieHellman(ephemeral, recipient);
        try
        {
            var enc = PublicKey(ephemeral);
            return (SharedSecret(dh, [.. enc, .. recipient]), enc);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(dh);
        }
    }

    /// <summary>
    /// DHKEM's <c>AuthEncap</c> (RFC 9180 § 4.1) with a given ephemeral private key: a second Diffie-Hellman, with the
    /// sender's own key, and its public key in <c>kem_context</c>.
    /// </summary>
    private static (byte[] SharedSecret, byte[] Enc) AuthEncap(byte[] recipient, byte[] sender, byte[] ephemeral)
    {
        var dh = new byte[2 * KeyLength];
        byte[] fromEphemeral = [];
        byte[] fromSender = [];
        try
        {
            fromEphemeral = DiffieHellman(ephemeral, recipient);
            fromSender = DiffieHellman(sender, recipient);
            fromEphemeral.CopyTo(dh, 0);
            fromSender.CopyTo(dh, KeyLength);
            var enc = PublicKey(ephemeral);
            return (SharedSecret(dh, [.. enc, .. recipient, .. PublicKey(sender)]), enc);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(dh);
            CryptographicOperations.ZeroMemory(fromEphemeral);
            CryptographicOperations.ZeroMemory(fromSender);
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
