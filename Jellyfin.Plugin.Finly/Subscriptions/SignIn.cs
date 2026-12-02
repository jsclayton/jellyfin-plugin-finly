namespace Jellyfin.Plugin.Finly.Subscriptions;

/// <summary>
/// One sign-in, as its device row names it: the user, the client's <c>DeviceId</c>, and the row's own
/// <c>Id</c>. Always read from the row the request's token belongs to (PROTOCOL.md § 11).
/// </summary>
/// <param name="UserId">The Jellyfin user.</param>
/// <param name="DeviceId">The sign-in's Jellyfin <c>DeviceId</c>.</param>
/// <param name="DeviceRowId">The device row's internal <c>Id</c>.</param>
public sealed record SignIn(Guid UserId, string DeviceId, int DeviceRowId);
