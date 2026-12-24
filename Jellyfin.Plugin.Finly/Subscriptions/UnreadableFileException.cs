namespace Jellyfin.Plugin.Finly.Subscriptions;

/// <summary>Why the subscriptions file isn't one this version of the plugin reads. Only this is ever logged.</summary>
public enum UnreadableKind
{
    /// <summary>A later version of the plugin wrote it. It isn't damaged, and must be left as it is.</summary>
    LaterVersion,

    /// <summary>It isn't valid JSON.</summary>
    NotJson,

    /// <summary>It has no version, or one lower than any the plugin wrote.</summary>
    NoKnownVersion,

    /// <summary>It has no list of subscriptions, or a row in it isn't a subscription.</summary>
    BadRows,
}

/// <summary>The subscriptions file was read, and isn't one this version of the plugin reads. It says nothing of its content.</summary>
public sealed class UnreadableFileException : Exception
{
    /// <summary>Initializes a new instance of the <see cref="UnreadableFileException"/> class.</summary>
    /// <param name="kind">Why.</param>
    public UnreadableFileException(UnreadableKind kind)
        : base("The subscriptions file can't be read: " + kind)
    {
        Kind = kind;
    }

    /// <summary>Gets why the file can't be read.</summary>
    public UnreadableKind Kind { get; }
}
