namespace Jellyfin.Plugin.Finly.Subscriptions;

/// <summary>Base64url with no padding, read strictly (PROTOCOL.md § 1).</summary>
public static class Base64Url
{
    /// <summary>Encodes bytes as base64url, with no padding.</summary>
    /// <param name="bytes">The bytes.</param>
    /// <returns>The text.</returns>
    public static string Encode(ReadOnlySpan<byte> bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>
    /// Decodes base64url text, refusing any other alphabet, padding, or text that doesn't encode back to itself.
    /// </summary>
    /// <param name="text">The text.</param>
    /// <param name="bytes">The bytes, when it decodes.</param>
    /// <returns>Whether it decoded.</returns>
    public static bool TryDecode(string text, out byte[] bytes)
    {
        bytes = Array.Empty<byte>();
        if (text.Length % 4 == 1)
        {
            return false;
        }

        foreach (var c in text)
        {
            if (!(c is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9') or '-' or '_'))
            {
                return false;
            }
        }

        var standard = text.Replace('-', '+').Replace('_', '/');
        standard += new string('=', (4 - (standard.Length % 4)) % 4);
        byte[] decoded;
        try
        {
            decoded = Convert.FromBase64String(standard);
        }
        catch (FormatException)
        {
            return false;
        }

        // Unused trailing bits must be zero: the text must be the one encoding of these bytes.
        if (!string.Equals(Encode(decoded), text, StringComparison.Ordinal))
        {
            return false;
        }

        bytes = decoded;
        return true;
    }
}
