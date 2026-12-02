using System.Text.Json;
using Jellyfin.Plugin.Finly.Sending;

namespace Jellyfin.Plugin.Finly.Tests;

/// <summary>
/// The blob's HPKE (PROTOCOL.md § 9), against RFC 9180 § A.2.1 (<c>docs/protocol/gen/rfc9180-a2-1.json</c>) and the
/// protocol's own vectors (<c>docs/protocol/vectors/blob.json</c>): every step of the sender, byte for byte.
/// </summary>
public class BlobTests
{
    private static readonly JsonElement Vectors = Load("vectors", "blob.json");
    private static readonly JsonElement Rfc = Load("gen", "rfc9180-a2-1.json");

    public static TheoryData<string> Cases() => Names(Vectors.GetProperty("cases"));

    public static TheoryData<string> MessageCases() => Names(Vectors.GetProperty("messageCases").GetProperty("cases"));

    [Fact]
    public void SuiteIsTheProtocols()
    {
        var suite = Vectors.GetProperty("suite");
        Assert.Equal("0x0020", suite.GetProperty("kem").GetString());
        Assert.Equal("0x0001", suite.GetProperty("kdf").GetString());
        Assert.Equal("0x0003", suite.GetProperty("aead").GetString());
        Assert.Equal(Vectors.GetProperty("infoHex").GetString(), Hex(Blob.Info));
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

    [Theory]
    [MemberData(nameof(Cases))]
    public void BlobMatchesTheVector(string name)
    {
        var c = Find(Vectors.GetProperty("cases"), name);
        var publicKey = Bytes(Vectors.GetProperty("recipient"), "publicKeyHex");
        var ephemeral = Bytes(c, "ephemeralPrivateKeyHex");

        var context = Hpke.SetupBaseS(publicKey, Blob.Info, ephemeral);
        Assert.Equal(Text(c, "encHex"), Hex(context.Enc));
        Assert.Equal(Text(c, "sharedSecretHex"), Hex(context.SharedSecret));
        Assert.Equal(Text(c, "keyHex"), Hex(context.Key));
        Assert.Equal(Text(c, "baseNonceHex"), Hex(context.BaseNonce));
        Assert.Equal(Text(c, "aadHex"), Hex(Blob.Aad));

        var blob = Blob.Seal(Bytes(c, "messageHex"), publicKey, ephemeral);
        Assert.Equal(Text(c, "blobHex"), Hex(blob));
        Assert.Equal(Text(c, "blobB64url"), Subscriptions.Base64Url.Encode(blob));
        Assert.Equal(c.GetProperty("blobBytes").GetInt32(), blob.Length);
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
        Assert.Equal(Blob.Version, first[0]);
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
        var (enc, ciphertext) = Hpke.Seal(keys.Public, Blob.Info, new byte[] { 2 }, message);
        byte[] blob = [Blob.Version, .. enc, .. ciphertext];

        Assert.ThrowsAny<Exception>(() => Opener.Open(blob, keys.Private));
    }

    [Fact]
    public void BlobIsRefusedForAWrongSizeMessageOrKey()
    {
        var keys = KeyPair.New();
        Assert.Throws<ArgumentException>(() => Blob.Seal(new byte[PushMessage.Size - 1], keys.Public));
        Assert.Throws<ArgumentException>(() => Blob.Seal(new byte[PushMessage.Size], keys.Public[..31]));
    }

    [Fact]
    public void KeyOfSmallOrderIsNeverSealedTo()
    {
        // X25519's output for these is all zeros, whatever the ephemeral key: RFC 9180 § 7.1.4 says to stop.
        Assert.ThrowsAny<InvalidOperationException>(() => Blob.Seal(new byte[PushMessage.Size], new byte[32]));
        var one = new byte[32];
        one[0] = 1;
        Assert.ThrowsAny<InvalidOperationException>(() => Blob.Seal(new byte[PushMessage.Size], one));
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
