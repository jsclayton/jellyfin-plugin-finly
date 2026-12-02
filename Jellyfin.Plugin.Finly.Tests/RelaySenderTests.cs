using System.Net;
using System.Text.Json;
using Jellyfin.Plugin.Finly.Configuration;
using Jellyfin.Plugin.Finly.Sending;
using Jellyfin.Plugin.Finly.Subscriptions;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jellyfin.Plugin.Finly.Tests;

/// <summary>
/// Sealing a batch and sending it to the relay (PROTOCOL.md § 8 and § 12.6), with a fake relay and a clock the test
/// drives. Times are read off that clock, never the machine's.
/// </summary>
public sealed class RelaySenderTests : IDisposable
{
    private const string Relay = "https://relay.example/apns";
    private static readonly Uri PushUri = new("https://relay.example/apns/v1/push");

    private readonly QueueTime _time = new();
    private readonly PluginConfiguration _configuration = new() { Relay = Relay };
    private readonly FakeRelay _relay;
    private readonly RelaySender _sender;

    public RelaySenderTests()
    {
        _relay = new FakeRelay(_time);
        _sender = new RelaySender(new FinlySettings(() => _configuration), _time, NullLogger<RelaySender>.Instance, _relay);
    }

    public void Dispose() => _sender.Dispose();

