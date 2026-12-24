using System.Reflection;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.Finly.Api;
using Jellyfin.Plugin.Finly.Configuration;
using MediaBrowser.Common.Api;
using MediaBrowser.Model.Plugins;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;

namespace Jellyfin.Plugin.Finly.Tests;

/// <summary>The plugin's page in the dashboard, and the admin routes behind it.</summary>
public sealed class AdminTests : IDisposable
{
    private static readonly Guid Ann = Guid.Parse("a0000000-0000-0000-0000-000000000001");
    private static readonly Guid Bob = Guid.Parse("b0000000-0000-0000-0000-000000000002");

    private readonly TestServer _server = new();

    public AdminTests()
    {
        _server.Devices.SignIn(Ann, "ann-phone", 11, "ann-phone-token");
        _server.Devices.SignIn(Ann, "ann-ipad", 12, "ann-ipad-token");
        _server.Devices.SignIn(Bob, "bob-phone", 21, "bob-phone-token");
    }

    public void Dispose() => _server.Dispose();

    [Fact]
    public void OnlyAnAdminMayCallTheAdminRoutes()
    {
        var controller = typeof(FinlyAdminController);
        Assert.Equal("Finly/Admin", controller.GetCustomAttribute<RouteAttribute>()!.Template);

        // Jellyfin's elevated policy: a signed-in administrator. Anyone else is refused before the route runs.
        var authorize = Assert.Single(controller.GetCustomAttributes<AuthorizeAttribute>());
        Assert.Equal(Policies.RequiresElevation, authorize.Policy);

        var actions = controller.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);
        Assert.Equal(2, actions.Length);
        foreach (var action in actions)
        {
            Assert.Null(action.GetCustomAttribute<AllowAnonymousAttribute>());
            Assert.Empty(action.GetCustomAttributes<AuthorizeAttribute>());
        }

        string MethodOf(string action) =>
            controller.GetMethod(action)!.GetCustomAttribute<HttpMethodAttribute>()!.HttpMethods.Single();

