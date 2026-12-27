using System.Net;
using System.Text.Json;
using Jellyfin.Plugin.Finly.Configuration;
using Jellyfin.Plugin.Finly.Sending;
using Jellyfin.Plugin.Finly.Subscriptions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jellyfin.Plugin.Finly.Tests;

/// <summary>
/// Sealing a batch and sending it to the relay (PROTOCOL.md § 8 and § 12.6), with a fake relay and a clock the test
/// drives. Times are read off that clock, never the machine's. What is sent again, and when, is the batcher's:
/// <see cref="SendAgainTests"/>.
/// </summary>
public sealed class RelaySenderTests : IDisposable
{
    private const string Relay = "https://relay.example/apns";
    private static readonly Uri PushUri = new("https://relay.example/apns/v1/push");

    private readonly QueueTime _time = new();
    private readonly PluginConfiguration _configuration = new();
    private readonly RecordingLogger<RelaySender> _logger = new();
    private readonly FakeRelay _relay;
    private readonly RelaySender _sender;
    private List<RequestAnswers> _answers = new();

    public RelaySenderTests()
    {
        _relay = new FakeRelay(_time);
        _sender = new RelaySender(new FinlySettings(Relay, () => _configuration), _time, _logger, _relay);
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
        _relay.Answer = _ => FakeRelay.Answers(new[] { "accepted", "gone", "refused", "again", "something new" }, retryAfter: 7);

        var outcomes = await Send(batch);

        // "again" and an answer the plugin doesn't know are both handed back to be sent again.
        Assert.Equal(
            new[] { DeliveryOutcome.Accepted, DeliveryOutcome.Gone, DeliveryOutcome.Refused, DeliveryOutcome.Again, DeliveryOutcome.Again },
            outcomes);
        var request = Assert.Single(_answers);
        Assert.True(request.FromRelay);
        Assert.Equal(batch, request.Answers.Select(a => a.Delivery));
        Assert.All(request.Answers.Skip(3), a => Assert.Equal(TimeSpan.FromSeconds(7), a.RetryAfter));
    }

    [Fact]
    public async Task AgainIsHandedBackAndNeverSentAgainByTheSender()
    {
        var (batch, _) = Batch(150);
        _relay.Answer = r => FakeRelay.Answers(r.Pairs.Select((_, i) => i < 2 ? "again" : "accepted"), retryAfter: 0);

        var outcomes = await Send(batch);

        // Two requests, each pair posted once: the sender waits for nothing but the second between them.
        Assert.Equal(new[] { 100, 50 }, _relay.Requests.Select(r => r.Pairs.Count));
        Assert.Equal(batch.Select(d => d.Subscription.Handle), _relay.Requests.SelectMany(r => r.Pairs).Select(p => p.Handle));
        Assert.Equal(_relay.Requests[0].At + RelaySender.RequestGap, _relay.Requests[1].At);
        Assert.Equal(4, outcomes.Count(o => o == DeliveryOutcome.Again));
        Assert.Equal(146, outcomes.Count(o => o == DeliveryOutcome.Accepted));
    }

    [Fact]
    public async Task EachRequestsAnswersAreHandedOverBeforeTheNextRequestIsPosted()
    {
        var (batch, _) = Batch(250);
        await using var answers = _sender.SendAsync(batch, CancellationToken.None).GetAsyncEnumerator();

        for (var request = 1; request <= 3; request++)
        {
            Assert.True(await _time.Run(answers.MoveNextAsync().AsTask(), () => _relay.Holding));

            // This request's answers are here, and the next request hasn't been posted.
            Assert.Equal(request, _relay.Requests.Count);
            Assert.Equal(batch.Skip(100 * (request - 1)).Take(100), answers.Current.Answers.Select(a => a.Delivery));
        }

        Assert.False(await _time.Run(answers.MoveNextAsync().AsTask(), () => _relay.Holding));
        Assert.Equal(3, _relay.Requests.Count);
    }

