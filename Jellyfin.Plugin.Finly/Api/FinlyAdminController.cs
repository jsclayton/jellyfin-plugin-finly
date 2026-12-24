using System.Text.Json;
using Jellyfin.Plugin.Finly.Configuration;
using Jellyfin.Plugin.Finly.Subscriptions;
using MediaBrowser.Common.Api;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.Finly.Api;

/// <summary>
/// The routes behind the plugin's page in Jellyfin's dashboard. Only an admin may call them. They show how many
/// subscriptions the plugin holds, a count and nothing more, the relay, which is fixed, and whether the subscriptions
/// file couldn't be read; and they change the switch that stops all sending.
/// </summary>
[Route("Finly/Admin")]
[Authorize(Policy = Policies.RequiresElevation)]
public class FinlyAdminController : ControllerBase
{
    private readonly SubscriptionService _subscriptions;
    private readonly FinlySettings _settings;

    /// <summary>Initializes a new instance of the <see cref="FinlyAdminController"/> class.</summary>
    /// <param name="subscriptions">The subscriptions.</param>
    /// <param name="settings">The plugin's settings.</param>
    public FinlyAdminController(SubscriptionService subscriptions, FinlySettings settings)
    {
        _subscriptions = subscriptions;
        _settings = settings;
    }

    /// <summary>
    /// The page's state: the switch, whether the plugin sends, the relay, the count of subscriptions, whether a later
    /// version of the plugin wrote the subscriptions file, and whether a file that couldn't be read is kept beside it.
    /// </summary>
    /// <returns>The answer.</returns>
    [HttpGet]
    public IActionResult GetState() => State();

    /// <summary>
    /// Saves the switch, <c>{"enabled": true}</c>. Any other field is ignored: the relay can't be changed.
    /// Subscriptions are kept either way.
    /// </summary>
    /// <returns>The page's new state.</returns>
    [HttpPost]
    public async Task<IActionResult> PostState()
    {
        var body = await FinlyController.ReadBody(HttpContext).ConfigureAwait(false);
        if (body is null || !TryRead(body, out var enabled))
        {
            return FinlyController.Error(StatusCodes.Status400BadRequest, "bad_request");
        }

        _settings.Save(enabled);
        return State();
    }

    private static bool TryRead(byte[] body, out bool enabled)
    {
        enabled = false;
        try
        {
            using var json = JsonDocument.Parse(body);
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("enabled", out var e) || (e.ValueKind != JsonValueKind.True && e.ValueKind != JsonValueKind.False))
            {
                return false;
            }

            enabled = e.GetBoolean();
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private ContentResult State() => FinlyController.Json(StatusCodes.Status200OK, w =>
    {
        w.WriteBoolean("enabled", _settings.SwitchOn);
        w.WriteBoolean("sending", _settings.Enabled);
        w.WriteString("relay", _settings.Relay);
        w.WriteNumber("subscriptions", _subscriptions.Count);
        w.WriteBoolean("laterVersion", _subscriptions.IsLaterVersion);
        w.WriteBoolean("unreadKept", _subscriptions.HasUnreadFile);
    });
}
