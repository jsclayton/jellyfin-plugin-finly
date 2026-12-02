using System.Reflection;
using System.Text;
using System.Text.Json;
using Jellyfin.Data.Dtos;
using Jellyfin.Data.Queries;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Entities.Security;
using Jellyfin.Plugin.Finly.Api;
using Jellyfin.Plugin.Finly.Configuration;
using Jellyfin.Plugin.Finly.Subscriptions;
using MediaBrowser.Controller.Devices;
using MediaBrowser.Controller.Net;
using MediaBrowser.Model.Devices;
using MediaBrowser.Model.Dto;
using Jellyfin.Data.Events;
using MediaBrowser.Model.Querying;
using MediaBrowser.Model.Session;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jellyfin.Plugin.Finly.Tests;

/// <summary>A clock the test moves by hand.</summary>
internal sealed class ManualTime : TimeProvider
{
    public DateTimeOffset Now { get; set; } = new(2026, 12, 1, 19, 1, 40, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow() => Now;
}

/// <summary>Jellyfin's device rows, held in a list and queried as Jellyfin's own device manager does.</summary>
internal sealed class FakeDeviceManager : IDeviceManager
{
    private static readonly PropertyInfo IdProperty = typeof(Device).GetProperty(nameof(Device.Id))!;

    public event EventHandler<GenericEventArgs<Tuple<string, DeviceOptions>>>? DeviceOptionsUpdated
    {
        add { }
        remove { }
    }

    public List<Device> Rows { get; } = new();

    public List<DeviceQuery> Queries { get; } = new();

    /// <summary>Adds a sign-in: a device row with its token.</summary>
    public Device SignIn(Guid userId, string deviceId, int rowId, string token)
    {
        var row = new Device(userId, "Finly", "1.1.0", "iPhone", deviceId) { AccessToken = token };
        IdProperty.SetValue(row, rowId);
        Rows.Add(row);
        return row;
    }

    public QueryResult<Device> GetDevices(DeviceQuery query)
    {
        Queries.Add(query);
        var rows = Rows
            .Where(d => !query.UserId.HasValue || d.UserId.Equals(query.UserId.Value))
            .Where(d => query.DeviceId is null || d.DeviceId == query.DeviceId)
            .Where(d => query.AccessToken is null || d.AccessToken == query.AccessToken)
            .OrderBy(d => d.Id)
            .ToList();
        return new QueryResult<Device>(null, rows.Count, rows);
    }

    public Task<Device> CreateDevice(Device device) => throw new NotSupportedException();

    public void SaveCapabilities(string deviceId, ClientCapabilities capabilities) => throw new NotSupportedException();

    public ClientCapabilities GetCapabilities(string? deviceId) => throw new NotSupportedException();

    public DeviceInfoDto? GetDevice(string id) => throw new NotSupportedException();

    public QueryResult<DeviceInfo> GetDeviceInfos(DeviceQuery query) => throw new NotSupportedException();

    public QueryResult<DeviceInfoDto> GetDevicesForUser(Guid? userId) => throw new NotSupportedException();

    public Task DeleteDevice(Device device) => throw new NotSupportedException();

    public Task UpdateDevice(Device device) => throw new NotSupportedException();

    public bool CanAccessDevice(User user, string deviceId) => throw new NotSupportedException();

    public Task UpdateDeviceOptions(string deviceId, string? deviceName) => throw new NotSupportedException();

    public DeviceOptionsDto? GetDeviceOptions(string deviceId) => throw new NotSupportedException();

    public ClientCapabilitiesDto ToClientCapabilitiesDto(ClientCapabilities capabilities) => throw new NotSupportedException();
}

/// <summary>The request's authorization, as Jellyfin parsed it from the header.</summary>
internal sealed class FakeAuthorizationContext : IAuthorizationContext
{
    public AuthorizationInfo Info { get; set; } = new();

    public Task<AuthorizationInfo> GetAuthorizationInfo(HttpContext requestContext) => Task.FromResult(Info);

    public Task<AuthorizationInfo> GetAuthorizationInfo(HttpRequest requestContext) => Task.FromResult(Info);
}

/// <summary>A server with the plugin: its device rows, its clock, its data folder and its routes.</summary>
internal sealed class TestServer : IDisposable
{
    public TestServer()
    {
        Folder = Path.Combine(AppContext.BaseDirectory, "test-data", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Folder);
        Store = new SubscriptionStore(() => Folder);
        Subscriptions = NewService();
    }

    public FakeDeviceManager Devices { get; } = new();

    public ManualTime Time { get; } = new();

    public FakeAuthorizationContext Authorization { get; } = new();

    public PluginConfiguration Configuration { get; } = new();

    public string Folder { get; }

    public SubscriptionStore Store { get; }

    public SubscriptionService Subscriptions { get; private set; }

    /// <summary>Starts the service again from the file, as a server restart does.</summary>
    public void Restart() => Subscriptions = NewService();

    /// <summary>Makes the next request carry this token, as a person's sign-in.</summary>
    public void AsSignIn(string token, string? headerDeviceId = null)
    {
        Authorization.Info = new AuthorizationInfo { Token = token, DeviceId = headerDeviceId, IsAuthenticated = true };
    }

    public async Task<Answer> Info()
    {
        var controller = NewController(null);
        return Answer.From(await controller.GetInfo());
    }

    public async Task<Answer> Put(string body)
    {
        var controller = NewController(body);
        return Answer.From(await controller.PutSubscription());
    }

    public Task<Answer> Put(byte[] handle, byte[] publicKey, params int[] blobVersions) =>
        Put(JsonSerializer.Serialize(new { handle = Base64UrlOf(handle), publicKey = Base64UrlOf(publicKey), blobVersions }));

    public async Task<Answer> Delete()
    {
        var controller = NewController(null);
        return Answer.From(await controller.DeleteSubscription());
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(Folder, true);
        }
        catch (IOException)
        {
        }
    }

    public static string Base64UrlOf(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>A handle-shaped value: 105 bytes, each the given byte.</summary>
    public static byte[] Handle(byte fill = 7) => Enumerable.Repeat(fill, 105).ToArray();

    /// <summary>A usable public key: 32 bytes, each the given byte.</summary>
    public static byte[] Key(byte fill = 9) => Enumerable.Repeat(fill, 32).ToArray();

    private SubscriptionService NewService() =>
        new(Store, Devices, Time, NullLogger<SubscriptionService>.Instance);

    private FinlyController NewController(string? body)
    {
        var http = new DefaultHttpContext();
        if (body is not null)
        {
            http.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
            http.Request.ContentType = "application/json";
        }

        return new FinlyController(Subscriptions, Devices, Authorization, new FinlySettings(() => Configuration))
        {
            ControllerContext = new ControllerContext { HttpContext = http },
        };
    }
}

/// <summary>A route's answer: its status and, when it has one, its JSON body.</summary>
internal sealed record Answer(int Status, JsonElement? Body)
{
    public static Answer From(IActionResult result) => result switch
    {
        ContentResult content => new Answer(
            content.StatusCode ?? 200,
            content.Content is null ? null : JsonDocument.Parse(content.Content).RootElement.Clone()),
        StatusCodeResult status => new Answer(status.StatusCode, null),
        _ => throw new InvalidOperationException("unexpected result " + result.GetType()),
    };

    public string? Error => Body?.TryGetProperty("error", out var e) == true ? e.GetString() : null;

    public JsonElement Json => Body ?? throw new InvalidOperationException("no body");
}
