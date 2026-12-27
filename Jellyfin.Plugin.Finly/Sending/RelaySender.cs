using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Jellyfin.Plugin.Finly.Configuration;
using Jellyfin.Plugin.Finly.Subscriptions;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Finly.Sending;

/// <summary>
/// Seals each delivery's message to its subscription's key, and posts the pairs of handle and blob to Finly's relay,
/// which is fixed (PROTOCOL.md § 8 and § 12.6). Nothing else leaves the server.
/// </summary>
/// <remarks>
/// <para>
/// The requests go one at a time, at least a second apart, to <c>&lt;relay&gt;/v1/push</c> only: never to an address a
/// client supplied, and never through a redirect. The second holds from one batch to the next too. Each request's
/// answers are handed over before the next request starts, and no pair is posted twice: a pair the relay answers
/// <c>again</c> is the batcher's to send again, in a later batch.
/// </para>
/// <para>
/// It registers no callback. Every failure inside a send answers the pairs it reached, and the rest
/// <see cref="DeliveryOutcome.NotSent"/>; only the server stopping ends a send with an exception.
/// </para>
/// </remarks>
public sealed class RelaySender : IBatchSender, IDisposable
{
    /// <summary>The most pairs in one request (PROTOCOL.md § 8.1).</summary>
    public const int MaxPairs = 100;

    /// <summary>The largest body of one request, in bytes (PROTOCOL.md § 8.1: over 512 KB is refused).</summary>
    public const int MaxBodyBytes = 512 * 1024;

    /// <summary>The path of the relay's push route, under the relay's address.</summary>
    public const string PushPath = "/v1/push";

    /// <summary>The largest answer the sender reads. 100 answers take about 1 KB.</summary>
    internal const int MaxAnswerBytes = 64 * 1024;

    /// <summary>How long one request may take (PROTOCOL.md § 12.6).</summary>
    public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(60);

    /// <summary>The least time from the end of one request to the start of the next (PROTOCOL.md § 12.6 and § 14.2).</summary>
    public static readonly TimeSpan RequestGap = TimeSpan.FromSeconds(1);

    /// <summary>The wait before a re-send after a request failed as a whole, or answered no usable <c>retryAfter</c>.</summary>
    public static readonly TimeSpan TransientRetryAfter = TimeSpan.FromSeconds(60);

    // {"pairs":[ and ]}: the body around the pairs.
    private const int EnvelopeBytes = 12;

    private readonly FinlySettings _settings;
    private readonly TimeProvider _time;
    private readonly ILogger<RelaySender> _logger;
    private readonly HttpClient _client;

    // When the last request ended, in this batch or an earlier one: the next starts a second after it. Read and written
    // only inside SendAsync, which the batcher runs one at a time.
    private DateTimeOffset? _lastEnded;

    /// <summary>Initializes a new instance of the <see cref="RelaySender"/> class.</summary>
    /// <param name="settings">The plugin's settings: the relay it posts to.</param>
    /// <param name="time">The clock, for <c>sealedAt</c>, the waits and the timeout.</param>
    /// <param name="logger">The logger. Nothing about a subscription, a handle or a blob is logged: only counts and statuses.</param>
    public RelaySender(FinlySettings settings, TimeProvider time, ILogger<RelaySender> logger)
        : this(settings, time, logger, NewHandler())
    {
    }

    /// <summary>Initializes a new instance of the <see cref="RelaySender"/> class, with its HTTP handler.</summary>
    /// <param name="settings">The plugin's settings.</param>
    /// <param name="time">The clock.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="handler">What carries the requests: in the plugin, <see cref="NewHandler"/>'s.</param>
    internal RelaySender(FinlySettings settings, TimeProvider time, ILogger<RelaySender> logger, HttpMessageHandler handler)
    {
        _settings = settings;
        _time = time;
        _logger = logger;

        // The timeout is the clock's (each request's own), and the user agent names the plugin and nothing about the server.
        _client = new HttpClient(handler, disposeHandler: true)
        {
            Timeout = Timeout.InfiniteTimeSpan,
            MaxResponseContentBufferSize = MaxAnswerBytes,
        };
        _client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Finly-Jellyfin-Plugin", typeof(RelaySender).Assembly.GetName().Version?.ToString(3) ?? "0"));
    }

    /// <summary>What a whole request came to.</summary>
    internal enum ReplyKind
    {
        /// <summary>The relay answered each pair.</summary>
        Answers,

        /// <summary>The request failed through no fault of its pairs: every pair is <c>again</c>, and the batch goes on.</summary>
        AgainAll,

