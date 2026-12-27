namespace Jellyfin.Plugin.Finly.Subscriptions;

/// <summary>One sign-in's subscription: PROTOCOL.md § 12.1's fields, and nothing else.</summary>
/// <param name="UserId">The Jellyfin user.</param>
/// <param name="DeviceId">The sign-in's Jellyfin <c>DeviceId</c>.</param>
/// <param name="DeviceRowId">The sign-in's device row <c>Id</c>: which sign-in on that <c>DeviceId</c> registered.</param>
/// <param name="Handle">The handle, as the app sent it.</param>
/// <param name="PublicKey">The X25519 public key, 32 bytes.</param>
/// <param name="BlobVersion">The blob version chosen at register.</param>
/// <param name="Created">When it was first registered.</param>
/// <param name="Renewed">When it was last registered.</param>
/// <param name="SenderKey">
/// The plugin's key pair for a version 2 subscription. <c>null</c> for version 1, and for a version 2 subscription
/// whose stored key is missing or unusable: nothing is sent to that one until its app registers again.
/// </param>
public sealed record Subscription(
    Guid UserId,
    string DeviceId,
    int DeviceRowId,
    string Handle,
    byte[] PublicKey,
    int BlobVersion,
    DateTimeOffset Created,
    DateTimeOffset Renewed,
    SenderKey? SenderKey = null)
{
    /// <summary>How long a subscription lasts without renewal (PROTOCOL.md § 14).</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromDays(60);

    /// <summary>Gets when it ends unless it is renewed: the renewal date plus 60 days.</summary>
    public DateTimeOffset ExpiresAt => Renewed + Lifetime;

    /// <summary>Whether it is this sign-in's: the same user, <c>DeviceId</c> and device row.</summary>
    /// <param name="signIn">The sign-in.</param>
    /// <returns>Whether it belongs to that sign-in.</returns>
    public bool BelongsTo(SignIn signIn) =>
        UserId.Equals(signIn.UserId)
        && string.Equals(DeviceId, signIn.DeviceId, StringComparison.Ordinal)
        && DeviceRowId == signIn.DeviceRowId;

    /// <summary>Whether it is past its 60 days without renewal.</summary>
    /// <param name="now">The time now.</param>
    /// <returns>Whether it has expired.</returns>
    public bool HasExpired(DateTimeOffset now) => now >= ExpiresAt;
}
