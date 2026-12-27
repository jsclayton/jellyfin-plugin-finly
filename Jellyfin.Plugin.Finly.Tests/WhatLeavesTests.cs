using System.Text.Json;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.Finly.Sending;
using MediaBrowser.Controller.Entities;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jellyfin.Plugin.Finly.Tests;

/// <summary>
/// What leaves the server (PROTOCOL.md § 16.2): new content goes all the way from the library to the wire, and every
/// request the plugin makes is captured. Only handles and sealed blobs leave, and only to the relay.
/// </summary>
[Collection(JellyfinStatics.Name)]
public sealed class WhatLeavesTests : IDisposable
{
    private const string RelayAddress = "https://relay.example/apns";

    private readonly NewsServer _server;
    private FakeRelay _relay = null!;
    private RelaySender? _sender;

    public WhatLeavesTests()
    {
        _server = new NewsServer(
            (settings, time) => _sender = new RelaySender(settings, time, NullLogger<RelaySender>.Instance, _relay = new FakeRelay(time)),
            RelayAddress);
        _server.Holding = () => _relay.Holding;
    }

    public void Dispose()
    {
        _server.Dispose();
        _sender?.Dispose();
    }

    [Fact]
    public async Task OnlyHandlesAndSealedBlobsLeaveTheServer()
    {
        var ann = _server.Person("Annabel Private");
        var bob = _server.Child("Bobby Private");
        var annPhone = KeyPair.New();
        var annPad = KeyPair.New();
        var bobPhone = KeyPair.New();
        var subscriptions = new[]
        {
            _server.Subscribe(ann, "ann-phone-device-id", annPhone.Public, TestServer.Base64UrlOf(TestServer.Handle(1))),
            _server.Subscribe(ann, "ann-pad-device-id", annPad.Public, TestServer.Base64UrlOf(TestServer.Handle(2))),
            _server.Subscribe(bob, "bob-phone-device-id", bobPhone.Public, TestServer.Base64UrlOf(TestServer.Handle(3))),
        };
        var keys = new Dictionary<string, (KeyPair Key, User User)>
        {
            [subscriptions[0].Handle] = (annPhone, ann),
            [subscriptions[1].Handle] = (annPad, ann),
            [subscriptions[2].Handle] = (bobPhone, bob),
        };

        var movie = _server.Movie(_server.Movies, "R", "The Secret Movie Title");
        var series = _server.Series(_server.Kids, "G", "A Private Show Name");
        var season = _server.Season(series);
        var episode = _server.Episode(season);
        var firstAdded = _server.Time.Now;
        _server.Add(movie, series, season, episode);
        _server.Advance(Burst.QuietWait);
        var sealedAt = _server.Time.Now;

        await _server.Run(_server.Tick());

        var request = Assert.Single(_relay.Requests);

        // To the relay's push route, and nowhere else.
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal(new Uri(RelayAddress + "/v1/push"), request.Uri);
        Assert.All(request.Headers, h => Assert.Contains(h, new[] { "Content-Length", "Content-Type", "User-Agent" }));

        // The body is pairs of handle and blob, and nothing else.
        var root = JsonDocument.Parse(request.Body).RootElement;
        Assert.Equal(new[] { "pairs" }, root.EnumerateObject().Select(p => p.Name));
        var pairs = root.GetProperty("pairs").EnumerateArray().ToList();
        Assert.All(pairs, p => Assert.Equal(new[] { "handle", "blob" }, p.EnumerateObject().Select(f => f.Name)));
        Assert.Equal(subscriptions.Select(s => s.Handle), request.Pairs.Select(p => p.Handle));

        // Nothing about the server, its people or its library is in the clear: not in the address, the headers or the body.
        var wire = request.Uri + "\n" + request.UserAgent + "\n" + request.ContentType + "\n" + request.Body;
        foreach (var secret in Secrets(new BaseItem[] { movie, series, season, episode, _server.Movies, _server.Kids }, new[] { ann, bob }, subscriptions.Select(s => s.DeviceId)))
        {
            Assert.DoesNotContain(secret, wire, StringComparison.OrdinalIgnoreCase);
        }

        // Nor in the bytes the handles and blobs carry, whatever their alignment in the base64url.
        var carried = request.Pairs.SelectMany(p => new[] { Opener.Bytes(p.Handle), Opener.Bytes(p.Blob) }).ToList();
        var rawSecrets = new[] { movie.Id, series.Id, season.Id, episode.Id, ann.Id, bob.Id }
            .SelectMany(id => new[] { id.ToByteArray(bigEndian: true), id.ToByteArray() })
            .Concat(new[] { movie.Name, series.Name, ann.Username, bob.Username }.Select(System.Text.Encoding.UTF8.GetBytes));
        foreach (var secret in rawSecrets)
        {
            Assert.All(carried, bytes => Assert.Equal(-1, bytes.AsSpan().IndexOf(secret)));
        }

        // Each blob is sealed: it opens only with its own subscription's key, to the titles its person may see.
        foreach (var (handle, text) in request.Pairs)
        {
            var blob = Opener.Bytes(text);
            Assert.Equal(Blob.Size, blob.Length);
            var (key, user) = keys[handle];
            foreach (var other in keys.Values.Where(k => k.Key != key))
            {
                Assert.ThrowsAny<Exception>(() => Opener.Open(blob, other.Key.Private));
            }

            var message = Opener.Open(blob, key.Private);
            var expected = user == ann
                ? new[] { new Title(TitleKind.Movie, movie.Id), new Title(TitleKind.Series, series.Id) }
                : new[] { new Title(TitleKind.Series, series.Id) };
            Assert.Equal(new PushMessage(expected, false, firstAdded).Encode(sealedAt), message);
        }
    }