        /// <summary>The relay doesn't serve this route version (404): send nothing more, and keep every titles list.</summary>
        Stop,

        /// <summary>The relay refused the request as malformed (400, 405, 413): the plugin's bug. Drop the batch.</summary>
        Drop,
    }

    /// <summary>
    /// The handler the plugin sends with: it never follows a redirect, keeps no cookies, and finds the relay's address
    /// again every few minutes.
    /// </summary>
    /// <returns>The handler.</returns>
    internal static SocketsHttpHandler NewHandler() => new()
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        AutomaticDecompression = DecompressionMethods.None,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        ConnectTimeout = RequestTimeout,
    };

    /// <summary>The push route of a relay in normal form, or <c>null</c> when it isn't an <c>https</c> address.</summary>
    /// <param name="relay">The relay, as the settings give it.</param>
    /// <returns>The address the sender posts to.</returns>
    internal static Uri? Endpoint(string? relay) =>
        RelayAddress.Normalize(relay) is { } normal
        && Uri.TryCreate(normal + PushPath, UriKind.Absolute, out var uri)
        && uri.Scheme == Uri.UriSchemeHttps
            ? uri
            : null;

    /// <inheritdoc />
    public async IAsyncEnumerable<RequestAnswers> SendAsync(IReadOnlyList<Delivery> batch, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (batch.Count == 0)
        {
            yield break;
        }

        // The relay is fixed in code, never an address a client supplied.
        if (Endpoint(_settings.Relay) is not { } endpoint)
        {
            _logger.LogWarning("Finly has no https relay to send to, so it sent nothing");
            yield return Settled(batch, DeliveryOutcome.NotSent);
            yield break;
        }

        // Every message in the batch is sealed now (PROTOCOL.md § 12.6, step 1), so sealedAt is the same for each.
        var sealedAt = _time.GetUtcNow();
        var pairs = new Queue<Pair>();
        var unsealed = new List<Delivery>();
        foreach (var delivery in batch)
        {
            if (Seal(delivery, sealedAt) is { } pair)
            {
                pairs.Enqueue(pair);
            }
            else
            {
                unsealed.Add(delivery);
            }
        }

        if (unsealed.Count > 0)
        {
            // A blob that can't be made would fail the same way at every slot.
            yield return Settled(unsealed, DeliveryOutcome.Refused);
        }

        var requests = 0;
        while (pairs.Count > 0)
        {
            var answers = await NextRequestAsync(endpoint, pairs, cancellationToken).ConfigureAwait(false);
            requests++;
            yield return answers;
        }

        _logger.LogDebug("Finly sent {Pairs} pairs in {Requests} requests", batch.Count - unsealed.Count, requests);
    }

    /// <inheritdoc />
    public void Dispose() => _client.Dispose();

    /// <summary>
    /// Reads a <c>200</c> answer (PROTOCOL.md § 8.2): one string per pair, and <c>retryAfter</c>. A missing or unusable
    /// <c>retryAfter</c> is 60 seconds.
    /// </summary>
    /// <param name="body">The answer's body.</param>
    /// <param name="count">How many pairs the request held.</param>
    /// <returns>The answers and the wait, or <c>null</c> when the answer isn't JSON or doesn't answer each pair.</returns>
    internal static (string[] Answers, TimeSpan RetryAfter)? ReadAnswer(byte[] body, int count)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("answers", out var list)
                || list.ValueKind != JsonValueKind.Array
                || list.GetArrayLength() != count)
            {
                return null;
            }

            var answers = new string[count];
            var i = 0;
            foreach (var answer in list.EnumerateArray())
            {
                if (answer.ValueKind != JsonValueKind.String)
                {
                    return null;
                }

                answers[i++] = answer.GetString()!;
            }

            var retryAfter = TransientRetryAfter;
            if (root.TryGetProperty("retryAfter", out var wait)
                && wait.ValueKind == JsonValueKind.Number
                && wait.TryGetDouble(out var seconds)
                && double.IsFinite(seconds)
                && seconds >= 0)
            {
                // Past the longest wait, say just past it: the titles wait for their next slot.
                retryAfter = seconds > Batcher.LongestRetryAfter.TotalSeconds
                    ? Batcher.LongestRetryAfter + TimeSpan.FromSeconds(1)
                    : TimeSpan.FromSeconds(Math.Ceiling(seconds));
            }

            return (answers, retryAfter);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The same outcome for each of these deliveries, settled without the relay.</summary>
    private static RequestAnswers Settled(IEnumerable<Delivery> deliveries, DeliveryOutcome outcome) =>
        new(deliveries.Select(d => new DeliveryAnswer(d, outcome)).ToArray(), FromRelay: false);

    /// <summary>
    /// Waits out the second since the last request, posts the next one, and answers its pairs. A request that ends
    /// the batch (404, 400, 405, 413, or a failure of the plugin's own) answers every pair that is left too.
    /// </summary>
    private async Task<RequestAnswers> NextRequestAsync(Uri endpoint, Queue<Pair> pairs, CancellationToken cancellationToken)
    {
        var taken = new List<Pair>();
        try
        {
            // A second after the last request ended. If the clock has since gone back, a second from now.
            var now = _time.GetUtcNow();
            var start = _lastEnded is { } ended ? Earlier(ended, now) + RequestGap : now;
            await WaitUntilAsync(start, cancellationToken).ConfigureAwait(false);

            Take(pairs, taken);
            var (kind, answers, retryAfter) = await PostAsync(endpoint, taken, cancellationToken).ConfigureAwait(false);
            _lastEnded = _time.GetUtcNow();

            switch (kind)
            {
                case ReplyKind.Answers:
                    return new RequestAnswers(taken.Select((pair, i) => Answer(pair, answers![i], retryAfter)).ToArray(), FromRelay: true);
                case ReplyKind.AgainAll:
                    // Not these pairs' fault, and no reason to keep the others back: the batch goes on.
                    return new RequestAnswers(taken.Select(pair => new DeliveryAnswer(pair.Delivery, DeliveryOutcome.Again, retryAfter)).ToArray(), FromRelay: false);
                default:
                    // 404: the relay doesn't serve v1, so keep every titles list. 400, 405, 413: the plugin's bug, so drop
                    // the blobs and their titles, which would make the same request again, and keep the subscriptions.
                    return Settled(Drain(taken, pairs), kind == ReplyKind.Stop ? DeliveryOutcome.NotSent : DeliveryOutcome.Refused);
            }
        }
        catch (Exception e) when (!cancellationToken.IsCancellationRequested)
        {
            // Whatever the relay didn't answer stays not sent.
            _logger.LogWarning("Finly couldn't finish sending a batch: {Kind}", e.GetType().Name);
            return Settled(Drain(taken, pairs), DeliveryOutcome.NotSent);
        }
    }

    /// <summary>One pair's answer (PROTOCOL.md § 12.6, step 4). Any string this plugin doesn't know is <c>again</c> (§ 15).</summary>
    private static DeliveryAnswer Answer(Pair pair, string answer, TimeSpan retryAfter) => answer switch
    {
        "accepted" => new DeliveryAnswer(pair.Delivery, DeliveryOutcome.Accepted),
        "gone" => new DeliveryAnswer(pair.Delivery, DeliveryOutcome.Gone),
        "refused" => new DeliveryAnswer(pair.Delivery, DeliveryOutcome.Refused),
        _ => new DeliveryAnswer(pair.Delivery, DeliveryOutcome.Again, retryAfter),
    };

    /// <summary>Every delivery left in the batch: the request's, then those not yet posted. None is left after.</summary>
    private static List<Delivery> Drain(List<Pair> taken, Queue<Pair> pairs)
    {
        var left = taken.Concat(pairs).Select(p => p.Delivery).ToList();
        pairs.Clear();
        return left;
    }

    /// <summary>Seals one delivery, and writes its pair as JSON. <c>null</c> when it can't be sealed or sent.</summary>
    private Pair? Seal(Delivery delivery, DateTimeOffset sealedAt)
    {
        var subscription = delivery.Subscription;
        try
        {
            if (!PublicKeys.IsUsable(subscription.PublicKey))
            {
                return null;
            }

            // The version the subscription chose, and never another: what can't be signed isn't sent unsigned.
            var message = delivery.Message.Encode(sealedAt);
            var blob = subscription.BlobVersion switch
            {
                Blob.Version1 => Blob.Seal(message, subscription.PublicKey),
                Blob.Version2 when subscription.SenderKey is { } sender => Blob.SealSigned(message, subscription.PublicKey, sender.PrivateKey),
                _ => null,
            };
            if (blob is null)
            {
                return null;
            }

            var json = PairJson(subscription.Handle, Base64Url.Encode(blob));
            return EnvelopeBytes + json.Length <= MaxBodyBytes ? new Pair(delivery, json) : null;
        }
        catch (Exception e)
        {
            _logger.LogWarning("Finly couldn't seal a message, so it is dropped: {Kind}", e.GetType().Name);
            return null;
        }
    }

    /// <summary>The next request's pairs, in the batch's order: up to 100 pairs and 512 KB of body.</summary>
    private static void Take(Queue<Pair> pairs, List<Pair> taken)
    {
        var bytes = EnvelopeBytes;
        while (pairs.Count > 0 && taken.Count < MaxPairs)
        {
            var size = pairs.Peek().Json.Length + (taken.Count > 0 ? 1 : 0);
            if (bytes + size > MaxBodyBytes)
            {
                break;
            }

            bytes += size;
            taken.Add(pairs.Dequeue());
        }
    }

    /// <summary>
    /// Posts one request, and reads what it came to (PROTOCOL.md § 12.6, step 5). Never throws, unless the server is
    /// stopping.
    /// </summary>
    private async Task<(ReplyKind Kind, string[]? Answers, TimeSpan RetryAfter)> PostAsync(Uri endpoint, List<Pair> pairs, CancellationToken cancellationToken)
    {
        using var timeout = new CancellationTokenSource(RequestTimeout, _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        try
        {
            using var content = new ByteArrayContent(Body(pairs));
            content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = content };
            using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseContentRead, linked.Token).ConfigureAwait(false);
            var status = (int)response.StatusCode;
            switch (status)
            {
                case 200:
                    var body = await response.Content.ReadAsByteArrayAsync(linked.Token).ConfigureAwait(false);
                    if (ReadAnswer(body, pairs.Count) is { } read)
                    {
                        return (ReplyKind.Answers, read.Answers, read.RetryAfter);
                    }

                    _logger.LogWarning("Finly's relay answered a push request with an answer it can't read, so every pair is sent again later");
                    return (ReplyKind.AgainAll, null, TransientRetryAfter);
                case 404:
                    _logger.LogWarning("Finly's relay doesn't serve this plugin's push route, so the batch isn't sent");
                    return (ReplyKind.Stop, null, TimeSpan.Zero);
                case 400 or 405 or 413:
                    _logger.LogError("Finly's relay refused a push request as malformed ({Status}), so the batch is dropped", status);
                    return (ReplyKind.Drop, null, TimeSpan.Zero);
                default:
                    // A 5xx (Cloudflare's 1102 among them), Cloudflare's 429 or 1027, a redirect, which is never
                    // followed, and anything else: not the pairs' fault.
                    _logger.LogWarning("Finly's relay answered a push request with {Status}, so every pair is sent again later", status);
                    return (ReplyKind.AgainAll, null, TransientRetryAfter);
            }
        }
        catch (Exception e) when (!cancellationToken.IsCancellationRequested)
        {
            // No connection, a timeout, an answer too long to read: every pair is sent again.
            _logger.LogWarning("Finly couldn't reach its relay, so every pair is sent again later: {Kind}", e.GetType().Name);
            return (ReplyKind.AgainAll, null, TransientRetryAfter);
        }
    }

    private async Task WaitUntilAsync(DateTimeOffset at, CancellationToken cancellationToken)
    {
        var due = at - _time.GetUtcNow();
        if (due > TimeSpan.Zero)
        {
            await Task.Delay(due, _time, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>One pair as JSON: <c>{"handle":"…","blob":"…"}</c>, and nothing else.</summary>
    private static byte[] PairJson(string handle, string blob)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("handle", handle);
            writer.WriteString("blob", blob);
            writer.WriteEndObject();
        }

        return buffer.ToArray();
    }

    /// <summary>The request's body: <c>{"pairs":[…]}</c> (PROTOCOL.md § 8.1).</summary>
    private static byte[] Body(List<Pair> pairs)
    {
        using var body = new MemoryStream();
        body.Write("{\"pairs\":["u8);
        for (var i = 0; i < pairs.Count; i++)
        {
            if (i > 0)
            {
                body.WriteByte((byte)',');
            }

            body.Write(pairs[i].Json);
        }

        body.Write("]}"u8);
        return body.ToArray();
    }

    private static DateTimeOffset Earlier(DateTimeOffset a, DateTimeOffset b) => a < b ? a : b;

    /// <summary>One delivery's pair, sealed once.</summary>
    private sealed class Pair
    {
        public Pair(Delivery delivery, byte[] json)
        {
            Delivery = delivery;
            Json = json;
        }

        /// <summary>Gets the delivery it was sealed for.</summary>
        public Delivery Delivery { get; }

        /// <summary>Gets the pair as JSON.</summary>
        public byte[] Json { get; }
    }
}
