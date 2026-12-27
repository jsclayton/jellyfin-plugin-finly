using System.Reflection;
using System.Text.Json;
using Jellyfin.Plugin.Finly.Api;
using MediaBrowser.Controller.Net;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;

namespace Jellyfin.Plugin.Finly.Tests;

/// <summary>The plugin's routes (PROTOCOL.md § 11): info, register and remove.</summary>
public sealed class RouteTests : IDisposable
{
    private static readonly Guid Ann = Guid.Parse("a0000000-0000-0000-0000-000000000001");
    private static readonly Guid Bob = Guid.Parse("b0000000-0000-0000-0000-000000000002");

    private readonly TestServer _server = new();

    public RouteTests()
    {
        _server.Devices.SignIn(Ann, "ann-phone", 11, "ann-phone-token");
        _server.Devices.SignIn(Ann, "ann-ipad", 12, "ann-ipad-token");
        _server.Devices.SignIn(Bob, "bob-phone", 21, "bob-phone-token");
    }

    public void Dispose() => _server.Dispose();

    [Fact]
    public void RoutesAreTheProtocolsAndNeedASignIn()
    {
        var controller = typeof(FinlyController);
        Assert.Equal("Finly", controller.GetCustomAttribute<RouteAttribute>()!.Template);
        Assert.NotNull(controller.GetCustomAttribute<AuthorizeAttribute>());

        (string Method, string Template) RouteOf(string action)
        {
            var http = controller.GetMethod(action)!.GetCustomAttribute<HttpMethodAttribute>()!;
            return (http.HttpMethods.Single(), http.Template!);
        }

        Assert.Equal(("GET", "Info"), RouteOf(nameof(FinlyController.GetInfo)));
        Assert.Equal(("PUT", "v1/Subscription"), RouteOf(nameof(FinlyController.PutSubscription)));
        Assert.Equal(("DELETE", "v1/Subscription"), RouteOf(nameof(FinlyController.DeleteSubscription)));
    }

    [Fact]
    public async Task InfoSaysWhatThePluginSpeaksAndThatThisSignInHasNoSubscription()
    {
        _server.AsSignIn("ann-phone-token");

        var info = await _server.Info();

        Assert.Equal(200, info.Status);
        var version = typeof(Plugin).Assembly.GetName().Version!.ToString(3);
        Assert.Equal(version, info.Json.GetProperty("version").GetString());
        Assert.Equal("[1]", info.Json.GetProperty("protocols").GetRawText());
        Assert.True(info.Json.GetProperty("enabled").GetBoolean());
        Assert.Equal("https://getfinly.app/apns", info.Json.GetProperty("relay").GetString());
        Assert.Equal("[1,2]", info.Json.GetProperty("blobVersions").GetRawText());
        Assert.Equal("""{"registered":false}""", info.Json.GetProperty("subscription").GetRawText());
    }

    [Fact]
    public async Task InfoSaysWhenSendingIsOff()
    {
        _server.AsSignIn("ann-phone-token");
        _server.Configuration.Enabled = false;

        var info = await _server.Info();

        Assert.False(info.Json.GetProperty("enabled").GetBoolean());
        Assert.Equal("https://getfinly.app/apns", info.Json.GetProperty("relay").GetString());
    }

    [Fact]
    public async Task InfoGivesTheRelayInNormalForm()
    {
        using var server = new TestServer("HTTPS://Relay.Example.com:443/apns/");
        server.Devices.SignIn(Ann, "ann-phone", 11, "ann-phone-token");
        server.AsSignIn("ann-phone-token");

        var info = await server.Info();

        Assert.Equal("https://relay.example.com/apns", info.Json.GetProperty("relay").GetString());
    }

