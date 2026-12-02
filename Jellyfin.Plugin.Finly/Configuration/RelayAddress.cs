namespace Jellyfin.Plugin.Finly.Configuration;

/// <summary>
/// A relay's address in the protocol's normal form (PROTOCOL.md § 11.1): <c>https</c>, the scheme and
/// host in lowercase, no default port, no trailing slash, and no query, fragment or user name.
/// </summary>
public static class RelayAddress
{
    /// <summary>
    /// Puts an address in normal form.
    /// </summary>
    /// <param name="value">The address as given.</param>
    /// <returns>The address in normal form, or <c>null</c> when it isn't an <c>https</c> address the plugin may post to.</returns>
    public static string? Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)
            || !Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri)
            || !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.Ordinal)
            || uri.UserInfo.Length > 0
            || uri.Query.Length > 0
            || uri.Fragment.Length > 0
            || value.Contains('?', StringComparison.Ordinal)
            || value.Contains('#', StringComparison.Ordinal)
            || uri.IdnHost.Length == 0)
        {
            return null;
        }

        var port = uri.IsDefaultPort ? string.Empty : ":" + uri.Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var path = uri.AbsolutePath.TrimEnd('/');
        return "https://" + uri.IdnHost.ToLowerInvariant() + port + path;
    }
}
