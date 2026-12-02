using System.Text.Json;
using Jellyfin.Plugin.Finly.Sending;

namespace Jellyfin.Plugin.Finly.Tests;

/// <summary>The message inside the blob (PROTOCOL.md § 10), against <c>docs/protocol/vectors/blob.json</c>.</summary>
public class MessageTests
{
    private static readonly JsonElement Vectors = LoadVectors();

    public static TheoryData<string> Cases()
    {
        var data = new TheoryData<string>();
        foreach (var c in Vectors.GetProperty("cases").EnumerateArray())
        {
            data.Add(c.GetProperty("name").GetString()!);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void MessageMatchesTheVector(string name)
    {
        var c = Vectors.GetProperty("cases").EnumerateArray().Single(x => x.GetProperty("name").GetString() == name);
        var m = c.GetProperty("message");
        var titles = m.GetProperty("items").EnumerateArray()
            .Select(i => new Title(
                i.GetProperty("kind").GetString() == "series" ? TitleKind.Series : TitleKind.Movie,
                Guid.ParseExact(i.GetProperty("id").GetString()!, "N")))
            .ToArray();
        var message = new PushMessage(
            titles,
            m.GetProperty("many").GetBoolean(),
            DateTimeOffset.FromUnixTimeSeconds(m.GetProperty("firstAddedAt").GetInt64()));

        var bytes = message.Encode(DateTimeOffset.FromUnixTimeSeconds(m.GetProperty("sealedAt").GetInt64()));

        Assert.Equal(PushMessage.Size, bytes.Length);
        Assert.Equal(c.GetProperty("messageHex").GetString(), Convert.ToHexString(bytes).ToLowerInvariant());
    }

    [Fact]
    public void ItemIdIsWrittenInItsHexOrderNotDotNetsOwn()
    {
        var id = Vectors.GetProperty("itemId");
        var message = new PushMessage(new[] { new Title(TitleKind.Movie, Guid.Parse(id.GetProperty("dashed").GetString()!)) }, false, DateTimeOffset.UnixEpoch);

        var written = Convert.ToHexString(message.Encode(DateTimeOffset.UnixEpoch).AsSpan(12, 16)).ToLowerInvariant();

        Assert.Equal(id.GetProperty("rightHex").GetString(), written);
        Assert.NotEqual(id.GetProperty("wrongHex").GetString(), written);
    }

    [Fact]
    public void MessageRefusesWhatAReaderWouldRefuse()
    {
        var title = new Title(TitleKind.Movie, Guid.NewGuid());
        Assert.Throws<ArgumentException>(() => new PushMessage(Enumerable.Repeat(title, 25).ToArray(), false, DateTimeOffset.UnixEpoch));
        Assert.Throws<ArgumentException>(() => new PushMessage(new[] { title }, true, DateTimeOffset.UnixEpoch));
        Assert.Throws<ArgumentException>(() => new PushMessage(Array.Empty<Title>(), false, DateTimeOffset.UnixEpoch));
    }

    [Fact]
    public void PendingTitlesSayManyPastTwentyFour()
    {
        var pending = new PendingTitles();
        var start = DateTimeOffset.UnixEpoch.AddDays(20_000);
        var titles = Enumerable.Range(0, 24).Select(i => (new Title(TitleKind.Movie, Guid.NewGuid()), start.AddSeconds(i))).ToList();
        pending.Add(titles);
        pending.Add(titles.Take(3));
        Assert.Equal(24, pending.ToMessage().Titles.Count);
        Assert.False(pending.ToMessage().Many);

        pending.Add(new[] { (new Title(TitleKind.Series, Guid.NewGuid()), start.AddMinutes(-1)) });
        var message = pending.ToMessage();
        Assert.True(message.Many);
        Assert.Empty(message.Titles);
        Assert.Equal(start.AddMinutes(-1), message.FirstAddedAt);
    }

    private static JsonElement LoadVectors()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, "docs", "protocol", "vectors", "blob.json");
            if (File.Exists(path))
            {
                return JsonDocument.Parse(File.ReadAllText(path)).RootElement.Clone();
            }
        }

        throw new FileNotFoundException("docs/protocol/vectors/blob.json isn't above the test's folder.");
    }
}