    [Fact]
    public async Task RegisterCreatesTheSubscriptionAndInfoReportsIt()
    {
        _server.AsSignIn("ann-phone-token");

        var put = await _server.Put(TestServer.Handle(), TestServer.Key(), 1);

        Assert.Equal(200, put.Status);
        Assert.Equal("""{"registered":true,"blobVersion":1,"expiresAt":"2027-01-30T19:01:40Z"}""", put.Json.GetRawText());

        var info = await _server.Info();
        Assert.Equal(put.Json.GetRawText(), info.Json.GetProperty("subscription").GetRawText());

        var stored = Assert.Single(_server.Store.Load());
        Assert.Equal(Ann, stored.UserId);
        Assert.Equal("ann-phone", stored.DeviceId);
        Assert.Equal(11, stored.DeviceRowId);
        Assert.Equal(TestServer.Base64UrlOf(TestServer.Handle()), stored.Handle);
        Assert.Equal(TestServer.Key(), stored.PublicKey);
        Assert.Equal(1, stored.BlobVersion);
        Assert.Equal(_server.Time.Now, stored.Created);
        Assert.Equal(_server.Time.Now, stored.Renewed);
    }

    [Fact]
    public async Task RegisterAgainRenewsKeepingTheCreationDate()
    {
        _server.AsSignIn("ann-phone-token");
        var created = _server.Time.Now;
        await _server.Put(TestServer.Handle(1), TestServer.Key(1), 1);

        _server.Time.Now = created.AddDays(20);
        var put = await _server.Put(TestServer.Handle(2), TestServer.Key(2), 1);

        Assert.Equal(200, put.Status);
        Assert.Equal("2027-02-19T19:01:40Z", put.Json.GetProperty("expiresAt").GetString());
        var stored = Assert.Single(_server.Store.Load());
        Assert.Equal(TestServer.Base64UrlOf(TestServer.Handle(2)), stored.Handle);
        Assert.Equal(TestServer.Key(2), stored.PublicKey);
        Assert.Equal(created, stored.Created);
        Assert.Equal(created.AddDays(20), stored.Renewed);
    }

    [Fact]
    public async Task RegisterSurvivesARestart()
    {
        _server.AsSignIn("ann-phone-token");
        await _server.Put(TestServer.Handle(), TestServer.Key(), 1);

        _server.Restart();

        Assert.True((await _server.Info()).Json.GetProperty("subscription").GetProperty("registered").GetBoolean());
    }

    [Fact]
    public async Task RegisterFromANewSignInOnTheSamePhoneReplacesTheOldOneAsNew()
    {
        _server.AsSignIn("ann-phone-token");
        await _server.Put(TestServer.Handle(1), TestServer.Key(1), 1);

        // Ann signs in again on the same phone: Jellyfin makes a new row, with a new Id, for the same DeviceId.
        _server.Devices.Rows.RemoveAll(d => d.Id == 11);
        _server.Devices.SignIn(Ann, "ann-phone", 13, "ann-phone-token-2");
        _server.Time.Now = _server.Time.Now.AddDays(3);
        _server.AsSignIn("ann-phone-token-2");

        var info = await _server.Info();
        Assert.Equal("""{"registered":false}""", info.Json.GetProperty("subscription").GetRawText());

        await _server.Put(TestServer.Handle(2), TestServer.Key(2), 1);

        var stored = Assert.Single(_server.Store.Load());
        Assert.Equal(13, stored.DeviceRowId);
        Assert.Equal(_server.Time.Now, stored.Created);
        Assert.Equal(TestServer.Key(2), stored.PublicKey);
    }

    [Fact]
    public async Task RemoveDeletesTheSubscription()
    {
        _server.AsSignIn("ann-phone-token");
        await _server.Put(TestServer.Handle(), TestServer.Key(), 1);

        var delete = await _server.Delete();

        Assert.Equal(204, delete.Status);
        Assert.Empty(_server.Store.Load());
        Assert.Equal("""{"registered":false}""", (await _server.Info()).Json.GetProperty("subscription").GetRawText());
    }

    [Fact]
    public async Task RemoveWithNoSubscriptionAnswers204()
    {
        _server.AsSignIn("ann-phone-token");

        Assert.Equal(204, (await _server.Delete()).Status);
    }

