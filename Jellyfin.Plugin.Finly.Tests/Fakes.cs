using System.Reflection;
using System.Text;
using System.Text.Json;
using Jellyfin.Data.Dtos;
using Jellyfin.Data.Queries;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Entities.Security;
using Jellyfin.Plugin.Finly.Api;
using Jellyfin.Plugin.Finly.Configuration;
using Jellyfin.Plugin.Finly.Sending;
using Jellyfin.Plugin.Finly.Subscriptions;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Devices;
using MediaBrowser.Controller.Net;
using MediaBrowser.Model.Devices;
using MediaBrowser.Model.Dto;
using Jellyfin.Data.Events;
using MediaBrowser.Model.Querying;
using MediaBrowser.Model.Serialization;
using MediaBrowser.Model.Session;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jellyfin.Plugin.Finly.Tests;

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

/// <summary>
/// A server with the plugin: its device rows, its clock, its data folder and its routes. The store and the
/// settings are wired to the plugin as Jellyfin wires them.
/// </summary>
internal sealed class TestServer : IDisposable
{
    private readonly string _root = Path.Combine(AppContext.BaseDirectory, "test-data", Guid.NewGuid().ToString("N"));

    /// <summary>Initializes a new instance of the <see cref="TestServer"/> class.</summary>
    /// <param name="relay">A stand-in relay. None means Finly's relay.</param>
    public TestServer(string relay = FinlySettings.FinlyRelay)
    {
        Plugin = new Plugin(new TestPaths(_root), Xml, NullLogger<Plugin>.Instance);
        Folder = Plugin.DataFolderPath;
        Directory.CreateDirectory(Folder);
        Store = PluginServiceRegistrator.NewStore(() => Plugin);
        Settings = PluginServiceRegistrator.NewSettings(() => Plugin, () => Subscriptions!.IsLaterVersion, relay);
        Subscriptions = NewService();
    }

    public Plugin Plugin { get; }

    /// <summary>Where the plugin saves its settings.</summary>
    public RecordingXml Xml { get; } = new();

    public FinlySettings Settings { get; }

    public FakeDeviceManager Devices { get; } = new();

    public QueueTime Time { get; } = new();

    public FakeAuthorizationContext Authorization { get; } = new();

    public PluginConfiguration Configuration => Plugin.Configuration;

    public string Folder { get; }

    public SubscriptionStore Store { get; }

    public SubscriptionService Subscriptions { get; private set; }

    /// <summary>What the plugin logged about its subscriptions, across restarts.</summary>
    public RecordingLogger<SubscriptionService> SubscriptionsLogger { get; } = new();

    /// <summary>Gets or sets the seals the plugin tried at start-up. By default they are the plugin's own, and work.</summary>
    public SealCheck Seals { get; set; } = new(NullLogger<SealCheck>.Instance);

    /// <summary>Gets where a subscriptions file the plugin couldn't read is kept.</summary>
    public string UnreadPath => Path.Combine(Folder, "subscriptions.json.unread");

    /// <summary>Starts the service again from the file, as a server restart does.</summary>
    public void Restart() => Subscriptions = NewService();

    /// <summary>The server starts with this subscriptions file.</summary>
    public void RestartWithFile(string content)
    {
        File.WriteAllText(Store.FilePath, content);
        Restart();
    }

    /// <summary>
    /// Everything in the plugin's data folder: each entry's name, its last write, its mode and its bytes.
    /// </summary>
    public IReadOnlyList<string> FolderContents() =>
        Directory.EnumerateFileSystemEntries(Folder)
            .Order(StringComparer.Ordinal)
            .Select(path => string.Join(
                ' ',
                Path.GetFileName(path),
                File.GetLastWriteTimeUtc(path).Ticks,
                File.GetAttributes(path),
                OperatingSystem.IsWindows() ? string.Empty : File.GetUnixFileMode(path),
                File.Exists(path) ? Convert.ToHexString(File.ReadAllBytes(path)) : "folder"))
            .ToList();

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

