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
/// subscriptions the plugin holds, a count and nothing more, and change the relay and the switch that stops all
/// sending.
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

    /// <summary>The page's state: the switch, whether the plugin sends, the relay, and the count of subscriptions.</summary>
    /// <returns>The answer.</returns>
    [HttpGet]
    public IActionResult GetState() => State();

    /// <summary>
    /// Saves the switch and the relay, <c>{"enabled": true, "relay": "https://…"}</c>. A relay that isn't
    /// <c>https</c> is refused, <c>400 bad_relay</c>, and nothing is saved. Subscriptions are kept either way.
    /// </summary>
    /// <returns>The page's new state.</returns>
    [HttpPost]
    public async Task<IActionResult> PostState()
    {
        var body = await FinlyController.ReadBody(HttpContext).ConfigureAwait(false);
        if (body is null || !TryRead(body, out var enabled, out var relay))
        {
            return FinlyController.Error(StatusCodes.Status400BadRequest, "bad_request");
        }

        if (!_settings.Save(enabled, relay))
        {
            return FinlyController.Error(StatusCodes.Status400BadRequest, "bad_relay");
        }

        return State();
    }

    private static bool TryRead(byte[] body, out bool enabled, out string relay)
    {
        enabled = false;
        relay = string.Empty;
        try
        {
            using var json = JsonDocument.Parse(body);
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("enabled", out var e) || (e.ValueKind != JsonValueKind.True && e.ValueKind != JsonValueKind.False)
                || !root.TryGetProperty("relay", out var r) || r.ValueKind != JsonValueKind.String)
            {
                return false;
            }

            enabled = e.GetBoolean();
            relay = r.GetString()!;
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
        w.WriteString("relay", _settings.RelayAsSaved);
        w.WriteNumber("subscriptions", _subscriptions.Count);
    });
}