    [Fact]
    public async Task RetryAfterIsReadUpToTheLongestAndAnyLongerIsJustPastIt()
    {
        var (batch, _) = Batch(1);
        foreach (var (sent, read) in new[] { (0, 0), (5, 5), (1200, 1200), (1201, 1201), (86_400, 1201) })
        {
            _relay.Answer = _ => FakeRelay.Answers(new[] { "again" }, retryAfter: sent);
            Assert.Equal(new[] { DeliveryOutcome.Again }, await Send(batch));
            Assert.Equal(TimeSpan.FromSeconds(read), Assert.Single(Assert.Single(_answers).Answers).RetryAfter);
        }
    }

    public static TheoryData<int> FaultStatuses() => new() { 500, 502, 503, 429, 401, 403, 301, 307, 308, 204 };

    [Theory]
    [MemberData(nameof(FaultStatuses))]
    public async Task RelayFaultIsAgainForEveryPair(int status)
    {
        var (batch, _) = Batch(2);
        _relay.Answer = _ => Redirecting((HttpStatusCode)status);

        // A redirect among them: it is never followed.
        await AssertAgainForEveryPairInSixtySeconds(batch);
        Assert.Equal(PushUri, Assert.Single(_relay.Requests).Uri);
    }

    [Theory]
    [InlineData("a 503")]
    [InlineData("no connection")]
    [InlineData("an answer it can't read")]
    public async Task RequestWithNoUsableAnswerDoesntStopTheRequestsAfterIt(string what)
    {
        var (batch, _) = Batch(250);
        _relay.Answer = r => _relay.Requests.Count != 2
            ? FakeRelay.Answers(r.Pairs.Select(_ => "accepted"))
            : what switch
            {
                "a 503" => FakeRelay.Status(HttpStatusCode.ServiceUnavailable),
                "no connection" => throw new HttpRequestException("no route"),
                _ => FakeRelay.Status(HttpStatusCode.OK, "not json"),
            };

        var outcomes = await Send(batch);

        Assert.Equal(new[] { 100, 100, 50 }, _relay.Requests.Select(r => r.Pairs.Count));
        Assert.Equal(_relay.Requests[1].At + RelaySender.RequestGap, _relay.Requests[2].At);
        Assert.All(outcomes.Take(100).Concat(outcomes.Skip(200)), o => Assert.Equal(DeliveryOutcome.Accepted, o));
        Assert.All(outcomes.Skip(100).Take(100), o => Assert.Equal(DeliveryOutcome.Again, o));
        Assert.Equal(new[] { true, false, true }, _answers.Select(r => r.FromRelay));
        Assert.All(_answers[1].Answers, a => Assert.Equal(RelaySender.TransientRetryAfter, a.RetryAfter));
    }

    [Fact]
    public async Task NoConnectionIsAgainForEveryPair()
    {
        var (batch, _) = Batch(2);
        _relay.Answer = _ => throw new HttpRequestException("no route");

        await AssertAgainForEveryPairInSixtySeconds(batch);
    }

    [Fact]
    public async Task RequestThatTimesOutIsAgainForEveryPair()
    {
        var (batch, _) = Batch(2);
        var sent = _time.Now;
        _relay.Answer = _ => null;

        await AssertAgainForEveryPairInSixtySeconds(batch);
        Assert.Equal(1, _relay.Cancelled);
        Assert.Equal(sent + RelaySender.RequestTimeout, _time.Now);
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
        _relay.Answer = _ => FakeRelay.Status(HttpStatusCode.OK, body);

        await AssertAgainForEveryPairInSixtySeconds(batch);
    }

    [Fact]
    public async Task AnswerTooLongToReadIsAgainForEveryPair()
    {
        var (batch, _) = Batch(2);
        var huge = "{\"answers\":[\"accepted\",\"accepted\"],\"pad\":\"" + new string('a', RelaySender.MaxAnswerBytes) + "\"}";
        _relay.Answer = _ => FakeRelay.Status(HttpStatusCode.OK, huge);

        await AssertAgainForEveryPairInSixtySeconds(batch);
    }

    [Fact]
    public async Task MissingRetryAfterIsSixtySeconds()
    {
        var (batch, _) = Batch(1);
        _relay.Answer = _ => FakeRelay.Status(HttpStatusCode.OK, "{\"answers\":[\"again\"]}");

        Assert.Equal(new[] { DeliveryOutcome.Again }, await Send(batch));
        var request = Assert.Single(_answers);
        Assert.True(request.FromRelay);
        Assert.Equal(TimeSpan.FromSeconds(60), Assert.Single(request.Answers).RetryAfter);
    }