        Assert.Equal("GET", MethodOf(nameof(FinlyAdminController.GetState)));
        Assert.Equal("POST", MethodOf(nameof(FinlyAdminController.PostState)));
    }

    [Fact]
    public void ThePersonRoutesAreNotAdminRoutes()
    {
        // The app's routes run under any person's sign-in; only the page's routes need an admin.
        var authorize = Assert.Single(typeof(FinlyController).GetCustomAttributes<AuthorizeAttribute>());
        Assert.Null(authorize.Policy);
    }

    [Fact]
    public void TheStateIsTheSwitchTheFixedRelayAndACountOnly()
    {
        var state = _server.Admin();

        Assert.Equal(200, state.Status);
        Assert.Equal(
            """{"enabled":true,"sending":true,"relay":"https://getfinly.app/apns","subscriptions":0,"laterVersion":false,"unreadKept":false}""",
            state.Json.GetRawText());
    }

    [Fact]
    public async Task TheCountIsHowManySubscriptionsThePluginHolds()
    {
        foreach (var token in new[] { "ann-phone-token", "ann-ipad-token", "bob-phone-token" })
        {
            _server.AsSignIn(token);
            Assert.Equal(200, (await _server.Put(TestServer.Handle(), TestServer.Key(), 1)).Status);
        }

        Assert.Equal(3, _server.Admin().Json.GetProperty("subscriptions").GetInt32());

        _server.AsSignIn("ann-ipad-token");
        await _server.Delete();
        Assert.Equal(2, _server.Admin().Json.GetProperty("subscriptions").GetInt32());

        // After a restart, the count comes from the file.
        _server.Restart();
        Assert.Equal(2, _server.Admin().Json.GetProperty("subscriptions").GetInt32());
    }

    [Fact]
    public async Task TurningTheSwitchOffStopsRegisterAndInfoSaysSoButKeepsSubscriptions()
    {
        _server.AsSignIn("ann-phone-token");
        await _server.Put(TestServer.Handle(), TestServer.Key(), 1);

        var off = await _server.Admin(false);

        Assert.Equal(200, off.Status);
        Assert.Equal(
            """{"enabled":false,"sending":false,"relay":"https://getfinly.app/apns","subscriptions":1,"laterVersion":false,"unreadKept":false}""",
            off.Json.GetRawText());
        Assert.False(Assert.IsType<PluginConfiguration>(_server.Xml.Saved).Enabled);

        var info = await _server.Info();
        Assert.False(info.Json.GetProperty("enabled").GetBoolean());
        Assert.True(info.Json.GetProperty("subscription").GetProperty("registered").GetBoolean());

        _server.AsSignIn("bob-phone-token");
        var put = await _server.Put(TestServer.Handle(), TestServer.Key(), 1);
        Assert.Equal(503, put.Status);
        Assert.Equal("disabled", put.Error);

        // The subscription Ann had is still there, in memory and in the file.
        Assert.Equal(Ann, Assert.Single(_server.Store.Load()).UserId);

        var on = await _server.Admin(true);
        Assert.True(on.Json.GetProperty("sending").GetBoolean());
        Assert.True((await _server.Info()).Json.GetProperty("enabled").GetBoolean());
        Assert.Equal(200, (await _server.Put(TestServer.Handle(), TestServer.Key(), 1)).Status);
        Assert.Equal(2, _server.Admin().Json.GetProperty("subscriptions").GetInt32());
    }

    [Theory]
    [InlineData("""{"enabled":false,"relay":"https://relay.example.com/apns"}""")]
    [InlineData("""{"enabled":false,"relay":"http://relay.example.com/apns"}""")]
    [InlineData("""{"enabled":false,"relay":null}""")]
    public async Task TheRelayCantBeChangedAndASaveThatNamesOneSavesOnlyTheSwitch(string body)
    {
        var saved = await _server.Admin(body);

        Assert.Equal(200, saved.Status);
        Assert.Equal(
            """{"enabled":false,"sending":false,"relay":"https://getfinly.app/apns","subscriptions":0,"laterVersion":false,"unreadKept":false}""",
            saved.Json.GetRawText());
        Assert.False(Assert.IsType<PluginConfiguration>(_server.Xml.Saved).Enabled);
        _server.AsSignIn("ann-phone-token");
        Assert.Equal("https://getfinly.app/apns", (await _server.Info()).Json.GetProperty("relay").GetString());
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("")]
    [InlineData("[]")]
    [InlineData("""{"relay":"https://getfinly.app/apns"}""")]
    [InlineData("""{}""")]
    [InlineData("""{"enabled":"false"}""")]
    [InlineData("""{"enabled":0}""")]
    [InlineData("""{"enabled":null}""")]
    public async Task ABadSaveIsRefusedAndNothingIsSaved(string body)
    {
        var refused = await _server.Admin(body);

        Assert.Equal(400, refused.Status);
        Assert.Equal("bad_request", refused.Error);
        Assert.Null(_server.Xml.Saved);
    }

    [Fact]
    public async Task TheStateSaysWhenALaterVersionWroteTheFile()
    {
        _server.RestartWithFile(Files.Later);

        for (var start = 0; start < 2; start++)
        {
            Assert.Equal(
                """{"enabled":true,"sending":false,"relay":"https://getfinly.app/apns","subscriptions":0,"laterVersion":true,"unreadKept":false}""",
                _server.Admin().Json.GetRawText());
            _server.Restart();
        }

        // The switch still saves, and shows as saved.
        Assert.Equal(
            """{"enabled":false,"sending":false,"relay":"https://getfinly.app/apns","subscriptions":0,"laterVersion":true,"unreadKept":false}""",
            (await _server.Admin(false)).Json.GetRawText());
        Assert.True((await _server.Admin(true)).Json.GetProperty("enabled").GetBoolean());

        // Uninstalled, there is no such file any more.
        _server.Plugin.OnUninstalling();
        var state = _server.Admin().Json;
        Assert.False(state.GetProperty("sending").GetBoolean());
        Assert.False(state.GetProperty("laterVersion").GetBoolean());
    }

    [Fact]
    public async Task TheStateSaysWhileAnUnreadableFileIsKept()
    {
        _server.RestartWithFile(Files.BadRow);

        // The first look at the page moves the file aside, and says so in the same answer.
        Assert.Equal(
            """{"enabled":true,"sending":true,"relay":"https://getfinly.app/apns","subscriptions":0,"laterVersion":false,"unreadKept":true}""",
            _server.Admin().Json.GetRawText());

        _server.AsSignIn("ann-phone-token");
        await _server.Put(TestServer.Handle(), TestServer.Key(), 1);
        _server.Restart();
        var state = _server.Admin().Json;
        Assert.True(state.GetProperty("unreadKept").GetBoolean());
        Assert.Equal(1, state.GetProperty("subscriptions").GetInt32());

        // The admin deletes it.
        File.Delete(_server.UnreadPath);
        Assert.False(_server.Admin().Json.GetProperty("unreadKept").GetBoolean());
        _server.Restart();
        Assert.False(_server.Admin().Json.GetProperty("unreadKept").GetBoolean());
    }

    [Theory]
    [InlineData("Sending is off. A later version of this plugin wrote the subscriptions file. Update the plugin to send again.")]
    [InlineData("Finly couldn't read its subscriptions file, so it started a new one. The old one is kept beside it, as subscriptions.json.unread. Finly apps register again by themselves.")]
    [InlineData("Sending is on.")]
    [InlineData("Sending is off.")]
    public void ThePagesScriptHasTheWords(string words)
    {
        using var stream = typeof(Plugin).Assembly.GetManifestResourceStream(typeof(Plugin).Namespace + ".Web.finly.js")!;
        using var reader = new StreamReader(stream);
        var script = reader.ReadToEnd();

        Assert.Contains("'" + words.Replace("'", "\\'", StringComparison.Ordinal) + "'", script, StringComparison.Ordinal);

        // Shown as text, never as markup.
        Assert.DoesNotContain("innerHTML", script, StringComparison.Ordinal);
        Assert.Contains("state.laterVersion", script, StringComparison.Ordinal);
        Assert.Contains("state.unreadKept", script, StringComparison.Ordinal);
    }

    [Fact]
    public void ThePageAndItsScriptAreEmbedded()
    {
        var pages = ((IHasWebPages)_server.Plugin).GetPages().ToList();
        var assembly = typeof(Plugin).Assembly;

        string Read(string name)
        {
            var page = Assert.Single(pages, p => p.Name == name);
            using var stream = assembly.GetManifestResourceStream(page.EmbeddedResourcePath);
            Assert.NotNull(stream);
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }

        Assert.Equal(2, pages.Count);
        var html = Read(Plugin.PluginName);
        var script = Read("finly.js");

        // The dashboard loads the script the page names, as configurationpage?name=<that name>.
        Assert.Contains("data-controller=\"__plugin/finly.js\"", html, StringComparison.Ordinal);
        Assert.Contains("'Finly/Admin'", script, StringComparison.Ordinal);
        Assert.Matches(new Regex(@"^export default function", RegexOptions.Multiline), script);
    }
}