    [Fact]
    public async Task ApiKeyIsRefusedOnEveryRoute()
    {
        _server.Authorization.Info = new AuthorizationInfo { Token = "an-api-key", IsApiKey = true, IsAuthenticated = true };

        foreach (var answer in new[] { await _server.Info(), await _server.Put(TestServer.Handle(), TestServer.Key(), 1), await _server.Delete() })
        {
            Assert.Equal(403, answer.Status);
            Assert.Equal("not_a_sign_in", answer.Error);
        }

        Assert.Empty(_server.Store.Load());
    }

    [Fact]
    public async Task TokenWithNoSignInIsRefused()
    {
        _server.AsSignIn("a-token-whose-sign-in-ended");

        Assert.Equal(401, (await _server.Info()).Status);
        Assert.Equal(401, (await _server.Put(TestServer.Handle(), TestServer.Key(), 1)).Status);
        Assert.Equal(401, (await _server.Delete()).Status);
        Assert.Empty(_server.Store.Load());
    }

    [Fact]
    public async Task RequestWithNoTokenIsRefusedWithoutMatchingEverySignIn()
    {
        _server.Authorization.Info = new AuthorizationInfo { DeviceId = "ann-phone" };

        Assert.Equal(401, (await _server.Put(TestServer.Handle(), TestServer.Key(), 1)).Status);
        Assert.Empty(_server.Store.Load());
    }

    [Fact]
    public async Task SignInIsFoundByTheTokenNeverByTheHeadersDeviceId()
    {
        // Ann's iPad names her phone's DeviceId in its header. Jellyfin passes that on unchecked.
        _server.AsSignIn("ann-ipad-token", headerDeviceId: "ann-phone");

        await _server.Put(TestServer.Handle(), TestServer.Key(), 1);

        var stored = Assert.Single(_server.Store.Load());
        Assert.Equal("ann-ipad", stored.DeviceId);
        Assert.Equal(12, stored.DeviceRowId);
        Assert.All(_server.Devices.Queries.Where(q => q.AccessToken is not null), q => Assert.Null(q.DeviceId));
    }

    [Fact]
    public async Task RequestNamingAnotherSignInCanNeitherSeeNorRemoveIt()
    {
        _server.AsSignIn("bob-phone-token");
        await _server.Put(TestServer.Handle(), TestServer.Key(), 1);

        // Ann names Bob's DeviceId in the header, and Bob's user and device in the body.
        _server.AsSignIn("ann-phone-token", headerDeviceId: "bob-phone");
        Assert.Equal("""{"registered":false}""", (await _server.Info()).Json.GetProperty("subscription").GetRawText());
        Assert.Equal(204, (await _server.Delete()).Status);
        var body = JsonSerializer.Serialize(new
        {
            handle = TestServer.Base64UrlOf(TestServer.Handle(3)),
            publicKey = TestServer.Base64UrlOf(TestServer.Key(3)),
            blobVersions = new[] { 1 },
            userId = Bob,
            deviceId = "bob-phone",
        });
        Assert.Equal(200, (await _server.Put(body)).Status);

        var stored = _server.Store.Load();
        Assert.Equal(2, stored.Count);
        var bobs = Assert.Single(stored, s => s.UserId == Bob);
        Assert.Equal(TestServer.Key(), bobs.PublicKey);
        var anns = Assert.Single(stored, s => s.UserId == Ann);
        Assert.Equal("ann-phone", anns.DeviceId);
    }

