namespace Jellyfin.Plugin.Finly.Sending;

/// <summary>What a title is, as the message's kind byte says it (PROTOCOL.md § 10).</summary>
public enum TitleKind : byte
{
    /// <summary>A series. An added episode or season is listed as its series.</summary>
    Series = 1,

    /// <summary>A movie.</summary>
    Movie = 2,
}

/// <summary>One title a message lists: a series or a movie, by its Jellyfin item ID (PROTOCOL.md § 10).</summary>
/// <param name="Kind">A series or a movie.</param>
/// <param name="Id">The series' or the movie's Jellyfin item ID.</param>
public readonly record struct Title(TitleKind Kind, Guid Id);
