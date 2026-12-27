using System.Text.Json;
using System.Text.Json.Nodes;
using Jellyfin.Plugin.Finly.Subscriptions;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Finly.Tests;

/// <summary>The limits, when a subscription goes (PROTOCOL.md § 12.2), the file, and the daily sweep.</summary>
public sealed class SubscriptionTests : IDisposable
{
    private static readonly Guid Ann = Guid.Parse("a0000000-0000-0000-0000-000000000001");

    private readonly TestServer _server = new();

    public void Dispose() => _server.Dispose();

    [Fact]
    public async Task TwentySixthSignInOfOneUserEndsTheOneRenewedLongestAgo()
    {
        for (var i = 1; i <= SubscriptionService.PerUser; i++)
        {
            _server.Devices.SignIn(Ann, "device-" + i, i, "token-" + i);
            _server.AsSignIn("token-" + i);
            Assert.Equal(200, (await _server.Put(TestServer.Handle(), TestServer.Key(), 1)).Status);
            _server.Time.Now = _server.Time.Now.AddMinutes(1);
        }

        // Device 1 renews, so device 2 is now the one renewed longest ago.
        _server.AsSignIn("token-1");
        await _server.Put(TestServer.Handle(), TestServer.Key(), 1);

        _server.Devices.SignIn(Ann, "device-26", 26, "token-26");
        _server.AsSignIn("token-26");
        Assert.Equal(200, (await _server.Put(TestServer.Handle(), TestServer.Key(), 1)).Status);

        var stored = _server.Store.Load();
        Assert.Equal(SubscriptionService.PerUser, stored.Count);
        Assert.DoesNotContain(stored, s => s.DeviceId == "device-2");
        Assert.Contains(stored, s => s.DeviceId == "device-1");
        Assert.Contains(stored, s => s.DeviceId == "device-26");
    }

    [Fact]
    public async Task FullServerRefusesANewSubscriptionButRenewsAndReplaces()
    {
        // 10,000 live subscriptions, 400 users with 25 each, written once.
        var now = _server.Time.Now;
        var others = new List<Subscription>();
        for (var i = 0; i < SubscriptionService.PerServer; i++)
        {
            var user = new Guid((i / SubscriptionService.PerUser) + 1, 0, 0, new byte[8]);
            var deviceId = "device-" + i;
            _server.Devices.SignIn(user, deviceId, 1000 + i, "token-" + i);
            others.Add(new Subscription(user, deviceId, 1000 + i, "handle", TestServer.Key(), 1, now, now));
        }

        _server.Store.Save(others);
        _server.Restart();

        // A new sign-in of a user with fewer than 25: the server is full.
        _server.Devices.SignIn(Ann, "ann-phone", 1, "ann-token");
        _server.AsSignIn("ann-token");
        var full = await _server.Put(TestServer.Handle(), TestServer.Key(), 1);
        Assert.Equal(503, full.Status);
        Assert.Equal("full", full.Error);

        // An existing one renews.
        _server.AsSignIn("token-0");
        Assert.Equal(200, (await _server.Put(TestServer.Handle(), TestServer.Key(), 1)).Status);

        // A user at 25 replaces their own oldest.
        _server.Devices.SignIn(new Guid(1, 0, 0, new byte[8]), "device-new", 99_999, "token-new");
        _server.AsSignIn("token-new");
        Assert.Equal(200, (await _server.Put(TestServer.Handle(), TestServer.Key(), 1)).Status);

        Assert.Equal(SubscriptionService.PerServer, _server.Subscriptions.Count);
    }

    [Fact]
    public async Task FullServerMakesRoomByEndingSubscriptionsWhoseSignInIsGone()
    {
        var now = _server.Time.Now;
        var others = new List<Subscription>();
        for (var i = 0; i < SubscriptionService.PerServer; i++)
        {
            // No device rows: every one of these sign-ins has ended.
            others.Add(new Subscription(new Guid((i / SubscriptionService.PerUser) + 1, 0, 0, new byte[8]), "device-" + i, 1000 + i, "handle", TestServer.Key(), 1, now, now));
        }

        _server.Store.Save(others);
        _server.Restart();
        _server.Devices.SignIn(Ann, "ann-phone", 1, "ann-token");
        _server.AsSignIn("ann-token");

        Assert.Equal(200, (await _server.Put(TestServer.Handle(), TestServer.Key(), 1)).Status);
        Assert.Equal(1, _server.Subscriptions.Count);
    }