    [Fact]
    public async Task RegisterIsRefusedWhenSendingIsOff()
    {
        _server.AsSignIn("ann-phone-token");
        _server.Configuration.Enabled = false;

        var put = await _server.Put(TestServer.Handle(), TestServer.Key(), 1);

        Assert.Equal(503, put.Status);
        Assert.Equal("disabled", put.Error);
        Assert.Empty(_server.Store.Load());
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("")]
    [InlineData("[]")]
    [InlineData("""{"publicKey":"CQkJCQkJCQkJCQkJCQkJCQkJCQkJCQkJCQkJCQkJCQk","blobVersions":[1]}""")]
    [InlineData("""{"handle":"BwcHBwcHBwcHBwcHBwcHBwcHBwcHBwcHBwcHBwcHBwc","blobVersions":[1]}""")]
    [InlineData("""{"handle":"BwcHBwcHBwcHBwcHBwcHBwcHBwcHBwcHBwcHBwcHBwc","publicKey":"CQkJCQkJCQkJCQkJCQkJCQkJCQkJCQkJCQkJCQkJCQk"}""")]
    [InlineData("""{"handle":7,"publicKey":"CQkJCQkJCQkJCQkJCQkJCQkJCQkJCQkJCQkJCQkJCQk","blobVersions":[1]}""")]
    [InlineData("""{"handle":"BwcHBwcHBwcHBwcHBwcHBwcHBwcHBwcHBwcHBwcHBwc","publicKey":null,"blobVersions":[1]}""")]
    [InlineData("""{"handle":"BwcHBwcHBwcHBwcHBwcHBwcHBwcHBwcHBwcHBwcHBwc","publicKey":"CQkJCQkJCQkJCQkJCQkJCQkJCQkJCQkJCQkJCQkJCQk","blobVersions":1}""")]
    [InlineData("""{"handle":"BwcHBwcHBwcHBwcHBwcHBwcHBwcHBwcHBwcHBwcHBwc","publicKey":"CQkJCQkJCQkJCQkJCQkJCQkJCQkJCQkJCQkJCQkJCQk","blobVersions":["1"]}""")]
    [InlineData("""{"handle":"BwcHBwcHBwcHBwcHBwcHBwcHBwcHBwcHBwcHBwcHBwc","publicKey":"CQkJCQkJCQkJCQkJCQkJCQkJCQkJCQkJCQkJCQkJCQk","blobVersions":[1.5]}""")]
    public async Task RegisterRefusesABodyThatIsNotTheRequest(string body)
    {
        _server.AsSignIn("ann-phone-token");

        var put = await _server.Put(body);

        Assert.Equal(400, put.Status);
        Assert.Equal("bad_request", put.Error);
        Assert.Empty(_server.Store.Load());
    }

    [Fact]
    public async Task RegisterRefusesABodyOver4KB()
    {
        _server.AsSignIn("ann-phone-token");
        var body = JsonSerializer.Serialize(new
        {
            handle = TestServer.Base64UrlOf(TestServer.Handle()),
            publicKey = TestServer.Base64UrlOf(TestServer.Key()),
            blobVersions = new[] { 1 },
            padding = new string('x', 4096),
        });

        var put = await _server.Put(body);

        Assert.Equal(400, put.Status);
        Assert.Equal("bad_request", put.Error);
    }

    public static TheoryData<string> BadHandles() => new()
    {
        TestServer.Base64UrlOf(new byte[29]),
        TestServer.Base64UrlOf(new byte[1025]),
        Convert.ToBase64String(TestServer.Handle(0xfb)), // the standard alphabet, padded
        TestServer.Base64UrlOf(TestServer.Handle()) + "=",
        "not base64url!",
        string.Empty,
    };

    [Theory]
    [MemberData(nameof(BadHandles))]
    public async Task RegisterRefusesABadHandle(string handle)
    {
        _server.AsSignIn("ann-phone-token");

        var put = await _server.Put(JsonSerializer.Serialize(new { handle, publicKey = TestServer.Base64UrlOf(TestServer.Key()), blobVersions = new[] { 1 } }));

        Assert.Equal(400, put.Status);
        Assert.Equal("bad_handle", put.Error);
    }

    [Theory]
    [InlineData(30)]
    [InlineData(1024)]
    public async Task RegisterTakesAHandleOf30To1024Bytes(int length)
    {
        _server.AsSignIn("ann-phone-token");

        var put = await _server.Put(Enumerable.Repeat((byte)7, length).ToArray(), TestServer.Key(), 1);

        Assert.Equal(200, put.Status);
    }

    public static TheoryData<string> BadKeys() => new()
    {
        TestServer.Base64UrlOf(new byte[31]),
        TestServer.Base64UrlOf(new byte[33]),
        TestServer.Base64UrlOf(new byte[32]), // all zeros: a low-order point
        TestServer.Base64UrlOf(Convert.FromHexString("e0eb7a7c3b41b8ae1656e3faf19fc46ada098deb9c32b1fd866205165f49b800")),
        Convert.ToBase64String(TestServer.Key(0xfb)),
        "not base64url!",
    };

