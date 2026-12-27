using System.Globalization;
using System.Text;
using System.Text.Json;
using Jellyfin.Data.Queries;
using Jellyfin.Plugin.Finly.Configuration;
using Jellyfin.Plugin.Finly.Sending;
using Jellyfin.Plugin.Finly.Subscriptions;
using MediaBrowser.Controller.Devices;
using MediaBrowser.Controller.Net;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.Finly.Api;

/// <summary>
/// The plugin's routes (PROTOCOL.md § 11): <c>info</c>, <c>register</c> and <c>remove</c>. Each runs under the
/// caller's own sign-in, found by the request's token, never by a header's <c>DeviceId</c> or the body.
/// </summary>
/// <remarks>
/// The answers are written here rather than by Jellyfin's formatters, so their field names and their
/// order are the protocol's, whatever casing a client asks Jellyfin for.
/// </remarks>
[Route("Finly")]
[Authorize]
public class FinlyController : ControllerBase
{
    /// <summary>The route versions this plugin serves, <c>/Finly/v&lt;N&gt;/…</c>.</summary>
    public static readonly IReadOnlyList<int> Protocols = new[] { 1 };

    /// <summary>The largest request body a route reads (PROTOCOL.md § 11).</summary>
    public const int MaxBodyBytes = 4096;

    private const int MinHandleBytes = 30;
    private const int MaxHandleBytes = 1024;

    private readonly SubscriptionService _subscriptions;
    private readonly IDeviceManager _devices;
    private readonly IAuthorizationContext _authorization;
    private readonly FinlySettings _settings;
    private readonly SealCheck _seals;

    /// <summary>Initializes a new instance of the <see cref="FinlyController"/> class.</summary>
    /// <param name="subscriptions">The subscriptions.</param>
    /// <param name="devices">Jellyfin's device rows.</param>
    /// <param name="authorization">Reads the request's sign-in.</param>
    /// <param name="settings">The plugin's settings.</param>
    /// <param name="seals">Which blob versions the plugin can seal on this server.</param>
    public FinlyController(SubscriptionService subscriptions, IDeviceManager devices, IAuthorizationContext authorization, FinlySettings settings, SealCheck seals)
    {
        _subscriptions = subscriptions;
        _devices = devices;
        _authorization = authorization;
        _settings = settings;
        _seals = seals;
    }

    /// <summary><c>info</c>: whether the plugin is here, what it speaks, and this sign-in's subscription.</summary>
    /// <returns>The answer.</returns>
    [HttpGet("Info")]
    public async Task<IActionResult> GetInfo()
    {
        var (signIn, refusal) = await FindSignIn().ConfigureAwait(false);
        if (signIn is null)
        {
            return refusal!;
        }

        var subscription = _subscriptions.Find(signIn);
        return Json(StatusCodes.Status200OK, w =>
        {
            w.WriteString("version", typeof(Plugin).Assembly.GetName().Version?.ToString(3));
            WriteInts(w, "protocols", Protocols);
            w.WriteBoolean("enabled", _settings.Enabled);
            w.WriteString("relay", _settings.Relay);
            WriteInts(w, "blobVersions", _seals.BlobVersions);
            w.WritePropertyName("subscription");
            w.WriteStartObject();
            WriteSubscription(w, subscription);
            w.WriteEndObject();
        });
    }

    /// <summary><c>register</c>: creates or renews this sign-in's subscription.</summary>
    /// <returns>The answer.</returns>
    [HttpPut("v1/Subscription")]
    public async Task<IActionResult> PutSubscription()
    {
        var (signIn, refusal) = await FindSignIn().ConfigureAwait(false);
        if (signIn is null)
        {
            return refusal!;
        }

        if (!_settings.Enabled)
        {
            return Error(StatusCodes.Status503ServiceUnavailable, "disabled");
        }

        var body = await ReadBody(HttpContext).ConfigureAwait(false);
        if (body is null || !TryReadRegister(body, out var handleText, out var keyText, out var offered))
        {
            return Error(StatusCodes.Status400BadRequest, "bad_request");
        }

        if (!Base64Url.TryDecode(handleText, out var handle) || handle.Length < MinHandleBytes || handle.Length > MaxHandleBytes)
        {
            return Error(StatusCodes.Status400BadRequest, "bad_handle");
        }

        if (!Base64Url.TryDecode(keyText, out var publicKey) || !PublicKeys.IsUsable(publicKey))
        {
            return Error(StatusCodes.Status400BadRequest, "bad_public_key");
        }

        var common = offered.Where(v => _seals.BlobVersions.Contains(v)).DefaultIfEmpty(0).Max();
        if (common == 0)
        {
            return Json(StatusCodes.Status409Conflict, w =>
            {
                w.WriteString("error", "no_common_blob_version");
                WriteInts(w, "blobVersions", _seals.BlobVersions);
            });
        }

        var subscription = _subscriptions.Register(signIn, handleText, publicKey, common);
        if (subscription is null)
        {
            // The server is full, or sending went off for good since the check above (an uninstall).
            return Error(StatusCodes.Status503ServiceUnavailable, _settings.Enabled ? "full" : "disabled");
        }

        return Json(StatusCodes.Status200OK, w => WriteSubscription(w, subscription));
    }