    [Fact]
    public async Task SealsEachMessageToItsOwnKeyAndPostsOnlyToTheRelay()
    {
        var (batch, keys) = Batch(3);
        var sealedAt = _time.Now;

        var outcomes = await Send(batch);

        Assert.Equal(new[] { DeliveryOutcome.Accepted, DeliveryOutcome.Accepted, DeliveryOutcome.Accepted }, outcomes);
        var request = Assert.Single(_relay.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal(PushUri, request.Uri);
        Assert.Equal("application/json", request.ContentType);
        Assert.Equal(batch.Select(d => d.Subscription.Handle), request.Pairs.Select(p => p.Handle));
        for (var i = 0; i < batch.Count; i++)
        {
            var blob = Opener.Bytes(request.Pairs[i].Blob);
            Assert.Equal(Blob.Size, blob.Length);
            Assert.Equal(batch[i].Message.Encode(sealedAt), Opener.Open(blob, keys[i].Private));
            Assert.ThrowsAny<Exception>(() => Opener.Open(blob, keys[(i + 1) % keys.Count].Private));
        }

        // The same message to two subscriptions is two different blobs.
        Assert.NotEqual(request.Pairs[0].Blob[..44], request.Pairs[1].Blob[..44]);
    }

    [Fact]
    public async Task BodyHoldsOnlyPairsOfHandleAndBlob()
    {
        var (batch, _) = Batch(2);

        await Send(batch);

        var root = JsonDocument.Parse(Assert.Single(_relay.Requests).Body).RootElement;
        Assert.Equal(new[] { "pairs" }, root.EnumerateObject().Select(p => p.Name));
        Assert.All(root.GetProperty("pairs").EnumerateArray(), pair =>
            Assert.Equal(new[] { "handle", "blob" }, pair.EnumerateObject().Select(p => p.Name)));
    }

    [Fact]
    public async Task AnswersBecomeOutcomes()
    {
        var (batch, _) = Batch(5);
        _relay.Answer = r => r.Pairs.Count == 5
            ? FakeRelay.Answers(new[] { "accepted", "gone", "refused", "again", "something new" })
            : FakeRelay.Answers(r.Pairs.Select(_ => "accepted"));

        var outcomes = await Send(batch);

        Assert.Equal(
            new[] { DeliveryOutcome.Accepted, DeliveryOutcome.Gone, DeliveryOutcome.Refused, DeliveryOutcome.Accepted, DeliveryOutcome.Accepted },
            outcomes);

        // "again" and an answer the plugin doesn't know are both sent again, as they were.
        Assert.Equal(2, _relay.Requests.Count);
        Assert.Equal(_relay.Requests[0].Pairs.Skip(3), _relay.Requests[1].Pairs);
    }

    [Fact]
    public async Task AgainIsSentAfterRetryAfterFirstInTheNextRequest()
    {
        var (batch, _) = Batch(150);
        _relay.Answer = r => r.Pairs.Count == 100 && _relay.Requests.Count == 1
            ? FakeRelay.Answers(r.Pairs.Select((_, i) => i < 2 ? "again" : "accepted"), retryAfter: 0)
            : FakeRelay.Answers(r.Pairs.Select(_ => "accepted"));

        var outcomes = await Send(batch);

        Assert.All(outcomes, o => Assert.Equal(DeliveryOutcome.Accepted, o));
        Assert.Equal(2, _relay.Requests.Count);
        var (first, second) = (_relay.Requests[0], _relay.Requests[1]);
        Assert.Equal(100, first.Pairs.Count);
        var expected = first.Pairs.Take(2).Select(p => p.Handle).Concat(batch.Skip(100).Select(d => d.Subscription.Handle));
        Assert.Equal(expected, second.Pairs.Select(p => p.Handle));
        Assert.Equal(first.Pairs.Take(2), second.Pairs.Take(2));

        // retryAfter 0 still waits the gap of at least a second.
        Assert.Equal(first.At + RelaySender.RequestGap, second.At);
    }

    [Fact]
    public async Task PairsWaitingOutRetryAfterLetNewPairsGoFirst()
    {
        var (batch, _) = Batch(150);
        _relay.Answer = r => _relay.Requests.Count == 1
            ? FakeRelay.Answers(r.Pairs.Select((_, i) => i < 2 ? "again" : "accepted"), retryAfter: 60)
            : FakeRelay.Answers(r.Pairs.Select(_ => "accepted"));

        var outcomes = await Send(batch);

        Assert.All(outcomes, o => Assert.Equal(DeliveryOutcome.Accepted, o));
        Assert.Equal(3, _relay.Requests.Count);
        Assert.Equal(batch.Skip(100).Select(d => d.Subscription.Handle), _relay.Requests[1].Pairs.Select(p => p.Handle));
        Assert.Equal(_relay.Requests[0].At + RelaySender.RequestGap, _relay.Requests[1].At);
        Assert.Equal(_relay.Requests[0].Pairs.Take(2), _relay.Requests[2].Pairs);
        Assert.Equal(_relay.Requests[0].At + TimeSpan.FromSeconds(60), _relay.Requests[2].At);
    }

    [Fact]
    public async Task PairIsSentAgainAtMostThreeTimes()
    {
        var (batch, _) = Batch(1);
        _relay.Answer = r => FakeRelay.Answers(r.Pairs.Select(_ => "again"), retryAfter: 60);

        var outcomes = await Send(batch);

        Assert.Equal(new[] { DeliveryOutcome.NotSent }, outcomes);
        Assert.Equal(1 + RelaySender.MaxResends, _relay.Requests.Count);
        Assert.Single(_relay.Requests.Select(r => r.Body).Distinct());
        for (var i = 1; i < _relay.Requests.Count; i++)
        {
            Assert.Equal(_relay.Requests[i - 1].At + TimeSpan.FromSeconds(60), _relay.Requests[i].At);
        }
    }

    [Fact]
    public async Task LongestRetryAfterIsWaitedOutAndAnyLongerIsNot()
    {
        var (batch, _) = Batch(2);
        _relay.Answer = r => _relay.Requests.Count == 1
            ? FakeRelay.Answers(new[] { "again", "accepted" }, retryAfter: 1200)
            : FakeRelay.Answers(r.Pairs.Select(_ => "accepted"));

        Assert.Equal(new[] { DeliveryOutcome.Accepted, DeliveryOutcome.Accepted }, await Send(batch));
        Assert.Equal(_relay.Requests[0].At + RelaySender.LongestRetryAfter, _relay.Requests[1].At);

        _relay.Requests.Clear();
        _relay.Answer = r => FakeRelay.Answers(new[] { "again", "accepted" }, retryAfter: 1201);

        Assert.Equal(new[] { DeliveryOutcome.NotSent, DeliveryOutcome.Accepted }, await Send(batch));
        Assert.Single(_relay.Requests);
    }

    public static TheoryData<int> FaultStatuses() => new() { 500, 502, 503, 429, 401, 403, 301, 307, 308, 204 };

    [Theory]
    [MemberData(nameof(FaultStatuses))]
    public async Task RelayFaultIsAgainForEveryPair(int status)
    {
        var (batch, _) = Batch(2);
        _relay.Answer = r => _relay.Requests.Count == 1
            ? Redirecting((HttpStatusCode)status)
            : FakeRelay.Answers(r.Pairs.Select(_ => "accepted"));

        var outcomes = await Send(batch);

        Assert.Equal(new[] { DeliveryOutcome.Accepted, DeliveryOutcome.Accepted }, outcomes);
        Assert.Equal(2, _relay.Requests.Count);
        Assert.All(_relay.Requests, r => Assert.Equal(PushUri, r.Uri));
        Assert.Equal(_relay.Requests[0].Body, _relay.Requests[1].Body);
        Assert.Equal(_relay.Requests[0].At + RelaySender.TransientRetryAfter, _relay.Requests[1].At);
    }

    [Fact]
    public async Task RelayThatKeepsFailingLeavesEveryPairNotSent()
    {
        var (batch, _) = Batch(2);
        _relay.Answer = _ => FakeRelay.Status(HttpStatusCode.ServiceUnavailable);

        Assert.Equal(new[] { DeliveryOutcome.NotSent, DeliveryOutcome.NotSent }, await Send(batch));
        Assert.Equal(1 + RelaySender.MaxResends, _relay.Requests.Count);
    }

    [Fact]
    public async Task NoConnectionIsAgainForEveryPair()
    {
        var (batch, _) = Batch(1);
        _relay.Answer = r => _relay.Requests.Count == 1
            ? throw new HttpRequestException("no route")
            : FakeRelay.Answers(r.Pairs.Select(_ => "accepted"));

        Assert.Equal(new[] { DeliveryOutcome.Accepted }, await Send(batch));
        Assert.Equal(_relay.Requests[0].At + RelaySender.TransientRetryAfter, _relay.Requests[1].At);
    }

    [Fact]
    public async Task RequestThatTimesOutIsAgainForEveryPair()
    {
        var (batch, _) = Batch(1);
        _relay.Answer = r => _relay.Requests.Count == 1 ? null : FakeRelay.Answers(r.Pairs.Select(_ => "accepted"));

        Assert.Equal(new[] { DeliveryOutcome.Accepted }, await Send(batch));
        Assert.Equal(1, _relay.Cancelled);
        Assert.Equal(_relay.Requests[0].At + RelaySender.RequestTimeout + RelaySender.TransientRetryAfter, _relay.Requests[1].At);
    }

    public static TheoryData<string> UnreadableAnswers() => new()
    {
        "not json",
        "[]",
        "{}",
        "{\"answers\":[\"accepted\"],\"retryAfter\":0}",
        "{\"answers\":[\"accepted\",\"accepted\",\"accepted\"],\"retryAfter\":0}",
        "{\"answers\":[\"accepted\",5],\"retryAfter\":0}",
        "{\"answers\":\"accepted\"}",
    };

    [Theory]
    [MemberData(nameof(UnreadableAnswers))]
    public async Task AnswerThatIsntOnePerPairIsAgainForEveryPair(string body)
    {
        var (batch, _) = Batch(2);
        _relay.Answer = r => _relay.Requests.Count == 1
            ? FakeRelay.Status(HttpStatusCode.OK, body)
            : FakeRelay.Answers(r.Pairs.Select(_ => "accepted"));

        Assert.Equal(new[] { DeliveryOutcome.Accepted, DeliveryOutcome.Accepted }, await Send(batch));
        Assert.Equal(_relay.Requests[0].At + RelaySender.TransientRetryAfter, _relay.Requests[1].At);
    }

    [Fact]
    public async Task AnswerTooLongToReadIsAgainForEveryPair()
    {
        var (batch, _) = Batch(1);
        var huge = "{\"answers\":[\"accepted\"],\"pad\":\"" + new string('a', RelaySender.MaxAnswerBytes) + "\"}";
        _relay.Answer = r => _relay.Requests.Count == 1
            ? FakeRelay.Status(HttpStatusCode.OK, huge)
            : FakeRelay.Answers(r.Pairs.Select(_ => "accepted"));

        Assert.Equal(new[] { DeliveryOutcome.Accepted }, await Send(batch));
        Assert.Equal(2, _relay.Requests.Count);
    }

    [Fact]
    public async Task MissingRetryAfterIsSixtySeconds()
    {
        var (batch, _) = Batch(1);
        _relay.Answer = r => _relay.Requests.Count == 1
            ? FakeRelay.Status(HttpStatusCode.OK, "{\"answers\":[\"again\"]}")
            : FakeRelay.Answers(r.Pairs.Select(_ => "accepted"));

        Assert.Equal(new[] { DeliveryOutcome.Accepted }, await Send(batch));
        Assert.Equal(_relay.Requests[0].At + TimeSpan.FromSeconds(60), _relay.Requests[1].At);
    }

    [Fact]
    public async Task UnknownRouteVersionSendsNothingMoreAndKeepsEveryTitlesList()
    {
        var (batch, _) = Batch(150);
        _relay.Answer = _ => FakeRelay.Status(HttpStatusCode.NotFound, "{\"error\":\"unknown_version\",\"versions\":[2]}");

        var outcomes = await Send(batch);

        Assert.Single(_relay.Requests);
        Assert.All(outcomes, o => Assert.Equal(DeliveryOutcome.NotSent, o));
    }

    [Theory]
    [InlineData(400)]
    [InlineData(405)]
    [InlineData(413)]
    public async Task MalformedRequestDropsTheBatchAndKeepsTheSubscriptions(int status)
    {
        var (batch, _) = Batch(150);
        _relay.Answer = _ => FakeRelay.Status((HttpStatusCode)status, "{\"error\":\"bad_request\"}");

        var outcomes = await Send(batch);

        Assert.Single(_relay.Requests);
        Assert.All(outcomes, o => Assert.Equal(DeliveryOutcome.Refused, o));
    }

    [Fact]
    public async Task RequestsHoldAtMostAHundredPairsAndGoOneAtATimeASecondApart()
    {
        var (batch, _) = Batch(250);

        var outcomes = await Send(batch);

        Assert.All(outcomes, o => Assert.Equal(DeliveryOutcome.Accepted, o));
        Assert.Equal(new[] { 100, 100, 50 }, _relay.Requests.Select(r => r.Pairs.Count));
        Assert.Equal(batch.Select(d => d.Subscription.Handle), _relay.Requests.SelectMany(r => r.Pairs).Select(p => p.Handle));
        Assert.Equal(_relay.Requests[0].At + RelaySender.RequestGap, _relay.Requests[1].At);
        Assert.Equal(_relay.Requests[1].At + RelaySender.RequestGap, _relay.Requests[2].At);
    }

    [Fact]
    public async Task SecondBetweenRequestsHoldsFromOneBatchToTheNext()
    {
        var (first, _) = Batch(1);
        var (second, _) = Batch(1);

        await Send(first);
        await Send(second);

        Assert.Equal(2, _relay.Requests.Count);
        Assert.Equal(_relay.Requests[0].At + RelaySender.RequestGap, _relay.Requests[1].At);
    }

    [Fact]
    public async Task ClockThatGoesBackBetweenBatchesHoldsTheNextRequestOnlyASecond()
    {
        var (first, _) = Batch(1);
        var (second, _) = Batch(1);

        await Send(first);
        var back = _relay.Requests[0].At - TimeSpan.FromDays(1);
        _time.Now = back;
        await Send(second);

        Assert.Equal(back + RelaySender.RequestGap, _relay.Requests[1].At);
    }

    [Fact]
    public async Task RequestsStayUnder512KilobytesOfBody()
    {
        // Handles far longer than a relay makes, so the body's cap splits the requests before the pair count does.
        var (batch, _) = Batch(60, handleLength: 20_000);

        await Send(batch);

        Assert.True(_relay.Requests.Count > 1);
        Assert.All(_relay.Requests, r => Assert.True(System.Text.Encoding.UTF8.GetByteCount(r.Body) <= RelaySender.MaxBodyBytes));
        Assert.Equal(batch.Select(d => d.Subscription.Handle), _relay.Requests.SelectMany(r => r.Pairs).Select(p => p.Handle));
    }

    [Fact]
    public async Task DeliveryThatCantBeSealedOrSentIsRefusedAndTheRestGo()
    {
        var (batch, _) = Batch(4);
        var tooLong = new string('h', RelaySender.MaxBodyBytes);
        batch[0] = batch[0] with { Subscription = batch[0].Subscription with { BlobVersion = 2 } };
        batch[1] = batch[1] with { Subscription = batch[1].Subscription with { PublicKey = new byte[32] } };
        batch[2] = batch[2] with { Subscription = batch[2].Subscription with { Handle = tooLong } };

        var outcomes = await Send(batch);

        Assert.Equal(new[] { DeliveryOutcome.Refused, DeliveryOutcome.Refused, DeliveryOutcome.Refused, DeliveryOutcome.Accepted }, outcomes);
        Assert.Equal(new[] { batch[3].Subscription.Handle }, Assert.Single(_relay.Requests).Pairs.Select(p => p.Handle));
    }

    [Fact]
    public async Task HandleThatLooksLikeAnAddressIsOnlyAHandle()
    {
        var (batch, _) = Batch(1);
        batch[0] = batch[0] with { Subscription = batch[0].Subscription with { Handle = "https://elsewhere.example/v1/push" } };

        await Send(batch);

        var request = Assert.Single(_relay.Requests);
        Assert.Equal(PushUri, request.Uri);
        Assert.Equal("https://elsewhere.example/v1/push", Assert.Single(request.Pairs).Handle);
    }

    [Fact]
    public async Task RelayIsReadFromTheSettingsAtEachBatch()
    {
        var (batch, _) = Batch(1);
        _configuration.Relay = "https://other-relay.example";

        await Send(batch);

        Assert.Equal(new Uri("https://other-relay.example/v1/push"), Assert.Single(_relay.Requests).Uri);
    }

    [Theory]
    [InlineData("http://relay.example/apns")]
    [InlineData("ftp://relay.example")]
    [InlineData("")]
    [InlineData("https://relay.example/apns?x=1")]
    public async Task RelayThatIsntHttpsGetsNothing(string relay)
    {
        var (batch, _) = Batch(2);
        _configuration.Relay = relay;

        var outcomes = await Send(batch);

        Assert.Empty(_relay.Requests);
        Assert.All(outcomes, o => Assert.Equal(DeliveryOutcome.NotSent, o));
    }

    [Fact]
    public void EndpointIsTheRelaysPushRoute()
    {
        Assert.Equal(PushUri, RelaySender.Endpoint("https://Relay.Example:443/apns/"));
        Assert.Equal(new Uri("https://relay.example:8443/v1/push"), RelaySender.Endpoint("https://relay.example:8443"));
        Assert.Null(RelaySender.Endpoint(null));
        Assert.Null(RelaySender.Endpoint("http://relay.example"));
    }

    [Fact]
    public void HandlerNeverFollowsARedirectOrKeepsACookie()
    {
        using var handler = RelaySender.NewHandler();
        Assert.False(handler.AllowAutoRedirect);
        Assert.False(handler.UseCookies);
        Assert.Equal(DecompressionMethods.None, handler.AutomaticDecompression);
    }

    [Fact]
    public async Task RequestCarriesOnlyItsUserAgentAndContentHeaders()
    {
        var (batch, _) = Batch(1);

        await Send(batch);

        var request = Assert.Single(_relay.Requests);
        Assert.Contains("Content-Type", request.Headers);
        Assert.Contains("User-Agent", request.Headers);
        Assert.All(request.Headers, h => Assert.Contains(h, new[] { "Content-Length", "Content-Type", "User-Agent" }));
        Assert.Matches(@"^Finly-Jellyfin-Plugin/\d+\.\d+\.\d+$", request.UserAgent);
    }

    [Fact]
    public async Task EmptyBatchSendsNothing()
    {
        Assert.Empty(await Send(new List<Delivery>()));
        Assert.Empty(_relay.Requests);
    }

    [Fact]
    public async Task ServerStoppingEndsTheSend()
    {
        var (batch, _) = Batch(1);
        _relay.Answer = _ => null;
        using var stopping = new CancellationTokenSource();

        var send = _sender.SendAsync(batch, stopping.Token);
        Assert.False(send.IsCompleted);
        stopping.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => send);
    }