    [Theory]
    [MemberData(nameof(BadKeys))]
    public async Task RegisterRefusesABadPublicKey(string publicKey)
    {
        _server.AsSignIn("ann-phone-token");

        var put = await _server.Put(JsonSerializer.Serialize(new { handle = TestServer.Base64UrlOf(TestServer.Handle()), publicKey, blobVersions = new[] { 1 } }));

        Assert.Equal(400, put.Status);
        Assert.Equal("bad_public_key", put.Error);
    }

    [Theory]
    [InlineData]
    [InlineData(3)]
    [InlineData(0, 3, 4)]
    public async Task RegisterWithNoBlobVersionInCommonIsRefused(params int[] blobVersions)
    {
        _server.AsSignIn("ann-phone-token");

        var put = await _server.Put(TestServer.Handle(), TestServer.Key(), blobVersions);

        Assert.Equal(409, put.Status);
        Assert.Equal("no_common_blob_version", put.Error);
        Assert.Equal("[1,2]", put.Json.GetProperty("blobVersions").GetRawText());
        Assert.Empty(_server.Store.Load());
    }

    [Fact]
    public async Task RegisterPicksTheHighestBlobVersionBothSidesSpeak()
    {
        _server.AsSignIn("ann-phone-token");

        var put = await _server.Put(TestServer.Handle(), TestServer.Key(), 3, 1, 2);

        Assert.Equal(2, put.Json.GetProperty("blobVersion").GetInt32());
    }

    [Fact]
    public async Task RegisterForSignedPushesAnswersWithTheSendersPublicKeyAndInfoRepeatsIt()
    {
        _server.AsSignIn("ann-phone-token");

        var put = await _server.Put(TestServer.Handle(), TestServer.Key(), 1, 2);

        Assert.Equal(200, put.Status);
        var sender = Sender(put.Json);
        Assert.Equal(
            $$"""{"registered":true,"blobVersion":2,"expiresAt":"2027-01-30T19:01:40Z","senderPublicKey":"{{sender}}"}""",
            put.Json.GetRawText());
        Assert.Equal(32, Opener.Bytes(sender!).Length);
        var stored = Assert.Single(_server.Store.Load());
        Assert.Equal(2, stored.BlobVersion);
        Assert.Equal(sender, TestServer.Base64UrlOf(Opener.PublicOf(stored.SenderKey!.PrivateKey)));

        Assert.Equal(put.Json.GetRawText(), (await _server.Info()).Json.GetProperty("subscription").GetRawText());
        _server.Restart();
        Assert.Equal(put.Json.GetRawText(), (await _server.Info()).Json.GetProperty("subscription").GetRawText());
    }

