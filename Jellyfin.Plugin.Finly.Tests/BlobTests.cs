using System.Text.Json;
using Jellyfin.Plugin.Finly.Sending;

namespace Jellyfin.Plugin.Finly.Tests;

/// <summary>
/// The blob's HPKE (PROTOCOL.md § 9), against RFC 9180 § A.2.1 and § A.2.3 (<c>docs/protocol/gen/rfc9180-*.json</c>) and
/// the protocol's own vectors (<c>docs/protocol/vectors/blob.json</c>): every step of the sender, byte for byte.
/// </summary>
public class BlobTests
{
    private static readonly JsonElement Vectors = Load("vectors", "blob.json");
    private static readonly JsonElement Version2 = Vectors.GetProperty("version2");
    private static readonly JsonElement Rfc = Load("gen", "rfc9180-a2-1.json");
    private static readonly JsonElement RfcAuth = Load("gen", "rfc9180-a2-3.json");

    public static TheoryData<string> Cases() => Names(Vectors.GetProperty("cases"));

    public static TheoryData<string> MessageCases() => Names(Vectors.GetProperty("messageCases").GetProperty("cases"));

    [Fact]
    public void SuiteIsTheProtocols()
    {
        var suite = Vectors.GetProperty("suite");
        Assert.Equal("0x0020", suite.GetProperty("kem").GetString());
        Assert.Equal("0x0001", suite.GetProperty("kdf").GetString());
        Assert.Equal("0x0003", suite.GetProperty("aead").GetString());
        Assert.Equal(Vectors.GetProperty("infoHex").GetString(), Hex(Blob.Info(Blob.Version1)));
        Assert.Equal(Text(Version2, "infoHex"), Hex(Blob.Info(Blob.Version2)));
        Assert.Equal(481, Blob.Size);
    }

    [Fact]
    public void SenderMatchesRfc9180()
    {
        Assert.Equal(0, Rfc.GetProperty("mode").GetInt32());
        Assert.Equal(0x20, Rfc.GetProperty("kem_id").GetInt32());
        Assert.Equal(0x01, Rfc.GetProperty("kdf_id").GetInt32());
        Assert.Equal(0x03, Rfc.GetProperty("aead_id").GetInt32());

        var context = Hpke.SetupBaseS(Bytes(Rfc, "pkRm"), Bytes(Rfc, "info"), Bytes(Rfc, "skEm"));

        Assert.Equal(Text(Rfc, "enc"), Hex(context.Enc));
        Assert.Equal(Text(Rfc, "pkEm"), Hex(context.Enc));
        Assert.Equal(Text(Rfc, "shared_secret"), Hex(context.SharedSecret));
        Assert.Equal(Text(Rfc, "key"), Hex(context.Key));
        Assert.Equal(Text(Rfc, "base_nonce"), Hex(context.BaseNonce));

        // Each seal takes the next nonce: the first two of the RFC's encryptions, in order.
        foreach (var encryption in Rfc.GetProperty("encryptions").EnumerateArray())
        {
            Assert.Equal(Text(encryption, "ct"), Hex(context.Seal(Bytes(encryption, "aad"), Bytes(encryption, "pt"))));
        }
    }

    [Fact]
    public void AuthModeSenderMatchesRfc9180()
    {
        Assert.Equal(Hpke.ModeAuth, RfcAuth.GetProperty("mode").GetInt32());
        Assert.Equal(0x20, RfcAuth.GetProperty("kem_id").GetInt32());
        Assert.Equal(0x01, RfcAuth.GetProperty("kdf_id").GetInt32());
        Assert.Equal(0x03, RfcAuth.GetProperty("aead_id").GetInt32());

        var context = Hpke.SetupAuthS(Bytes(RfcAuth, "pkRm"), Bytes(RfcAuth, "info"), Bytes(RfcAuth, "skSm"), Bytes(RfcAuth, "skEm"));

        Assert.Equal(Text(RfcAuth, "enc"), Hex(context.Enc));
        Assert.Equal(Text(RfcAuth, "shared_secret"), Hex(context.SharedSecret));
        Assert.Equal(Text(RfcAuth, "key"), Hex(context.Key));
        Assert.Equal(Text(RfcAuth, "base_nonce"), Hex(context.BaseNonce));
        foreach (var encryption in RfcAuth.GetProperty("encryptions").EnumerateArray())
        {
            Assert.Equal(Text(encryption, "ct"), Hex(context.Seal(Bytes(encryption, "aad"), Bytes(encryption, "pt"))));
        }
    }