    /// <summary><c>remove</c>: removes this sign-in's subscription.</summary>
    /// <returns>The answer.</returns>
    [HttpDelete("v1/Subscription")]
    public async Task<IActionResult> DeleteSubscription()
    {
        var (signIn, refusal) = await FindSignIn().ConfigureAwait(false);
        if (signIn is null)
        {
            return refusal!;
        }

        if (!_subscriptions.Remove(signIn))
        {
            // A later version's file may still hold this sign-in's subscription: never say it is gone. The app
            // keeps the removal and asks again.
            return Error(StatusCodes.Status503ServiceUnavailable, "disabled");
        }

        return StatusCode(StatusCodes.Status204NoContent);
    }

    private static bool TryReadRegister(byte[] body, out string handle, out string publicKey, out List<int> blobVersions)
    {
        handle = string.Empty;
        publicKey = string.Empty;
        blobVersions = new List<int>();
        try
        {
            using var json = JsonDocument.Parse(body);
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("handle", out var h) || h.ValueKind != JsonValueKind.String
                || !root.TryGetProperty("publicKey", out var k) || k.ValueKind != JsonValueKind.String
                || !root.TryGetProperty("blobVersions", out var v) || v.ValueKind != JsonValueKind.Array)
            {
                return false;
            }

            foreach (var version in v.EnumerateArray())
            {
                if (version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out var n))
                {
                    return false;
                }

                blobVersions.Add(n);
            }

            handle = h.GetString()!;
            publicKey = k.GetString()!;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private void WriteSubscription(Utf8JsonWriter w, Subscription? subscription)
    {
        w.WriteBoolean("registered", subscription is not null);
        if (subscription is not null)
        {
            w.WriteNumber("blobVersion", subscription.BlobVersion);
            w.WriteString("expiresAt", subscription.ExpiresAt.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture));

            // Not shown when it is missing, or when this server can't seal version 2: the app then registers again.
            if (subscription.SenderKey is { } sender && _seals.BlobVersions.Contains(Blob.Version2))
            {
                w.WriteString("senderPublicKey", Base64Url.Encode(sender.PublicKey()));
            }
        }
    }

    private static void WriteInts(Utf8JsonWriter w, string name, IEnumerable<int> values)
    {
        w.WriteStartArray(name);
        foreach (var value in values)
        {
            w.WriteNumberValue(value);
        }

        w.WriteEndArray();
    }

    /// <summary>A JSON answer, written in the order given.</summary>
    /// <param name="status">The status.</param>
    /// <param name="write">Writes the object's fields.</param>
    /// <returns>The answer.</returns>
    internal static ContentResult Json(int status, Action<Utf8JsonWriter> write)
    {
        using var buffer = new MemoryStream();
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            write(w);
            w.WriteEndObject();
        }

        return new ContentResult
        {
            StatusCode = status,
            ContentType = "application/json; charset=utf-8",
            Content = Encoding.UTF8.GetString(buffer.ToArray()),
        };
    }

    /// <summary>An error answer, <c>{"error": "&lt;code&gt;"}</c>.</summary>
    /// <param name="status">The status.</param>
    /// <param name="code">The error's code.</param>
    /// <returns>The answer.</returns>
    internal static ContentResult Error(int status, string code) => Json(status, w => w.WriteString("error", code));

    /// <summary>
    /// Finds the request's sign-in from the device row its token belongs to (PROTOCOL.md § 11). Nothing comes
    /// from the header's <c>DeviceId</c> or the body. An API key is no sign-in.
    /// </summary>
    private async Task<(SignIn? SignIn, IActionResult? Refusal)> FindSignIn()
    {
        var auth = await _authorization.GetAuthorizationInfo(HttpContext).ConfigureAwait(false);
        if (auth.IsApiKey)
        {
            return (null, Error(StatusCodes.Status403Forbidden, "not_a_sign_in"));
        }

        // A query with no token would match every row, so an empty token stops here.
        var token = auth.Token;
        if (string.IsNullOrEmpty(token))
        {
            return (null, StatusCode(StatusCodes.Status401Unauthorized));
        }

        var row = _devices.GetDevices(new DeviceQuery { AccessToken = token })
            .Items
            .FirstOrDefault(d => string.Equals(d.AccessToken, token, StringComparison.Ordinal));
        if (row is null || string.IsNullOrEmpty(row.DeviceId) || row.UserId.Equals(Guid.Empty))
        {
            return (null, StatusCode(StatusCodes.Status401Unauthorized));
        }

        return (new SignIn(row.UserId, row.DeviceId, row.Id), null);
    }

    /// <summary>Reads the request body, or <c>null</c> when it is over <see cref="MaxBodyBytes"/>.</summary>
    /// <param name="http">The request.</param>
    /// <returns>The body.</returns>
    internal static async Task<byte[]?> ReadBody(HttpContext http)
    {
        var buffer = new byte[MaxBodyBytes + 1];
        var length = 0;
        while (length < buffer.Length)
        {
            var read = await http.Request.Body.ReadAsync(buffer.AsMemory(length), http.RequestAborted).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            length += read;
        }

        return length > MaxBodyBytes ? null : buffer[..length];
    }
}