    [Fact]
    public async Task AppThatOffersOnlyVersionOneGetsTodaysAnswersAndNoSenderKey()
    {
        _server.AsSignIn("ann-phone-token");

        // The body the app sends today, as it is.
        var put = await _server.Put("""{"handle":"BwcHBwcHBwcHBwcHBwcHBwcHBwcHBwcHBwcHBwcHBwc","publicKey":"CQkJCQkJCQkJCQkJCQkJCQkJCQkJCQkJCQkJCQkJCQk","blobVersions":[1]}""");

        Assert.Equal(200, put.Status);
        Assert.Equal("""{"registered":true,"blobVersion":1,"expiresAt":"2027-01-30T19:01:40Z"}""", put.Json.GetRawText());
        var version = typeof(Plugin).Assembly.GetName().Version!.ToString(3);
        Assert.Equal(
            $$$"""{"version":"{{{version}}}","protocols":[1],"enabled":true,"relay":"https://getfinly.app/apns","blobVersions":[1,2],"subscription":{"registered":true,"blobVersion":1,"expiresAt":"2027-01-30T19:01:40Z"}}""",
            (await _server.Info()).Json.GetRawText());
        Assert.Null(Assert.Single(_server.Store.Load()).SenderKey);
        Assert.DoesNotContain("sender", File.ReadAllText(_server.Store.FilePath), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SameSignInKeepsItsSendersKeyThroughARenewalWhateverHandleAndKeyItBrings()
    {
        _server.AsSignIn("ann-phone-token");
        var first = Sender((await _server.Put(TestServer.Handle(1), TestServer.Key(1), 1, 2)).Json);
        Assert.NotNull(first);

        Assert.Equal(first, Sender((await _server.Put(TestServer.Handle(1), TestServer.Key(1), 1, 2)).Json));
        _server.Restart();
        _server.Time.Now = _server.Time.Now.AddDays(20);
        Assert.Equal(first, Sender((await _server.Put(TestServer.Handle(2), TestServer.Key(2), 2)).Json));

        // Another sign-in has a key of its own.
        _server.AsSignIn("ann-ipad-token");
        var iPad = Sender((await _server.Put(TestServer.Handle(1), TestServer.Key(1), 1, 2)).Json);
        Assert.NotNull(iPad);
        Assert.NotEqual(first, iPad);
    }

    [Fact]
    public async Task NewSignInOnTheSamePhoneGetsANewSendersKey()
    {
        _server.AsSignIn("ann-phone-token");
        var first = Sender((await _server.Put(TestServer.Handle(), TestServer.Key(), 1, 2)).Json);
        _server.Devices.SignIn(Ann, "ann-phone", 13, "ann-phone-token-2");
        _server.AsSignIn("ann-phone-token-2");

        var second = Sender((await _server.Put(TestServer.Handle(), TestServer.Key(), 1, 2)).Json);

        Assert.NotNull(second);
        Assert.NotEqual(first, second);
        Assert.Single(_server.Store.Load());
    }

    [Fact]
    public async Task GoingBackToVersionOneDropsTheSendersKeyAndTheNextIsANewOne()
    {
        _server.AsSignIn("ann-phone-token");
        var first = Sender((await _server.Put(TestServer.Handle(), TestServer.Key(), 1, 2)).Json);

        var one = await _server.Put(TestServer.Handle(), TestServer.Key(), 1);

        Assert.Equal("""{"registered":true,"blobVersion":1,"expiresAt":"2027-01-30T19:01:40Z"}""", one.Json.GetRawText());
        Assert.DoesNotContain("sender", File.ReadAllText(_server.Store.FilePath), StringComparison.OrdinalIgnoreCase);

        var second = Sender((await _server.Put(TestServer.Handle(), TestServer.Key(), 1, 2)).Json);
        Assert.NotNull(second);
        Assert.NotEqual(first, second);
    }

    [Fact]
    public async Task ServerThatCannotSealTheSignedVersionNeverOffersIt()
    {
        // The subscription agreed version 2 while the server could.
        _server.AsSignIn("ann-phone-token");
        Assert.NotNull(Sender((await _server.Put(TestServer.Handle(), TestServer.Key(), 1, 2)).Json));
        _server.Seals = new Sending.SealCheck(() => { }, () => throw new InvalidOperationException(), Microsoft.Extensions.Logging.Abstractions.NullLogger<Sending.SealCheck>.Instance);

        // info shows no sender key, so the app registers again, and gets version 1.
        var info = await _server.Info();
        Assert.Equal("[1]", info.Json.GetProperty("blobVersions").GetRawText());
        Assert.Equal("""{"registered":true,"blobVersion":2,"expiresAt":"2027-01-30T19:01:40Z"}""", info.Json.GetProperty("subscription").GetRawText());
        Assert.Equal("[1]", (await _server.Put(TestServer.Handle(), TestServer.Key(), 2)).Json.GetProperty("blobVersions").GetRawText());

        var put = await _server.Put(TestServer.Handle(), TestServer.Key(), 1, 2);

        Assert.Equal("""{"registered":true,"blobVersion":1,"expiresAt":"2027-01-30T19:01:40Z"}""", put.Json.GetRawText());
    }

    [Fact]
    public async Task SendersPrivateKeyIsInNoAnswerNoLogLineAndNoText()
    {
        _server.AsSignIn("ann-phone-token");
        var answers = new List<Answer>
        {
            await _server.Put(TestServer.Handle(), TestServer.Key(), 1, 2),
            await _server.Put(TestServer.Handle(), TestServer.Key(), 1, 2),
            await _server.Info(),
            _server.Admin(),
            await _server.Admin(true),
        };
        var stored = _server.Subscriptions.Find(new Subscriptions.SignIn(Ann, "ann-phone", 11))!;
        var key = stored.SenderKey!.PrivateKey;

        // Then every way the plugin logs about subscriptions: some pruned, and a file it can't read.
        _server.Devices.Rows.RemoveAll(d => d.Id == 11);
        _server.Subscriptions.Prune();
        _server.RestartWithFile("{ not json: " + TestServer.Base64UrlOf(key));
        answers.Add(_server.Admin());
        Assert.Equal(2, _server.SubscriptionsLogger.Entries.Count);

        var texts = answers.Select(a => a.Json.GetRawText())
            .Concat(_server.SubscriptionsLogger.Entries.Select(e => e.Message + e.Exception))
            .Append(stored.ToString())
            .Append(stored.SenderKey.ToString())
            .Append(JsonSerializer.Serialize(stored))
            .ToList();
        foreach (var form in new[] { TestServer.Base64UrlOf(key), Convert.ToBase64String(key), Convert.ToHexString(key), string.Join(',', key), string.Join(", ", key) })
        {
            Assert.All(texts, text => Assert.DoesNotContain(form, text, StringComparison.OrdinalIgnoreCase));
        }
    }

    [Fact]
    public async Task InfoSaysNotRegisteredOnceASubscriptionIsPastItsSixtyDays()
    {
        _server.AsSignIn("ann-phone-token");
        await _server.Put(TestServer.Handle(), TestServer.Key(), 1);

        _server.Time.Now = _server.Time.Now.AddDays(60);

        Assert.Equal("""{"registered":false}""", (await _server.Info()).Json.GetProperty("subscription").GetRawText());
    }

    [Fact]
    public async Task WithAFileFromALaterVersionEachRouteAnswersAsWhenSendingIsOff()
    {
        _server.AsSignIn("ann-phone-token");
        _server.RestartWithFile(Files.Later);

        // The first call, whichever it is, finds the file: here a register.
        var put = await _server.Put(TestServer.Handle(), TestServer.Key(), 1);
        Assert.Equal(503, put.Status);
        Assert.Equal("""{"error":"disabled"}""", put.Json.GetRawText());
        Assert.Equal(Files.Later, File.ReadAllText(_server.Store.FilePath));

        var info = await _server.Info();
        Assert.Equal(200, info.Status);
        Assert.False(info.Json.GetProperty("enabled").GetBoolean());
        Assert.Equal("""{"registered":false}""", info.Json.GetProperty("subscription").GetRawText());

        var remove = await _server.Delete();
        Assert.Equal(503, remove.Status);
        Assert.Equal("""{"error":"disabled"}""", remove.Json.GetRawText());

        // The same as the first call after a start, whatever the switch says.
        _server.Restart();
        Assert.Equal(503, (await _server.Delete()).Status);
        _server.Configuration.Enabled = false;
        _server.Restart();
        Assert.Equal(503, (await _server.Delete()).Status);
        _server.Restart();
        Assert.False((await _server.Info()).Json.GetProperty("enabled").GetBoolean());
    }

    [Fact]
    public async Task RemoveStillWorksWhileTheSwitchIsOff()
    {
        _server.AsSignIn("ann-phone-token");
        await _server.Put(TestServer.Handle(), TestServer.Key(), 1);
        _server.Configuration.Enabled = false;

        Assert.Equal(204, (await _server.Delete()).Status);

        Assert.Empty(_server.Store.Load());
    }

    /// <summary>The sender's public key in a subscription's answer, or <c>null</c> when it has none.</summary>
    private static string? Sender(JsonElement subscription) =>
        subscription.TryGetProperty("senderPublicKey", out var key) ? key.GetString() : null;
}