    [Fact]
    public async Task UnknownRouteVersionSendsNothingMoreAndKeepsEveryTitlesList()
    {
        var (batch, _) = Batch(150);
        _relay.Answer = _ => FakeRelay.Status(HttpStatusCode.NotFound, "{\"error\":\"unknown_version\",\"versions\":[2]}");

        var outcomes = await Send(batch);

        Assert.Single(_relay.Requests);
        Assert.All(outcomes, o => Assert.Equal(DeliveryOutcome.NotSent, o));
        Assert.False(Assert.Single(_answers).FromRelay);
    }

    [Theory]
    [InlineData(404, DeliveryOutcome.NotSent)]
    [InlineData(400, DeliveryOutcome.Refused)]
    public async Task RequestThatEndsTheBatchLeavesTheEarlierAnswersAsTheyWere(int status, DeliveryOutcome rest)
    {
        var (batch, _) = Batch(250);
        _relay.Answer = r => _relay.Requests.Count == 1
            ? FakeRelay.Answers(r.Pairs.Select(_ => "accepted"))
            : FakeRelay.Status((HttpStatusCode)status, "{\"error\":\"unknown_version\"}");

        var outcomes = await Send(batch);

        Assert.Equal(2, _relay.Requests.Count);
        Assert.All(outcomes.Take(100), o => Assert.Equal(DeliveryOutcome.Accepted, o));
        Assert.All(outcomes.Skip(100), o => Assert.Equal(rest, o));
        Assert.Equal(new[] { true, false }, _answers.Select(r => r.FromRelay));
        Assert.Equal(new[] { 100, 150 }, _answers.Select(r => r.Answers.Count));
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
        Assert.False(Assert.Single(_answers).FromRelay);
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
        batch[0] = batch[0] with { Subscription = batch[0].Subscription with { BlobVersion = 3 } };
        batch[1] = batch[1] with { Subscription = batch[1].Subscription with { PublicKey = new byte[32] } };
        batch[2] = batch[2] with { Subscription = batch[2].Subscription with { Handle = tooLong } };

        var outcomes = await Send(batch);

        Assert.Equal(new[] { DeliveryOutcome.Refused, DeliveryOutcome.Refused, DeliveryOutcome.Refused, DeliveryOutcome.Accepted }, outcomes);
        Assert.Equal(new[] { batch[3].Subscription.Handle }, Assert.Single(_relay.Requests).Pairs.Select(p => p.Handle));

        // The relay never saw the three: their answer isn't one of its own.
        Assert.Equal(new[] { false, true }, _answers.Select(r => r.FromRelay));
    }

    [Fact]
    public async Task PushAfterARegisterForSignedPushesOpensWithTheSendersKeyItAnsweredAndNoOther()
    {
        using var server = new TestServer();
        var ann = Guid.NewGuid();
        server.Devices.SignIn(ann, "ann-phone", 1, "t1");
        server.AsSignIn("t1");
        var app = KeyPair.New();
        var put = await server.Put(TestServer.Handle(), app.Public, 1, 2);
        var sender = Opener.Bytes(put.Json.GetProperty("senderPublicKey").GetString()!);
        var message = new PushMessage(new[] { new Title(TitleKind.Movie, Guid.NewGuid()) }, false, _time.Now);

        // A restart between the register and the push changes nothing.
        server.Restart();
        await Send(new[] { new Delivery(Assert.Single(server.Subscriptions.Prune()), message) });

        var (_, text) = Assert.Single(Assert.Single(_relay.Requests).Pairs);
        var blob = Opener.Bytes(text);
        Assert.Equal(481, blob.Length);
        Assert.Equal(2, blob[0]);
        Assert.Equal(message.Encode(_time.Now), Opener.OpenSigned(blob, app.Private, sender));
        Assert.ThrowsAny<Exception>(() => Opener.OpenSigned(blob, app.Private, KeyPair.New().Public));
        Assert.ThrowsAny<Exception>(() => Opener.OpenSigned(blob, app.Private, app.Public));
        Assert.ThrowsAny<Exception>(() => Opener.Open(blob, app.Private));
    }