    private static HttpResponseMessage Redirecting(HttpStatusCode status)
    {
        var response = FakeRelay.Status(status);
        response.Headers.Location = new Uri("https://elsewhere.example/v1/push");
        return response;
    }

    private Task<IReadOnlyList<DeliveryOutcome>> Send(IReadOnlyList<Delivery> batch) =>
        _time.Run(_sender.SendAsync(batch, CancellationToken.None), () => _relay.Holding);

    /// <summary>A batch to as many subscriptions, each with its own key and a message of one movie.</summary>
    private (List<Delivery> Batch, List<KeyPair> Keys) Batch(int count, int handleLength = 0)
    {
        var batch = new List<Delivery>();
        var keys = new List<KeyPair>();
        for (var i = 0; i < count; i++)
        {
            var key = KeyPair.New();
            var handle = "handle-" + i.ToString("D3", System.Globalization.CultureInfo.InvariantCulture);
            if (handleLength > handle.Length)
            {
                handle = handle.PadRight(handleLength, 'h');
            }

            var subscription = new Subscription(Guid.NewGuid(), "device-" + i, i + 1, handle, key.Public, 1, _time.Now, _time.Now);
            var message = new PushMessage(new[] { new Title(TitleKind.Movie, Guid.NewGuid()) }, false, _time.Now.AddMinutes(-5));
            batch.Add(new Delivery(subscription, message));
            keys.Add(key);
        }

        return (batch, keys);
    }
}