    /// <summary>The dashboard page's state, as an admin reads it.</summary>
    public Answer Admin() => Answer.From(NewAdminController(null).GetState());

    /// <summary>The dashboard page's save, as an admin sends it.</summary>
    public async Task<Answer> Admin(string body) => Answer.From(await NewAdminController(body).PostState());

    public Task<Answer> Admin(bool enabled) =>
        Admin(JsonSerializer.Serialize(new { enabled }));

    public void Dispose()
    {
        if (!Directory.Exists(_root))
        {
            return;
        }

        try
        {
            Directory.Delete(_root, true);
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
        new(Store, Devices, Time, SubscriptionsLogger);

    private static DefaultHttpContext NewRequest(string? body)
    {
        var http = new DefaultHttpContext();
        if (body is not null)
        {
            http.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
            http.Request.ContentType = "application/json";
        }

        return http;
    }

    private FinlyController NewController(string? body) =>
        new(Subscriptions, Devices, Authorization, Settings, Seals)
        {
            ControllerContext = new ControllerContext { HttpContext = NewRequest(body) },
        };

    private FinlyAdminController NewAdminController(string? body) =>
        new(Subscriptions, Settings)
        {
            ControllerContext = new ControllerContext { HttpContext = NewRequest(body) },
        };
}

/// <summary>Subscriptions files that this version of the plugin can't read.</summary>
internal static class Files
{
    /// <summary>A file from a later version, whose rows today's reader can't parse.</summary>
    public const string Later = """{"version":2,"subscriptions":{"ann":[{"userId":7,"handles":["secret-handle"]}]},"more":true}""";

    /// <summary>A file whose second row has no handle.</summary>
    public const string BadRow = """
        {"version":1,"subscriptions":[
        {"userId":"a0000000-0000-0000-0000-000000000001","deviceId":"ann-old","deviceRowId":1,"handle":"secret-handle","publicKey":"CQkJCQkJCQkJCQkJCQkJCQkJCQkJCQkJCQkJCQkJCQk","blobVersion":1,"created":"2026-12-01T00:00:00+00:00","renewed":"2026-12-01T00:00:00+00:00"},
        {"userId":"a0000000-0000-0000-0000-000000000001","deviceId":"ann-older","deviceRowId":2}]}
        """;

    /// <summary>
    /// What version 1.1.1 of the plugin wrote for two sign-ins of one person.
    /// </summary>
    public const string From111 = """{"version":1,"subscriptions":[{"userId":"a0000000-0000-0000-0000-000000000001","deviceId":"ann-phone","deviceRowId":11,"handle":"BwcHBwcHBwcHBwcHBwcHBwcHBwcHBwcHBwcHBwcHBwcHBwcHBwcHBwcHBwcHBwcHBwcHBwcHBwcHBwcHBwcHBwcHBwcHBwcHBwcHBwcHBwcHBwcHBwcHBwcHBwcHBwcHBwcHBwcHBwcH","publicKey":"CQkJCQkJCQkJCQkJCQkJCQkJCQkJCQkJCQkJCQkJCQk","blobVersion":1,"created":"2026-12-01T19:01:40+00:00","renewed":"2026-12-01T19:01:40+00:00"},{"userId":"a0000000-0000-0000-0000-000000000001","deviceId":"ann-ipad","deviceRowId":12,"handle":"CAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgI","publicKey":"CgoKCgoKCgoKCgoKCgoKCgoKCgoKCgoKCgoKCgoKCgo","blobVersion":1,"created":"2026-12-02T19:01:40.1234567+00:00","renewed":"2026-12-02T19:01:40.1234567+00:00"}]}""";

    public const string NotJson = "{ not json, but a secret-handle";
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

/// <summary>Jellyfin's XML serializer: keeps the settings it is asked to save, and reads new ones.</summary>
internal sealed class RecordingXml : IXmlSerializer
{
    public object? Saved { get; private set; }

    public object DeserializeFromStream(Type type, Stream stream) => throw new NotSupportedException();

    public void SerializeToStream(object obj, Stream stream) => throw new NotSupportedException();

    public void SerializeToFile(object obj, string file) => Saved = obj;

    public object DeserializeFromFile(Type type, string file) => Activator.CreateInstance(type)!;

    public object DeserializeFromBytes(Type type, byte[] buffer) => throw new NotSupportedException();
}

/// <summary>Jellyfin's paths, all under one folder.</summary>
internal sealed class TestPaths : IApplicationPaths
{
    public TestPaths(string root)
    {
        ProgramDataPath = root;
    }

    public string ProgramDataPath { get; }

    public string WebPath => Path.Combine(ProgramDataPath, "web");

    public string ProgramSystemPath => Path.Combine(ProgramDataPath, "system");

    public string DataPath => Path.Combine(ProgramDataPath, "data");

    public string ImageCachePath => Path.Combine(ProgramDataPath, "cache", "images");

    public string PluginsPath => Path.Combine(ProgramDataPath, "plugins");

    public string PluginConfigurationsPath => Path.Combine(PluginsPath, "configurations");

    public string LogDirectoryPath => Path.Combine(ProgramDataPath, "log");

    public string ConfigurationDirectoryPath => Path.Combine(ProgramDataPath, "config");

    public string SystemConfigurationFilePath => Path.Combine(ConfigurationDirectoryPath, "system.xml");

    public string CachePath => Path.Combine(ProgramDataPath, "cache");

    public string TempDirectory => Path.Combine(ProgramDataPath, "temp");

    public string VirtualDataPath => "%AppDataPath%";

    public string TrickplayPath => Path.Combine(DataPath, "trickplay");

    public string BackupPath => Path.Combine(DataPath, "backups");

    public void MakeSanityCheckOrThrow()
    {
    }

    public void CreateAndCheckMarker(string path, string markerName, bool recursive = false)
    {
    }
}

/// <summary>A logger that keeps what it is given.</summary>
internal sealed class RecordingLogger<T> : ILogger<T>
{
    public List<(LogLevel Level, string Message, Exception? Exception)> Entries { get; } = new();

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
        Entries.Add((logLevel, formatter(state, exception), exception));
}

/// <summary>
/// A test that closes a folder with its Unix mode. Skipped on Windows, which has no such mode, and as root,
/// who may search any folder.
/// </summary>
internal sealed class ClosedFolderFactAttribute : FactAttribute
{
    public ClosedFolderFactAttribute()
    {
        Skip = ClosedFolder.WhyNot;
    }
}

/// <summary>As <see cref="ClosedFolderFactAttribute"/>, for a theory.</summary>
internal sealed class ClosedFolderTheoryAttribute : TheoryAttribute
{
    public ClosedFolderTheoryAttribute()
    {
        Skip = ClosedFolder.WhyNot;
    }
}

/// <summary>A folder nobody may search for a while, so nothing in it can be reached.</summary>
internal sealed class ClosedFolder : IDisposable
{
    private readonly string _path;
    private readonly UnixFileMode _mode;

    public ClosedFolder(string path)
    {
        _path = path;
        if (!OperatingSystem.IsWindows())
        {
            _mode = File.GetUnixFileMode(path);
            File.SetUnixFileMode(path, UnixFileMode.None);
        }
    }

    /// <summary>Gets why a folder can't be closed here, or <c>null</c> when it can.</summary>
    public static string? WhyNot =>
        OperatingSystem.IsWindows() ? "Windows has no Unix modes"
        : Environment.IsPrivilegedProcess ? "root may search a closed folder"
        : null;

    public void Dispose()
    {
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(_path, _mode);
        }
    }
}

/// <summary>
/// A folder that is gone for a while with everything in it, as when its disk isn't mounted. When it comes back,
/// it covers whatever was made in its place meanwhile.
/// </summary>
internal sealed class FolderAway : IDisposable
{
    private readonly string _path;

    public FolderAway(string path)
    {
        _path = path;
        Directory.Move(path, path + "-away");
    }

    public void Dispose()
    {
        if (Directory.Exists(_path))
        {
            Directory.Delete(_path, true);
        }

        Directory.Move(_path + "-away", _path);
    }
}