    [Fact]
    public async Task EachSubscriptionIsSealedInTheVersionItChose()
    {
        var (batch, keys) = Batch(2);
        var sender = KeyPair.New();
        batch[1] = batch[1] with { Subscription = batch[1].Subscription with { BlobVersion = 2, SenderKey = new SenderKey(sender.Private) } };

        await Send(batch);

        var blobs = Assert.Single(_relay.Requests).Pairs.Select(p => Opener.Bytes(p.Blob)).ToList();
        Assert.Equal(new byte[] { 1, 2 }, blobs.Select(b => b[0]));
        Assert.Equal(batch[0].Message.Encode(_time.Now), Opener.Open(blobs[0], keys[0].Private));
        Assert.Equal(batch[1].Message.Encode(_time.Now), Opener.OpenSigned(blobs[1], keys[1].Private, sender.Public));
    }

    [Fact]
    public async Task SignedPushThatCantBeSealedIsNeverSentUnsigned()
    {
        var (batch, _) = Batch(3);

        // One whose key is missing from the file, and one whose seal fails.
        batch[0] = batch[0] with { Subscription = batch[0].Subscription with { BlobVersion = 2 } };
        batch[1] = batch[1] with { Subscription = batch[1].Subscription with { BlobVersion = 2, SenderKey = new SenderKey(new byte[31]) } };

        var outcomes = await Send(batch);

        Assert.Equal(new[] { DeliveryOutcome.Refused, DeliveryOutcome.Refused, DeliveryOutcome.Accepted }, outcomes);
        Assert.Equal(new[] { batch[2].Subscription.Handle }, Assert.Single(_relay.Requests).Pairs.Select(p => p.Handle));
        var entry = Assert.Single(_logger.Entries, e => e.Level == LogLevel.Warning);
        Assert.Equal("Finly couldn't seal a message, so it is dropped: ArgumentException", entry.Message);
        Assert.Null(entry.Exception);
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
    public async Task ThePluginPostsToFinlysRelay()
    {
        using var sender = new RelaySender(new FinlySettings(() => _configuration), _time, NullLogger<RelaySender>.Instance, _relay);
        var (batch, _) = Batch(1);

        await _time.Run(Collect(sender.SendAsync(batch, CancellationToken.None)), () => _relay.Holding);

        Assert.Equal(new Uri("https://getfinly.app/apns/v1/push"), Assert.Single(_relay.Requests).Uri);
    }

    [Theory]
    [InlineData("http://relay.example/apns")]
    [InlineData("ftp://relay.example")]
    [InlineData("")]
    [InlineData("https://relay.example/apns?x=1")]
    public void AStandInRelayThatIsntHttpsIsRefused(string relay)
    {
        Assert.Throws<ArgumentException>(() => new FinlySettings(relay, () => _configuration));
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

        var send = Collect(_sender.SendAsync(batch, stopping.Token));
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

    /// <summary>Sends a batch to its end, keeps each request's answers, and gives each delivery's outcome in the batch's order.</summary>
    private async Task<IReadOnlyList<DeliveryOutcome>> Send(IReadOnlyList<Delivery> batch)
    {
        _answers = await _time.Run(Collect(_sender.SendAsync(batch, CancellationToken.None)), () => _relay.Holding);
        var answers = _answers.SelectMany(r => r.Answers).ToList();

        // Every delivery is answered once.
        Assert.Equal(batch.Count, answers.Count);
        return batch.Select(d => answers.Single(a => ReferenceEquals(a.Delivery, d)).Outcome).ToList();
    }

    private static async Task<List<RequestAnswers>> Collect(IAsyncEnumerable<RequestAnswers> answers)
    {
        var all = new List<RequestAnswers>();
        await foreach (var request in answers)
        {
            all.Add(request);
        }

        return all;
    }

    /// <summary>The request failed as a whole: one request, and every pair handed back to send again in 60 seconds.</summary>
    private async Task AssertAgainForEveryPairInSixtySeconds(IReadOnlyList<Delivery> batch)
    {
        var outcomes = await Send(batch);

        Assert.All(outcomes, o => Assert.Equal(DeliveryOutcome.Again, o));
        Assert.Single(_relay.Requests);
        var request = Assert.Single(_answers);
        Assert.False(request.FromRelay);
        Assert.All(request.Answers, a => Assert.Equal(RelaySender.TransientRetryAfter, a.RetryAfter));
    }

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