    [Fact]
    public void KeyScheduleInAuthModeMatchesRfc9180()
    {
        var (key, baseNonce) = Hpke.KeySchedule(Hpke.ModeAuth, Bytes(RfcAuth, "shared_secret"), Bytes(RfcAuth, "info"));

        Assert.Equal(Text(RfcAuth, "key"), Hex(key));
        Assert.Equal(Text(RfcAuth, "base_nonce"), Hex(baseNonce));
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void BlobMatchesTheVector(string name)
    {
        var c = Find(Vectors.GetProperty("cases"), name);
        var publicKey = Bytes(Vectors.GetProperty("recipient"), "publicKeyHex");
        var ephemeral = Bytes(c, "ephemeralPrivateKeyHex");

        var context = Hpke.SetupBaseS(publicKey, Blob.Info(Blob.Version1), ephemeral);
        Assert.Equal(Text(c, "encHex"), Hex(context.Enc));
        Assert.Equal(Text(c, "sharedSecretHex"), Hex(context.SharedSecret));
        Assert.Equal(Text(c, "keyHex"), Hex(context.Key));
        Assert.Equal(Text(c, "baseNonceHex"), Hex(context.BaseNonce));
        Assert.Equal(Text(c, "aadHex"), Hex(Blob.Aad(Blob.Version1)));

        var blob = Blob.Seal(Bytes(c, "messageHex"), publicKey, ephemeral);
        Assert.Equal(Text(c, "blobHex"), Hex(blob));
        Assert.Equal(Text(c, "blobB64url"), Subscriptions.Base64Url.Encode(blob));
        Assert.Equal(c.GetProperty("blobBytes").GetInt32(), blob.Length);
    }

    [Fact]
    public void SignedBlobMatchesTheVector()
    {
        var c = Assert.Single(Version2.GetProperty("cases").EnumerateArray());
        var publicKey = Bytes(Vectors.GetProperty("recipient"), "publicKeyHex");
        var sender = Bytes(Version2.GetProperty("sender"), "privateKeyHex");
        var ephemeral = Bytes(c, "ephemeralPrivateKeyHex");

        var context = Hpke.SetupAuthS(publicKey, Blob.Info(Blob.Version2), sender, ephemeral);
        Assert.Equal(Text(c, "encHex"), Hex(context.Enc));
        Assert.Equal(Text(c, "sharedSecretHex"), Hex(context.SharedSecret));
        Assert.Equal(Text(c, "keyHex"), Hex(context.Key));
        Assert.Equal(Text(c, "baseNonceHex"), Hex(context.BaseNonce));
        Assert.Equal(Text(c, "aadHex"), Hex(Blob.Aad(Blob.Version2)));

        var blob = Blob.SealSigned(Bytes(c, "messageHex"), publicKey, sender, ephemeral);
        Assert.Equal(Text(c, "blobHex"), Hex(blob));
        Assert.Equal(Text(c, "blobB64url"), Subscriptions.Base64Url.Encode(blob));
        Assert.Equal(Blob.Size, blob.Length);
        Assert.Equal(c.GetProperty("blobBytes").GetInt32(), blob.Length);
    }

    [Fact]
    public void FreshSignedBlobOpensOnlyWithItsSendersKeyAndANewEphemeralKeyEachTime()
    {
        var app = KeyPair.New();
        var sender = KeyPair.New();
        var message = Bytes(Version2.GetProperty("cases")[0], "messageHex");

        var first = Blob.SealSigned(message, app.Public, sender.Private);
        var second = Blob.SealSigned(message, app.Public, sender.Private);

        Assert.Equal(Blob.Size, first.Length);
        Assert.Equal(Blob.Version2, first[0]);
        Assert.NotEqual(first[1..33], second[1..33]);
        Assert.Equal(message, Opener.OpenSigned(first, app.Private, sender.Public));
        Assert.Equal(message, Opener.OpenSigned(second, app.Private, sender.Public));
        Assert.ThrowsAny<Exception>(() => Opener.OpenSigned(first, app.Private, KeyPair.New().Public));
        Assert.ThrowsAny<Exception>(() => Opener.OpenSigned(first, KeyPair.New().Private, sender.Public));
    }

    [Fact]
    public void SignedVectorsRefusalsDontOpen()
    {
        var privateKey = Bytes(Vectors.GetProperty("recipient"), "privateKeyHex");
        var sender = Bytes(Version2.GetProperty("sender"), "publicKeyHex");

        // The good blob opens with these keys, so each refusal below is its own change's doing.
        var good = Version2.GetProperty("cases")[0];
        Assert.Equal(Bytes(good, "messageHex"), Opener.OpenSigned(Bytes(good, "blobHex"), privateKey, sender));

        var refusals = Version2.GetProperty("refusals").EnumerateArray().ToList();
        Assert.Equal(8, refusals.Count);
        foreach (var refusal in refusals)
        {
            var key = refusal.TryGetProperty("privateKeyHex", out _) ? Bytes(refusal, "privateKeyHex") : privateKey;
            var from = refusal.TryGetProperty("senderPublicKeyHex", out _) ? Bytes(refusal, "senderPublicKeyHex") : sender;
            Assert.Equal("refused", Text(refusal, "expect"));
            Assert.ThrowsAny<Exception>(() => Opener.OpenSigned(Opener.Bytes(Text(refusal, "blobB64url")), key, from));
        }
    }

    [Theory]
    [MemberData(nameof(MessageCases))]
    public void MessageCaseBlobMatchesTheVector(string name)
    {
        var c = Find(Vectors.GetProperty("messageCases").GetProperty("cases"), name);
        var publicKey = Bytes(Vectors.GetProperty("recipient"), "publicKeyHex");

        var blob = Blob.Seal(Bytes(c, "messageHex"), publicKey, Bytes(c, "ephemeralPrivateKeyHex"));

        Assert.Equal(Text(c, "blobB64url"), Subscriptions.Base64Url.Encode(blob));
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void FreshBlobOpensToItsMessageWithANewEphemeralKeyEachTime(string name)
    {
        var c = Find(Vectors.GetProperty("cases"), name);
        var recipient = Vectors.GetProperty("recipient");
        var message = Bytes(c, "messageHex");

        var first = Blob.Seal(message, Bytes(recipient, "publicKeyHex"));
        var second = Blob.Seal(message, Bytes(recipient, "publicKeyHex"));

        Assert.Equal(Blob.Size, first.Length);
        Assert.Equal(Blob.Version1, first[0]);
        Assert.NotEqual(first[1..33], second[1..33]);
        Assert.Equal(message, Opener.Open(first, Bytes(recipient, "privateKeyHex")));
        Assert.Equal(message, Opener.Open(second, Bytes(recipient, "privateKeyHex")));
    }

    [Fact]
    public void VectorsRefusalsDontOpen()
    {
        var privateKey = Bytes(Vectors.GetProperty("recipient"), "privateKeyHex");
        foreach (var refusal in Vectors.GetProperty("refusals").EnumerateArray())
        {
            // A case with its own key is a good blob opened with another sign-in's key.
            var key = refusal.TryGetProperty("privateKeyHex", out _) ? Bytes(refusal, "privateKeyHex") : privateKey;
            Assert.Equal("refused", Text(refusal, "expect"));
            Assert.ThrowsAny<Exception>(() => Opener.Open(Text(refusal, "blobB64url"), key));
        }
    }

    [Fact]
    public void ChangedVersionByteDoesntOpenEvenAsVersionOne()
    {
        // The version byte is the AAD: a blob sealed under another AAD fails the tag when read as v1.
        var keys = KeyPair.New();
        var message = new byte[PushMessage.Size];
        var (enc, ciphertext) = Hpke.Seal(keys.Public, Blob.Info(Blob.Version1), new byte[] { 2 }, message);
        byte[] blob = [Blob.Version1, .. enc, .. ciphertext];

        Assert.ThrowsAny<Exception>(() => Opener.Open(blob, keys.Private));
    }

    [Fact]
    public void BlobIsRefusedForAWrongSizeMessageOrKey()
    {
        var keys = KeyPair.New();
        Assert.Throws<ArgumentException>(() => Blob.Seal(new byte[PushMessage.Size - 1], keys.Public));
        Assert.Throws<ArgumentException>(() => Blob.Seal(new byte[PushMessage.Size], keys.Public[..31]));
        Assert.Throws<ArgumentException>(() => Blob.SealSigned(new byte[PushMessage.Size - 1], keys.Public, keys.Private));
        Assert.Throws<ArgumentException>(() => Blob.SealSigned(new byte[PushMessage.Size], keys.Public[..31], keys.Private));
        Assert.Throws<ArgumentException>(() => Blob.SealSigned(new byte[PushMessage.Size], keys.Public, keys.Private[..31]));
    }

    [Fact]
    public void KeyOfSmallOrderIsNeverSealedTo()
    {
        // X25519's output for these is all zeros, whatever the ephemeral key: RFC 9180 § 7.1.4 says to stop.
        Assert.ThrowsAny<InvalidOperationException>(() => Blob.Seal(new byte[PushMessage.Size], new byte[32]));
        var one = new byte[32];
        one[0] = 1;
        Assert.ThrowsAny<InvalidOperationException>(() => Blob.Seal(new byte[PushMessage.Size], one));
        Assert.ThrowsAny<InvalidOperationException>(() => Blob.SealSigned(new byte[PushMessage.Size], one, KeyPair.New().Private));
    }

    [Theory]
    [MemberData(nameof(EncodingTests.LowOrderPoints), MemberType = typeof(EncodingTests))]
    public void DiffieHellmanWhoseOutputIsAllZerosIsRefusedForBothOfAuthModes(string publicKey)
    {
        // Auth mode runs it twice, with the ephemeral key and with the sender's.
        Assert.ThrowsAny<InvalidOperationException>(() => Hpke.DiffieHellman(KeyPair.New().Private, Convert.FromHexString(publicKey)));
    }

    private static TheoryData<string> Names(JsonElement cases)
    {
        var data = new TheoryData<string>();
        foreach (var c in cases.EnumerateArray())
        {
            data.Add(c.GetProperty("name").GetString()!);
        }

        return data;
    }

    private static JsonElement Find(JsonElement cases, string name) =>
        cases.EnumerateArray().Single(c => c.GetProperty("name").GetString() == name);

    private static string Text(JsonElement element, string name) => element.GetProperty(name).GetString()!;

    private static byte[] Bytes(JsonElement element, string name) => Convert.FromHexString(Text(element, name));

    private static string Hex(byte[] bytes) => Convert.ToHexString(bytes).ToLowerInvariant();

    private static JsonElement Load(string folder, string file)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, "docs", "protocol", folder, file);
            if (File.Exists(path))
            {
                return JsonDocument.Parse(File.ReadAllText(path)).RootElement.Clone();
            }
        }

        throw new FileNotFoundException($"docs/protocol/{folder}/{file} isn't above the test's folder.");
    }
}