    [Fact]
    public async Task SignedPushCarriesNothingOfTheSendersKey()
    {
        var ann = _server.Person("ann");
        var phone = KeyPair.New();
        var subscription = _server.Subscribe(ann, "ann-phone", phone.Public, TestServer.Base64UrlOf(TestServer.Handle()), Blob.Version2);
        var movie = _server.Movie(_server.Movies, "PG");
        var firstAdded = _server.Time.Now;

        _server.Add(movie);
        _server.Advance(Burst.QuietWait);
        var sealedAt = _server.Time.Now;
        await _server.Run(_server.Tick());

        // The same request as any other push: one handle and one blob of the same size.
        var request = Assert.Single(_relay.Requests);
        var pair = Assert.Single(JsonDocument.Parse(request.Body).RootElement.GetProperty("pairs").EnumerateArray());
        Assert.Equal(new[] { "handle", "blob" }, pair.EnumerateObject().Select(p => p.Name));
        var blob = Opener.Bytes(pair.GetProperty("blob").GetString()!);
        Assert.Equal(Blob.Size, blob.Length);

        // Neither half of the sender's key is on the wire, in the clear or inside the blob's bytes or its message.
        var privateKey = subscription.SenderKey!.PrivateKey;
        var publicKey = Opener.PublicOf(privateKey);
        var message = Opener.OpenSigned(blob, phone.Private, publicKey);
        Assert.Equal(new PushMessage(new[] { new Title(TitleKind.Movie, movie.Id) }, false, firstAdded).Encode(sealedAt), message);
        foreach (var key in new[] { privateKey, publicKey })
        {
            Assert.Equal(-1, blob.AsSpan().IndexOf(key));
            Assert.Equal(-1, message.AsSpan().IndexOf(key));
            Assert.DoesNotContain(TestServer.Base64UrlOf(key), request.Uri + request.UserAgent + request.Body, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task GoneFromTheRelayDeletesTheSubscription()
    {
        var ann = _server.Person("ann");
        var phone = _server.Subscribe(ann, "ann-phone", KeyPair.New().Public);
        var pad = _server.Subscribe(ann, "ann-pad", KeyPair.New().Public);
        _relay.Answer = r => FakeRelay.Answers(r.Pairs.Select(p => p.Handle == phone.Handle ? "gone" : "accepted"));

        _server.Add(_server.Movie(_server.Movies, "PG"));
        _server.Advance(Burst.QuietWait);
        await _server.Run(_server.Tick());

        Assert.Single(_relay.Requests);
        Assert.Equal(new[] { pad.Handle }, _server.Subscriptions.Prune().Select(s => s.Handle));
    }

    [Fact]
    public async Task RelayFaultKeepsTheTitlesForTheNextSlot()
    {
        var ann = _server.Person("ann");
        var key = KeyPair.New();
        _server.Subscribe(ann, "ann-phone", key.Public);
        _relay.Answer = _ => FakeRelay.Status(System.Net.HttpStatusCode.BadGateway);
        var movie = _server.Movie(_server.Movies, "PG");

        _server.Add(movie);
        await _server.RunFor(Burst.QuietWait);
        var first = _server.Time.Now;
        await _server.RunFor(TimeSpan.FromMinutes(10));

        // Sent, then sent again three times, a minute apart, then held: the relay was busy, not wrong.
        Assert.Equal(
            new[] { 0, 60, 120, 180 },
            _relay.Requests.Select(r => (int)(r.At - first).TotalSeconds));
        Assert.Equal(first + TimeSpan.FromSeconds(180) + Pacing.Gap, _server.Batcher.NextSlot);

        _relay.Requests.Clear();
        _relay.Answer = r => FakeRelay.Answers(r.Pairs.Select(_ => "accepted"));
        await _server.RunTo(_server.Batcher.NextSlot!.Value);

        var (_, blob) = Assert.Single(Assert.Single(_relay.Requests).Pairs);
        Assert.Equal(movie.Id, new Guid(Opener.Open(blob, key.Private).AsSpan(12, 16), bigEndian: true));
        Assert.Null(_server.Batcher.NextSlot);
    }

    /// <summary>Everything that names an item, a library, a person, a sign-in or the server, in each form it could take.</summary>
    private static IEnumerable<string> Secrets(IEnumerable<BaseItem> items, IEnumerable<User> users, IEnumerable<string> deviceIds)
    {
        foreach (var item in items)
        {
            foreach (var id in Forms(item.Id))
            {
                yield return id;
            }

            yield return item.Name;
        }

        foreach (var user in users)
        {
            foreach (var id in Forms(user.Id))
            {
                yield return id;
            }

            yield return user.Username;
        }

        foreach (var deviceId in deviceIds)
        {
            yield return deviceId;
        }

        // The sign-ins' tokens, as NewsServer makes them, and the machine.
        yield return "token-1";
        yield return "token-2";
        yield return "token-3";
        yield return Environment.MachineName;
    }

    private static IEnumerable<string> Forms(Guid id)
    {
        yield return id.ToString("N");
        yield return id.ToString("D");
        yield return Subscriptions.Base64Url.Encode(id.ToByteArray(bigEndian: true));
        yield return Subscriptions.Base64Url.Encode(id.ToByteArray());
        yield return Convert.ToBase64String(id.ToByteArray(bigEndian: true)).TrimEnd('=');
    }
}