    [Fact]
    public async Task FullServerChecksEverySignInAtMostOnceAnHourWhenItRefuses()
    {
        var now = _server.Time.Now;
        var others = new List<Subscription>();
        for (var i = 0; i < SubscriptionService.PerServer; i++)
        {
            var user = new Guid((i / SubscriptionService.PerUser) + 1, 0, 0, new byte[8]);
            _server.Devices.SignIn(user, "device-" + i, 1000 + i, "token-" + i);
            others.Add(new Subscription(user, "device-" + i, 1000 + i, "handle", TestServer.Key(), 1, now, now));
        }

        _server.Store.Save(others);
        _server.Restart();
        _server.Devices.SignIn(Ann, "ann-phone", 1, "ann-token");
        _server.AsSignIn("ann-token");
        int RowChecks() => _server.Devices.Queries.Count(q => q.UserId.HasValue);

        // The first refusal checks every sign-in: each is still there.
        Assert.Equal("full", (await _server.Put(TestServer.Handle(), TestServer.Key(), 1)).Error);
        Assert.Equal(SubscriptionService.PerServer, RowChecks());

        // Every other sign-in ends. Within the hour, a refusal doesn't check them again.
        _server.Devices.Rows.RemoveAll(d => d.Id != 1);
        _server.Time.Now = now + SubscriptionService.FullServerPruneInterval - TimeSpan.FromSeconds(1);
        Assert.Equal("full", (await _server.Put(TestServer.Handle(), TestServer.Key(), 1)).Error);
        Assert.Equal(SubscriptionService.PerServer, RowChecks());

        // An hour after the last check, it checks again, and makes room.
        _server.Time.Now = now + SubscriptionService.FullServerPruneInterval;
        Assert.Equal(200, (await _server.Put(TestServer.Handle(), TestServer.Key(), 1)).Status);
        Assert.Equal(1, _server.Subscriptions.Count);
    }

    [Fact]
    public async Task PruneEndsASubscriptionWhoseSignInIsGoneOrWhoseRowIdChanged()
    {
        _server.Devices.SignIn(Ann, "kept", 1, "t1");
        _server.Devices.SignIn(Ann, "signed-out", 2, "t2");
        _server.Devices.SignIn(Ann, "signed-in-again", 3, "t3");
        foreach (var token in new[] { "t1", "t2", "t3" })
        {
            _server.AsSignIn(token);
            await _server.Put(TestServer.Handle(), TestServer.Key(), 1);
        }

        // A sign-out deletes the row. Signing in again on the same DeviceId makes a row with a new Id.
        _server.Devices.Rows.RemoveAll(d => d.Id is 2 or 3);
        _server.Devices.SignIn(Ann, "signed-in-again", 4, "t4");

        var live = _server.Subscriptions.Prune();

        Assert.Equal("kept", Assert.Single(live).DeviceId);
        Assert.Equal("kept", Assert.Single(_server.Store.Load()).DeviceId);
    }

    [Fact]
    public async Task PruneEndsASubscriptionSixtyDaysAfterItsLastRenewal()
    {
        _server.Devices.SignIn(Ann, "old", 1, "t1");
        _server.Devices.SignIn(Ann, "renewed", 2, "t2");
        _server.AsSignIn("t1");
        await _server.Put(TestServer.Handle(), TestServer.Key(), 1);
        _server.AsSignIn("t2");
        await _server.Put(TestServer.Handle(), TestServer.Key(), 1);

        _server.Time.Now = _server.Time.Now.AddDays(30);
        await _server.Put(TestServer.Handle(), TestServer.Key(), 1);

        _server.Time.Now = _server.Time.Now.AddDays(30).AddSeconds(-1);
        Assert.Equal(2, _server.Subscriptions.Prune().Count);

        _server.Time.Now = _server.Time.Now.AddSeconds(1);
        Assert.Equal("renewed", Assert.Single(_server.Subscriptions.Prune()).DeviceId);
    }

