using System.Buffers.Binary;

namespace Jellyfin.Plugin.Finly.Sending;

/// <summary>
/// The message inside one subscription's blob (PROTOCOL.md § 10): the titles it lists, or <b>many</b>, and
/// when the first of them was added. It is encoded when it is sealed, which sets <c>sealedAt</c>.
/// </summary>
public sealed class PushMessage
{
    /// <summary>The message version this plugin writes.</summary>
    public const byte Version = 1;

    /// <summary>The size of a v1 message, in bytes.</summary>
    public const int Size = 432;

    /// <summary>The most titles a v1 message lists. Past that, it sets <b>many</b> and lists none.</summary>
    public const int MaxTitles = 24;

    private const int TitleSize = 17;
    private const int TitlesOffset = 11;

    /// <summary>Initializes a new instance of the <see cref="PushMessage"/> class.</summary>
    /// <param name="titles">The titles, in the order they were first added. None when <paramref name="many"/> is set.</param>
    /// <param name="many">Whether more titles changed than a message lists.</param>
    /// <param name="firstAddedAt">When the first of these items was added.</param>
    /// <exception cref="ArgumentException">More than 24 titles, titles with <b>many</b>, or no titles without it.</exception>
    public PushMessage(IReadOnlyList<Title> titles, bool many, DateTimeOffset firstAddedAt)
    {
        if (many ? titles.Count != 0 : titles.Count is 0 or > MaxTitles)
        {
            throw new ArgumentException("A message lists 1 to 24 titles, or none with many set.", nameof(titles));
        }

        Titles = titles;
        Many = many;
        FirstAddedAt = firstAddedAt;
    }

    /// <summary>Gets the titles, in the order they were first added. Empty when <see cref="Many"/> is set.</summary>
    public IReadOnlyList<Title> Titles { get; }

    /// <summary>Gets a value indicating whether more titles changed than a message lists.</summary>
    public bool Many { get; }

    /// <summary>Gets when the first of these items was added.</summary>
    public DateTimeOffset FirstAddedAt { get; }

    /// <summary>Writes the message's 432 bytes (PROTOCOL.md § 10).</summary>
    /// <param name="sealedAt">When the plugin seals it.</param>
    /// <returns>The message.</returns>
    public byte[] Encode(DateTimeOffset sealedAt)
    {
        var message = new byte[Size];
        message[0] = Version;
        message[1] = Many ? (byte)1 : (byte)0;
        BinaryPrimitives.WriteUInt32BigEndian(message.AsSpan(2, 4), UnixSeconds(FirstAddedAt));
        BinaryPrimitives.WriteUInt32BigEndian(message.AsSpan(6, 4), UnixSeconds(sealedAt));
        message[10] = (byte)Titles.Count;
        for (var i = 0; i < Titles.Count; i++)
        {
            var at = TitlesOffset + (TitleSize * i);
            message[at] = (byte)Titles[i].Kind;

            // The 16 bytes of the ID's 32 hex digits, in order: not ToByteArray(), whose first three fields are little-endian.
            Titles[i].Id.TryWriteBytes(message.AsSpan(at + 1, 16), bigEndian: true, out _);
        }

        return message;
    }

    private static uint UnixSeconds(DateTimeOffset time) =>
        (uint)Math.Clamp(time.ToUnixTimeSeconds(), uint.MinValue, uint.MaxValue);
}