    [Fact]
    public void FileIsReplacedWholeAndReadableOnlyByTheServer()
    {
        var now = _server.Time.Now;
        _server.Store.Save(new[] { new Subscription(Ann, "ann-phone", 11, "handle", TestServer.Key(), 1, now, now) });

        Assert.Equal(new[] { SubscriptionStore.FileName }, Directory.GetFiles(_server.Folder).Select(Path.GetFileName));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(_server.Store.FilePath));
        }

        var loaded = Assert.Single(_server.Store.Load());
        Assert.Equal(new Subscription(Ann, "ann-phone", 11, "handle", TestServer.Key(), 1, now, now) with { PublicKey = loaded.PublicKey }, loaded);
        Assert.Equal(TestServer.Key(), loaded.PublicKey);
    }

    [Fact]
    public async Task FileFromVersion111LoadsAndIsWrittenBackAsItWas()
    {
        _server.Devices.SignIn(Ann, "ann-phone", 11, "t1");
        _server.Devices.SignIn(Ann, "ann-ipad", 12, "t2");
        _server.RestartWithFile(Files.From111);

        var loaded = _server.Store.Load();
        Assert.Equal(new[] { "ann-phone", "ann-ipad" }, loaded.Select(s => s.DeviceId));
        Assert.All(loaded, s => Assert.Null(s.SenderKey));
        _server.Store.Save(loaded);
        Assert.Equal(Files.From111, File.ReadAllText(_server.Store.FilePath));

        // One app now asks for signed pushes: only its own row gains anything.
        _server.AsSignIn("t1");
        Assert.Equal(200, (await _server.Put(TestServer.Handle(), TestServer.Key(), 1, 2)).Status);
        var rows = JsonDocument.Parse(File.ReadAllText(_server.Store.FilePath)).RootElement;
        Assert.Equal(1, rows.GetProperty("version").GetInt32());
        var before = JsonDocument.Parse(Files.From111).RootElement.GetProperty("subscriptions");
        Assert.Equal(before[1].GetRawText(), rows.GetProperty("subscriptions")[1].GetRawText());
        Assert.Equal(
            before[0].EnumerateObject().Select(p => p.Name).Append("senderPrivateKey"),
            rows.GetProperty("subscriptions")[0].EnumerateObject().Select(p => p.Name));
    }

    [Fact]
    public async Task SendersKeySurvivesARestartInAFileOnlyTheServerCanRead()
    {
        _server.Devices.SignIn(Ann, "ann-phone", 1, "t1");
        _server.AsSignIn("t1");
        await _server.Put(TestServer.Handle(), TestServer.Key(), 1, 2);
        var key = _server.Subscriptions.Find(new SignIn(Ann, "ann-phone", 1))!.SenderKey;
        Assert.NotNull(key);

        _server.Restart();

        Assert.Equal(key.PrivateKey, _server.Subscriptions.Find(new SignIn(Ann, "ann-phone", 1))!.SenderKey!.PrivateKey);
        Assert.Equal(new[] { SubscriptionStore.FileName }, Directory.GetFiles(_server.Folder).Select(Path.GetFileName));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(_server.Store.FilePath));
        }

        // It goes with its subscription.
        var text = TestServer.Base64UrlOf(key.PrivateKey);
        Assert.Contains(text, File.ReadAllText(_server.Store.FilePath), StringComparison.Ordinal);
        await _server.Delete();
        Assert.DoesNotContain(text, File.ReadAllText(_server.Store.FilePath), StringComparison.Ordinal);
    }

    /// <summary>What a version 2 row may hold for its sender's key that is no key: the field as JSON, or none.</summary>
    public static TheoryData<string> UnusableSenderKeys() => new()
    {
        string.Empty,
        "null",
        "\"\"",
        "\"not base64url!\"",
        $"\"{Convert.ToBase64String(TestServer.Key(0xfb))}\"", // the standard alphabet, padded
        $"\"{TestServer.Base64UrlOf(new byte[31])}\"",
        $"\"{TestServer.Base64UrlOf(new byte[33])}\"",
        "7",
        "{\"key\":[1]}",
    };

    [Theory]
    [MemberData(nameof(UnusableSenderKeys))]
    public async Task VersionTwoRowWithNoUsableSenderKeyEndsNoSubscriptionAndARegisterRepairsIt(string field)
    {
        _server.Devices.SignIn(Ann, "ann-phone", 11, "t1");
        _server.Devices.SignIn(Ann, "ann-ipad", 12, "t2");
        var file = JsonNode.Parse(Files.From111)!;
        var row = file["subscriptions"]![0]!.AsObject();
        row["blobVersion"] = 2;
        if (field.Length > 0)
        {
            row["senderPrivateKey"] = JsonNode.Parse(field);
        }

        _server.RestartWithFile(file.ToJsonString());

        // Both rows load, and nothing is said to be wrong with the file.
        Assert.Equal(2, _server.Subscriptions.Prune().Count);
        Assert.False(File.Exists(_server.UnreadPath));
        Assert.Empty(_server.SubscriptionsLogger.Entries);
        _server.AsSignIn("t1");
        var broken = (await _server.Info()).Json.GetProperty("subscription");
        Assert.Equal("""{"registered":true,"blobVersion":2,"expiresAt":"2027-01-30T19:01:40Z"}""", broken.GetRawText());
        Assert.Null(_server.Subscriptions.Find(new SignIn(Ann, "ann-phone", 11))!.SenderKey);
        _server.AsSignIn("t2");
        Assert.Equal(1, (await _server.Info()).Json.GetProperty("subscription").GetProperty("blobVersion").GetInt32());

        _server.AsSignIn("t1");
        var put = await _server.Put(TestServer.Handle(), TestServer.Key(), 1, 2);

        Assert.Equal(32, Opener.Bytes(put.Json.GetProperty("senderPublicKey").GetString()!).Length);
        _server.Restart();
        Assert.Equal(put.Json.GetRawText(), (await _server.Info()).Json.GetProperty("subscription").GetRawText());
    }

    [Fact]
    public void SendersKeysAreRandom()
    {
        var keys = Enumerable.Range(0, 32).Select(_ => Convert.ToHexString(SenderKey.New().PrivateKey)).ToList();

        Assert.All(keys, k => Assert.Equal(64, k.Length));
        Assert.Equal(keys.Count, keys.Distinct().Count());
    }

    [Fact]
    public void NewFileLeftByACrashIsIgnoredAndReplaced()
    {
        var now = _server.Time.Now;
        var phone = new Subscription(Ann, "ann-phone", 11, "handle", TestServer.Key(), 1, now, now);
        _server.Store.Save(new[] { phone });

        // A crash mid-save leaves half a new file, readable by everyone.
        var leftover = _server.Store.FilePath + ".new";
        File.WriteAllText(leftover, "{ half a fi");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(leftover, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        }

        Assert.Equal("ann-phone", Assert.Single(_server.Store.Load()).DeviceId);

        _server.Store.Save(new[] { phone, phone with { DeviceId = "ann-ipad", DeviceRowId = 12 } });

        Assert.Equal(new[] { SubscriptionStore.FileName }, Directory.GetFiles(_server.Folder).Select(Path.GetFileName));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(_server.Store.FilePath));
        }

        Assert.Equal(2, _server.Store.Load().Count);
    }

    [Fact]
    public void MissingFolderIsCreatedAtTheFirstSave()
    {
        var folder = Path.Combine(_server.Folder, "not-yet");
        var store = new SubscriptionStore(() => folder);

        Assert.Empty(store.Load());
        store.Save(Array.Empty<Subscription>());

        Assert.True(File.Exists(Path.Combine(folder, SubscriptionStore.FileName)));
    }

    /// <summary>Every file this version refuses, but one from a later version.</summary>
    public static TheoryData<string> UnreadableFiles() => new()
    {
        Files.BadRow,
        Files.NotJson,
        string.Empty,
        "null",
        "[]",
        """{"subscriptions":[]}""",
        """{"version":0,"subscriptions":[]}""",
        """{"version":-2,"subscriptions":[]}""",
        """{"version":"2","subscriptions":[]}""",
        """{"version":null,"subscriptions":[]}""",
        """{"version":1}""",
        """{"version":1,"subscriptions":null}""",
        """{"version":1,"subscriptions":[null]}""",
        """{"version":1,"subscriptions":[{"userId":7}]}""",

        // Cut short, a later version's file is only a damaged one.
        """{"version":2,"subscriptions":[""",
    };

    [Theory]
    [MemberData(nameof(UnreadableFiles))]
    public async Task UnreadableFileIsKeptBesideTheNewOne(string content)
    {
        _server.Devices.SignIn(Ann, "ann-phone", 1, "t1");
        _server.AsSignIn("t1");
        _server.RestartWithFile(content);

        Assert.Equal(200, (await _server.Put(TestServer.Handle(), TestServer.Key(), 1)).Status);

        Assert.Equal(content, File.ReadAllText(_server.UnreadPath));
        Assert.Equal("ann-phone", Assert.Single(_server.Store.Load()).DeviceId);
        Assert.Equal(2, _server.FolderContents().Count);

        // It is an ordinary server from then on.
        _server.Restart();
        Assert.Equal(1, _server.Subscriptions.Count);
        Assert.Equal(content, File.ReadAllText(_server.UnreadPath));
    }

    [Fact]
    public void UnreadableFileWithBytesThatAreNoTextIsKeptToo()
    {
        // Invalid UTF-8 inside a string: the damage a disk does.
        var bytes = "{\"version\":1,\"subscriptions\":[{\"deviceId\":\"\u0001\"}]}"u8.ToArray();
        bytes[Array.IndexOf(bytes, (byte)1)] = 0xFF;
        File.WriteAllBytes(_server.Store.FilePath, bytes);
        _server.Restart();

        Assert.Equal(0, _server.Subscriptions.Count);
        Assert.Equal(bytes, File.ReadAllBytes(_server.UnreadPath));
    }

    [Fact]
    public void UnreadableFileIsMovedAsideWhenItIsReadWithItsMode()
    {
        File.WriteAllText(_server.Store.FilePath, Files.BadRow);
        var mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead;
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(_server.Store.FilePath, mode);
        }

        _server.Restart();

        // Only a read, no change: the file is out of the way before anything could be written.
        Assert.Equal(0, _server.Subscriptions.Count);

        Assert.False(File.Exists(_server.Store.FilePath));
        Assert.Equal(Files.BadRow, File.ReadAllText(_server.UnreadPath));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(mode, File.GetUnixFileMode(_server.UnreadPath));
        }
    }

    [Fact]
    public void AskingWhetherAnUnreadableFileIsKeptReadsTheFileFirst()
    {
        _server.RestartWithFile(Files.BadRow);

        Assert.True(_server.Subscriptions.HasUnreadFile);
    }

    [Fact]
    public void RetiredStoreMovesNothingAside()
    {
        File.WriteAllText(_server.Store.FilePath, Files.BadRow);
        var before = _server.FolderContents();

        new SubscriptionStore(() => _server.Folder, () => true).MoveAside();

        Assert.Equal(before, _server.FolderContents());
    }

    [Fact]
    public async Task OnlyTheNewestUnreadableFileIsKept()
    {
        _server.Devices.SignIn(Ann, "ann-phone", 1, "t1");
        _server.AsSignIn("t1");
        _server.RestartWithFile(Files.BadRow);
        await _server.Put(TestServer.Handle(), TestServer.Key(), 1);

        _server.RestartWithFile(Files.NotJson);
        await _server.Put(TestServer.Handle(), TestServer.Key(), 1);

        Assert.Equal(Files.NotJson, File.ReadAllText(_server.UnreadPath));
        Assert.Equal("ann-phone", Assert.Single(_server.Store.Load()).DeviceId);
        Assert.Equal(2, _server.FolderContents().Count);
    }

    [Fact]
    public async Task NothingIsWrittenOverAnUnreadableFileThatCannotBeMoved()
    {
        _server.Devices.SignIn(Ann, "ann-phone", 1, "t1");
        _server.AsSignIn("t1");

        // A folder in the way: the rename fails.
        Directory.CreateDirectory(Path.Combine(_server.UnreadPath, "inside"));
        _server.RestartWithFile(Files.BadRow);
        var before = _server.FolderContents();

        await AssertCannotMove(() => _server.Info());
        await AssertCannotMove(() => _server.Put(TestServer.Handle(), TestServer.Key(), 1));
        await AssertCannotMove(() => _server.Delete());
        await AssertCannotMove(() => Task.Run(() => _server.Subscriptions.Prune()));
        Assert.Equal(before, _server.FolderContents());

        // The next call that can move it goes on.
        Directory.Delete(_server.UnreadPath, true);
        Assert.Equal(200, (await _server.Put(TestServer.Handle(), TestServer.Key(), 1)).Status);
        Assert.Equal(Files.BadRow, File.ReadAllText(_server.UnreadPath));
        Assert.Equal("ann-phone", Assert.Single(_server.Store.Load()).DeviceId);

        static async Task AssertCannotMove(Func<Task> call)
        {
            var e = await Record.ExceptionAsync(call);
            Assert.True(e is IOException or UnauthorizedAccessException, "expected an I/O error, got " + e);
        }
    }

    [Theory]
    [InlineData(Files.Later)]
    [InlineData("""{"version":2,"subscriptions":[]}""")]
    [InlineData("""{"subscriptions":[],"version":2.5}""")]
    [InlineData("""{"version":99999999999999999999}""")]
    public async Task FileFromALaterVersionIsNeverTouched(string content)
    {
        _server.Devices.SignIn(Ann, "ann-phone", 1, "t1");
        _server.AsSignIn("t1");
        _server.RestartWithFile(content);

        // Also what a crash and an earlier unreadable file left there.
        File.WriteAllText(_server.Store.FilePath + ".new", "{ half a fi");
        File.WriteAllText(_server.UnreadPath, Files.NotJson);
        var before = _server.FolderContents();

        for (var start = 0; start < 2; start++)
        {
            var put = await _server.Put(TestServer.Handle(), TestServer.Key(), 1);
            Assert.Equal(503, put.Status);
            Assert.Equal("disabled", put.Error);
            Assert.False((await _server.Info()).Json.GetProperty("enabled").GetBoolean());
            Assert.Equal(503, (await _server.Delete()).Status);
            Assert.Equal(200, (await _server.Admin(true)).Status);

            // Calls that reach the service some other way.
            Assert.Null(_server.Subscriptions.Register(new SignIn(Ann, "ann-phone", 1), "handle", TestServer.Key(), 1));
            _server.Subscriptions.Delete(new Subscription(Ann, "ann-phone", 1, "handle", TestServer.Key(), 1, _server.Time.Now, _server.Time.Now));

            // The daily sweep, and a user deleted: their device rows go.
            using var sweeper = new SubscriptionSweeper(() => _server.Subscriptions.Prune(), new ThrowingLogger());
            sweeper.Tick();
            _server.Devices.Rows.Clear();
            sweeper.Tick();
            _server.Time.Now = _server.Time.Now.AddDays(61);
            Assert.Empty(_server.Subscriptions.Prune());
            Assert.Equal(0, _server.Subscriptions.Count);

            Assert.Equal(before, _server.FolderContents());
            _server.Devices.SignIn(Ann, "ann-phone", 1, "t1");
            _server.Restart();
        }
    }

    [Fact]
    public async Task FileFromALaterVersionHoldsUntilTheServerRestarts()
    {
        _server.Devices.SignIn(Ann, "ann-phone", 1, "t1");
        _server.AsSignIn("t1");
        _server.RestartWithFile(Files.Later);
        Assert.Equal(503, (await _server.Put(TestServer.Handle(), TestServer.Key(), 1)).Status);

        // The file goes while the server runs: nothing changes until a restart.
        File.Delete(_server.Store.FilePath);
        Assert.Equal("disabled", (await _server.Put(TestServer.Handle(), TestServer.Key(), 1)).Error);
        Assert.False((await _server.Info()).Json.GetProperty("enabled").GetBoolean());
        Assert.Empty(_server.FolderContents());

        _server.Restart();
        Assert.Equal(200, (await _server.Put(TestServer.Handle(), TestServer.Key(), 1)).Status);
    }

    [Theory]
    [InlineData(Files.Later)]
    [InlineData(Files.BadRow)]
    [InlineData(Files.NotJson)]
    public async Task OneLineIsLoggedForAFileThatCannotBeReadWithTheKindOnly(string content)
    {
        _server.Devices.SignIn(Ann, "ann-phone", 1, "t1");
        _server.AsSignIn("t1");
        _server.RestartWithFile(content);

        await _server.Info();
        await _server.Put(TestServer.Handle(), TestServer.Key(), 1);
        _server.Subscriptions.Prune();
        _server.Admin();

        var (level, message, exception) = Assert.Single(_server.SubscriptionsLogger.Entries);
        Assert.Equal(LogLevel.Warning, level);
        Assert.Null(exception);
        Assert.DoesNotContain("secret", message, StringComparison.Ordinal);
        Assert.DoesNotContain(_server.Folder, message, StringComparison.Ordinal);
        Assert.DoesNotContain("BytePosition", message, StringComparison.Ordinal);
        Assert.Equal(content == Files.Later, message.Contains("later version", StringComparison.Ordinal));
    }

    [Fact]
    public async Task FileThatCannotBeReadForAMomentIsNeitherWipedNorForgotten()
    {
        _server.Devices.SignIn(Ann, "ann-phone", 1, "t1");
        _server.AsSignIn("t1");
        await _server.Put(TestServer.Handle(), TestServer.Key(), 1);
        _server.Restart();

        // Another process holds the file: every call fails, and nothing is written over it.
        using (new FileStream(_server.Store.FilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            await Assert.ThrowsAsync<IOException>(() => _server.Info());
            await Assert.ThrowsAsync<IOException>(() => _server.Put(TestServer.Handle(), TestServer.Key(), 1));
            Assert.Throws<IOException>(() => _server.Subscriptions.Prune());
        }

        // The next call reads it.
        Assert.True((await _server.Info()).Json.GetProperty("subscription").GetProperty("registered").GetBoolean());
        Assert.Equal("ann-phone", Assert.Single(_server.Store.Load()).DeviceId);
    }

    /// <param name="content">The file, or <c>null</c> for a good one with Ann's phone in it.</param>
    [ClosedFolderTheory]
    [InlineData(null)]
    [InlineData(Files.Later)]
    [InlineData(Files.BadRow)]
    public async Task FolderThatCannotBeSearchedForAMomentLosesNoFile(string? content)
    {
        _server.Devices.SignIn(Ann, "ann-phone", 1, "t1");
        _server.Devices.SignIn(Ann, "ann-ipad", 2, "t2");
        _server.AsSignIn("t1");
        if (content is null)
        {
            await _server.Put(TestServer.Handle(), TestServer.Key(), 1);
            _server.Restart();
        }
        else
        {
            _server.RestartWithFile(content);
        }

        var before = _server.FolderContents();

        // Whether the file is there can't be told: every call fails, and none takes it for a server with no file.
        using (new ClosedFolder(_server.Folder))
        {
            await AssertCannotRead(() => _server.Info());
            await AssertCannotRead(() => _server.Put(TestServer.Handle(), TestServer.Key(), 1));
            await AssertCannotRead(() => _server.Delete());
            await AssertCannotRead(() => Task.Run(() => _server.Subscriptions.Prune()));
            await AssertCannotRead(() => Task.Run(() => _server.Admin()));
        }

        Assert.Equal(before, _server.FolderContents());

        // The next call reads the file, and a register changes only what it may.
        _server.AsSignIn("t2");
        var put = await _server.Put(TestServer.Handle(8), TestServer.Key(), 1);
        switch (content)
        {
            case null:
                Assert.Equal(200, put.Status);
                Assert.Equal(new[] { "ann-phone", "ann-ipad" }, _server.Store.Load().Select(s => s.DeviceId));
                Assert.Single(_server.FolderContents());
                break;
            case Files.Later:
                Assert.Equal("disabled", put.Error);
                Assert.Equal(before, _server.FolderContents());
                break;
            default:
                Assert.Equal(200, put.Status);
                Assert.Equal(content, File.ReadAllText(_server.UnreadPath));
                Assert.Equal("ann-ipad", Assert.Single(_server.Store.Load()).DeviceId);
                break;
        }
    }

    private static async Task AssertCannotRead(Func<Task> call)
    {
        var e = await Record.ExceptionAsync(call);
        Assert.True(e is IOException or UnauthorizedAccessException, "expected an I/O error, got " + (e?.GetType().Name ?? "an answer"));
    }

    private async Task<bool> IsRegistered() =>
        (await _server.Info()).Json.GetProperty("subscription").GetProperty("registered").GetBoolean();

    [Fact]
    public async Task PluginsFolderThatIsAwayAtTheFirstReadLosesNoFile()
    {
        _server.Devices.SignIn(Ann, "ann-phone", 1, "t1");
        _server.Devices.SignIn(Ann, "ann-ipad", 2, "t2");
        _server.AsSignIn("t1");
        await _server.Put(TestServer.Handle(), TestServer.Key(), 1);
        _server.Restart();

        // No data folder, and no plugins folder to hold it: not a server where nobody has registered.
        var plugins = Path.GetDirectoryName(_server.Folder)!;
        using (new FolderAway(plugins))
        {
            await AssertCannotRead(() => _server.Info());
            await AssertCannotRead(() => _server.Put(TestServer.Handle(), TestServer.Key(), 1));
            await AssertCannotRead(() => _server.Delete());
            await AssertCannotRead(() => Task.Run(() => _server.Subscriptions.Prune()));
            await AssertCannotRead(() => Task.Run(() => _server.Admin()));
            Assert.False(Directory.Exists(plugins));
        }

        _server.AsSignIn("t2");
        Assert.Equal(200, (await _server.Put(TestServer.Handle(8), TestServer.Key(), 1)).Status);
        Assert.Equal(new[] { "ann-phone", "ann-ipad" }, _server.Store.Load().Select(s => s.DeviceId));
    }

    [Fact]
    public async Task SaveWhileThePluginsFolderIsAwayMakesNothingAndLosesNothing()
    {
        _server.Devices.SignIn(Ann, "ann-phone", 1, "t1");
        _server.Devices.SignIn(Ann, "ann-ipad", 2, "t2");
        _server.AsSignIn("t1");
        await _server.Put(TestServer.Handle(), TestServer.Key(), 1);
        _server.Restart();
        Assert.True(await IsRegistered());

        // The file is read, then its disk goes: the save fails, and no new file is made where the disk was.
        var plugins = Path.GetDirectoryName(_server.Folder)!;
        _server.AsSignIn("t2");
        using (new FolderAway(plugins))
        {
            await AssertCannotRead(() => _server.Put(TestServer.Handle(8), TestServer.Key(), 1));
            Assert.False(Directory.Exists(plugins));
        }

        // The app was told the register failed, and the plugin agrees with its file.
        Assert.False(await IsRegistered());
        Assert.Equal(200, (await _server.Put(TestServer.Handle(8), TestServer.Key(), 1)).Status);
        Assert.Equal(new[] { "ann-phone", "ann-ipad" }, _server.Store.Load().Select(s => s.DeviceId));
    }

    [Fact]
    public async Task SaveThatFailsLeavesThePluginWithWhatItsFileHolds()
    {
        _server.Devices.SignIn(Ann, "ann-phone", 1, "t1");
        _server.Devices.SignIn(Ann, "ann-ipad", 2, "t2");
        _server.AsSignIn("t1");
        await _server.Put(TestServer.Handle(), TestServer.Key(), 1);
        var before = _server.FolderContents();

        // A folder where each save writes its new file: every save fails.
        var blocked = Path.Combine(_server.Store.FilePath + ".new", "inside");
        Directory.CreateDirectory(blocked);

        // A register that failed isn't a subscription, and a remove that failed still is one.
        _server.AsSignIn("t2");
        await AssertCannotRead(() => _server.Put(TestServer.Handle(8), TestServer.Key(), 1));
        Assert.False(await IsRegistered());
        _server.AsSignIn("t1");
        await AssertCannotRead(() => _server.Delete());
        Assert.True(await IsRegistered());
        Assert.Equal(1, _server.Subscriptions.Count);

        Directory.Delete(Path.GetDirectoryName(blocked)!, true);
        Assert.Equal(before, _server.FolderContents());

        // The app asks again, and this time the removal is in the file.
        Assert.Equal(204, (await _server.Delete()).Status);
        Assert.Empty(_server.Store.Load());
    }

    [Fact]
    public async Task FirstRunWithNoDataFolderRegistersAndMakesOnlyThatFolder()
    {
        // A new server: Jellyfin has made its plugins folder, and the plugin's data folder isn't there yet.
        Directory.Delete(_server.Folder);
        _server.Devices.SignIn(Ann, "ann-phone", 1, "t1");
        _server.AsSignIn("t1");

        Assert.False(await IsRegistered());
        Assert.Equal(200, _server.Admin().Status);
        Assert.False(Directory.Exists(_server.Folder));

        Assert.Equal(200, (await _server.Put(TestServer.Handle(), TestServer.Key(), 1)).Status);
        Assert.Equal("ann-phone", Assert.Single(_server.Store.Load()).DeviceId);
        Assert.True(await IsRegistered());
    }

    [Fact]
    public void DataFolderWhoseOwnFolderIsGoneIsNeitherReadAsEmptyNorMade()
    {
        var store = new SubscriptionStore(() => Path.Combine(_server.Folder, "gone", "data"));

        Assert.Throws<DirectoryNotFoundException>(() => store.Load());
        Assert.Throws<DirectoryNotFoundException>(() => store.Save(Array.Empty<Subscription>()));
        Assert.Throws<DirectoryNotFoundException>(() => SubscriptionStore.DeleteIn(Path.Combine(_server.Folder, "gone", "data")));

        Assert.Empty(_server.FolderContents());
    }

    [Fact]
    public void FileThatIsNotThereIsNoSubscriptions()
    {
        // The folder with no file, as on a server where nobody has registered, and no folder at all.
        Assert.Empty(_server.Store.Load());
        Assert.Empty(new SubscriptionStore(() => Path.Combine(_server.Folder, "not-yet")).Load());
        Assert.Empty(_server.FolderContents());
    }

    [Fact]
    public async Task NothingIsWrittenAfterThePluginIsUninstalled()
    {
        _server.Devices.SignIn(Ann, "ann-phone", 1, "t1");
        _server.Devices.SignIn(Ann, "ann-ipad", 2, "t2");
        foreach (var token in new[] { "t1", "t2" })
        {
            _server.AsSignIn(token);
            Assert.Equal(200, (await _server.Put(TestServer.Handle(), TestServer.Key(), 1)).Status);
        }

        _server.Plugin.OnUninstalling();
        Assert.False(Directory.Exists(_server.Folder));

        // Jellyfin runs the plugin until the server restarts. Sending is off, and no subscription is left.
        _server.AsSignIn("t1");
        var info = await _server.Info();
        Assert.False(info.Json.GetProperty("enabled").GetBoolean());
        Assert.Equal("""{"registered":false}""", info.Json.GetProperty("subscription").GetRawText());

        var put = await _server.Put(TestServer.Handle(), TestServer.Key(), 1);
        Assert.Equal(503, put.Status);
        Assert.Equal("disabled", put.Error);

        _server.AsSignIn("t2");
        Assert.Equal(204, (await _server.Delete()).Status);

        _server.Devices.Rows.RemoveAll(d => d.Id == 2);
        Assert.Empty(_server.Subscriptions.Prune());
        using (var sweeper = new SubscriptionSweeper(() => _server.Subscriptions.Prune(), new ThrowingLogger()))
        {
            sweeper.Tick();
        }

        // A change that reaches the service or the store some other way writes nothing either.
        Assert.Null(_server.Subscriptions.Register(new SignIn(Ann, "ann-phone", 1), "handle", TestServer.Key(), 1));
        _server.Store.Save(new[] { new Subscription(Ann, "ann-phone", 1, "handle", TestServer.Key(), 1, _server.Time.Now, _server.Time.Now) });
        Assert.Empty(_server.Store.Load());

        Assert.Equal(0, _server.Subscriptions.Count);
        Assert.False(Directory.Exists(_server.Folder));
    }

    [Fact]
    public void SaveThatRacesTheUninstallLeavesNoFile()
    {
        // Not yet uninstalled when the save starts; uninstalled by the time the file is in place.
        var checks = 0;
        var store = new SubscriptionStore(() => _server.Folder, () => ++checks > 1);

        store.Save(Array.Empty<Subscription>());

        Assert.False(Directory.Exists(_server.Folder));
    }

    [Fact]
    public void UninstallDeletesTheFile()
    {
        _server.Store.Save(Array.Empty<Subscription>());

        SubscriptionStore.DeleteIn(_server.Folder);
        SubscriptionStore.DeleteIn(_server.Folder);

        Assert.False(File.Exists(_server.Store.FilePath));
        Assert.False(Directory.Exists(_server.Folder));
    }

    [Fact]
    public void UninstallTriesEveryFileAndThenSaysWhichCouldNotBeDeleted()
    {
        // Folders where two of the files should be: deleting either as a file fails.
        Directory.CreateDirectory(Path.Combine(_server.Store.FilePath, "inside"));
        Directory.CreateDirectory(Path.Combine(_server.Store.FilePath + ".new", "inside"));
        File.WriteAllText(_server.UnreadPath, Files.BadRow);

        var e = Assert.Throws<AggregateException>(() => SubscriptionStore.DeleteIn(_server.Folder));

        Assert.Equal(2, e.InnerExceptions.Count);
        Assert.False(File.Exists(_server.UnreadPath));
    }

    [Fact]
    public void UninstallThatCannotDeleteOneFileFailsAsThatDeleteDid()
    {
        Directory.CreateDirectory(Path.Combine(_server.UnreadPath, "inside"));
        _server.Store.Save(Array.Empty<Subscription>());

        var e = Record.Exception(() => SubscriptionStore.DeleteIn(_server.Folder));

        Assert.True(e is IOException or UnauthorizedAccessException, "expected an I/O error, got " + e);
        Assert.False(File.Exists(_server.Store.FilePath));
    }

    [Fact]
    public void SweepCatchesEverything()
    {
        var logger = new ThrowingLogger();
        using var sweeper = new SubscriptionSweeper(() => throw new MissingMethodException("a Jellyfin member that moved"), logger);

        sweeper.Tick();

        Assert.True(logger.Called);
    }

    [Fact]
    public async Task SweepEndsSubscriptionsWhoseSignInIsGone()
    {
        _server.Devices.SignIn(Ann, "ann-phone", 1, "t1");
        _server.AsSignIn("t1");
        await _server.Put(TestServer.Handle(), TestServer.Key(), 1);
        _server.Devices.Rows.Clear();

        using var sweeper = new SubscriptionSweeper(() => _server.Subscriptions.Prune(), new ThrowingLogger());
        sweeper.Tick();

        Assert.Empty(_server.Store.Load());
    }

    private sealed class ThrowingLogger : ILogger
    {
        public bool Called { get; private set; }

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            Called = true;
            throw new InvalidOperationException("the logger failed too");
        }
    }
}
