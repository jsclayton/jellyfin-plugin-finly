using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Jellyfin.Plugin.Finly.Configuration;
using Jellyfin.Plugin.Finly.Subscriptions;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Finly.Sending;

/// <summary>
/// Seals each delivery's message to its subscription's key, and posts the pairs of handle and blob to the relay the
/// plugin is configured for (PROTOCOL.md § 8 and § 12.6). Nothing else leaves the server.
/// </summary>
/// <remarks>
/// <para>
/// The requests go one at a time, at least a second apart, to <c>&lt;relay&gt;/v1/push</c> only: never to an address a
/// client supplied, and never through a redirect. The second holds from one batch to the next too. A pair the relay
/// answers <c>again</c> is sent again after its <c>retryAfter</c>, first in the next request, at most 3 times.
/// </para>
/// <para>
/// It registers no callback. Every failure inside a send settles the pairs it reached and leaves the rest
/// <see cref="DeliveryOutcome.NotSent"/>; only the server stopping ends a send with an exception.
/// </para>
/// </remarks>
public sealed class RelaySender : IBatchSender, IDisposable
{
    /// <summary>The most pairs in one request (PROTOCOL.md § 8.1).</summary>
    public const int MaxPairs = 100;

    /// <summary>The largest body of one request, in bytes (PROTOCOL.md § 8.1: over 512 KB is refused).</summary>
    public const int MaxBodyBytes = 512 * 1024;

    /// <summary>How many times a pair the relay answered <c>again</c> is sent again (PROTOCOL.md § 12.6).</summary>
    public const int MaxResends = 3;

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

    /// <summary>
    /// The longest <c>retryAfter</c> the sender waits out: the longest the protocol names (Apple's
    /// <c>TooManyRequests</c>). A pair asked to wait longer is not sent; its titles wait for its next slot.
    /// </summary>
    public static readonly TimeSpan LongestRetryAfter = TimeSpan.FromSeconds(1200);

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

        /// <summary>The request failed through no fault of its pairs: every pair is <c>again</c>.</summary>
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
    public async Task<IReadOnlyList<DeliveryOutcome>> SendAsync(IReadOnlyList<Delivery> batch, CancellationToken cancellationToken)
    {
        var outcomes = new DeliveryOutcome[batch.Count];
        if (batch.Count == 0)
        {
            return outcomes;
        }

        // Read the relay from the settings at each batch: the admin's address, never one a client supplied.
        if (Endpoint(_settings.Relay) is not { } endpoint)
        {
            _logger.LogWarning("Finly has no https relay to send to, so it sent nothing");
            return outcomes;
        }

        try
        {
            await SendAsync(endpoint, batch, outcomes, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (!cancellationToken.IsCancellationRequested)
        {
            // Keep what the relay already answered; whatever it didn't stays not sent.
            _logger.LogWarning("Finly couldn't finish sending a batch: {Kind}", e.GetType().Name);
        }

        return outcomes;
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
                // Past the longest wait, say just past it: the pair isn't sent again.
                retryAfter = seconds > LongestRetryAfter.TotalSeconds
                    ? LongestRetryAfter + TimeSpan.FromSeconds(1)
                    : TimeSpan.FromSeconds(Math.Ceiling(seconds));
            }

            return (answers, retryAfter);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private async Task SendAsync(Uri endpoint, IReadOnlyList<Delivery> batch, DeliveryOutcome[] outcomes, CancellationToken cancellationToken)
    {
        // Every message in the batch is sealed now (PROTOCOL.md § 12.6, step 1), so sealedAt is the same for each.
        var sealedAt = _time.GetUtcNow();
        var fresh = new Queue<Pair>();
        for (var i = 0; i < batch.Count; i++)
        {
            if (Seal(i, batch[i], sealedAt) is { } pair)
            {
                fresh.Enqueue(pair);
            }
            else
            {
                // A blob that can't be made would fail the same way at every slot.
                outcomes[i] = DeliveryOutcome.Refused;
            }
        }

        var waiting = new List<Pair>();
        var requests = 0;
        while (fresh.Count > 0 || waiting.Count > 0)
        {
            // A second after the last request ended. If the clock has since gone back, a second from now.
            var now = _time.GetUtcNow();
            var start = _lastEnded is { } ended ? Earlier(ended, now) + RequestGap : now;
            if (fresh.Count == 0)
            {
                start = Later(start, waiting.Min(p => p.ReadyAt));
            }

            await WaitUntilAsync(start, cancellationToken).ConfigureAwait(false);

            // The wait is over even if the clock has since gone back.
            var pairs = Take(waiting, fresh, Later(_time.GetUtcNow(), start));
            if (pairs.Count == 0)
            {
                break;
            }

            var (kind, answers, retryAfter) = await PostAsync(endpoint, pairs, cancellationToken).ConfigureAwait(false);
            var lastEnded = _time.GetUtcNow();
            _lastEnded = lastEnded;
            requests++;

            if (kind is ReplyKind.Stop or ReplyKind.Drop)
            {
                // 404: the relay doesn't serve v1, so keep every titles list. 400, 405, 413: the plugin's bug, so drop
                // the blobs and their titles, which would make the same request again, and keep the subscriptions.
                var outcome = kind == ReplyKind.Stop ? DeliveryOutcome.NotSent : DeliveryOutcome.Refused;
                foreach (var pair in pairs.Concat(waiting).Concat(fresh))
                {
                    outcomes[pair.Index] = outcome;
                }

                break;
            }

            for (var j = 0; j < pairs.Count; j++)
            {
                var pair = pairs[j];
                switch (kind == ReplyKind.Answers ? answers![j] : "again")
                {
                    case "accepted":
                        outcomes[pair.Index] = DeliveryOutcome.Accepted;
                        break;
                    case "gone":
                        outcomes[pair.Index] = DeliveryOutcome.Gone;
                        break;
                    case "refused":
                        outcomes[pair.Index] = DeliveryOutcome.Refused;
                        break;
                    default:
                        // "again", and any answer this plugin doesn't know (PROTOCOL.md § 15). After the third re-send,
                        // or a wait past the longest, the blob is dropped and the titles wait for the next slot.
                        if (pair.Resends < MaxResends && retryAfter <= LongestRetryAfter)
                        {
                            pair.Resends++;
                            pair.ReadyAt = lastEnded + retryAfter;
                            waiting.Add(pair);
                        }

                        break;
                }
            }
        }

        _logger.LogDebug("Finly sent {Pairs} pairs in {Requests} requests", batch.Count, requests);
    }

    /// <summary>Seals one delivery, and writes its pair as JSON. <c>null</c> when it can't be sealed or sent.</summary>
    private Pair? Seal(int index, Delivery delivery, DateTimeOffset sealedAt)
    {
        var subscription = delivery.Subscription;
        try
        {
            if (subscription.BlobVersion != Blob.Version || !PublicKeys.IsUsable(subscription.PublicKey))
            {
                return null;
            }

            var blob = Blob.Seal(delivery.Message.Encode(sealedAt), subscription.PublicKey);
            var json = PairJson(subscription.Handle, Base64Url.Encode(blob));
            return EnvelopeBytes + json.Length <= MaxBodyBytes ? new Pair(index, json) : null;
        }
        catch (Exception e)
        {
            _logger.LogWarning("Finly couldn't seal a message, so it is dropped: {Kind}", e.GetType().Name);
            return null;
        }
    }

    /// <summary>
    /// The next request's pairs: those waiting to be sent again whose wait is over, in their order, then new ones, up
    /// to 100 pairs and 512 KB of body.
    /// </summary>
    private static List<Pair> Take(List<Pair> waiting, Queue<Pair> fresh, DateTimeOffset now)
    {
        var pairs = new List<Pair>();
        var bytes = EnvelopeBytes;
        bool Fits(Pair pair) => pairs.Count < MaxPairs && bytes + pair.Json.Length + (pairs.Count > 0 ? 1 : 0) <= MaxBodyBytes;
        void Add(Pair pair)
        {
            bytes += pair.Json.Length + (pairs.Count > 0 ? 1 : 0);
            pairs.Add(pair);
        }

        for (var i = 0; i < waiting.Count;)
        {
            if (waiting[i].ReadyAt <= now && Fits(waiting[i]))
            {
                Add(waiting[i]);
                waiting.RemoveAt(i);
            }
            else
            {
                i++;
            }
        }

        while (fresh.Count > 0 && Fits(fresh.Peek()))
        {
            Add(fresh.Dequeue());
        }

        return pairs;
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

                    _logger.LogWarning("Finly's relay answered a push request with an answer it can't read, so every pair is sent again");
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
                    _logger.LogWarning("Finly's relay answered a push request with {Status}, so every pair is sent again", status);
                    return (ReplyKind.AgainAll, null, TransientRetryAfter);
            }
        }
        catch (Exception e) when (!cancellationToken.IsCancellationRequested)
        {
            // No connection, a timeout, an answer too long to read: every pair is sent again.
            _logger.LogWarning("Finly couldn't reach its relay, so every pair is sent again: {Kind}", e.GetType().Name);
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

    private static DateTimeOffset Later(DateTimeOffset a, DateTimeOffset b) => a > b ? a : b;

    private static DateTimeOffset Earlier(DateTimeOffset a, DateTimeOffset b) => a < b ? a : b;

    /// <summary>One delivery's pair, sealed once and sent as is each time.</summary>
    private sealed class Pair
    {
        public Pair(int index, byte[] json)
        {
            Index = index;
            Json = json;
        }

        /// <summary>Gets the delivery's place in the batch.</summary>
        public int Index { get; }

        /// <summary>Gets the pair as JSON.</summary>
        public byte[] Json { get; }

        /// <summary>Gets or sets how many times it has been sent again.</summary>
        public int Resends { get; set; }

        /// <summary>Gets or sets when it may be sent again.</summary>
        public DateTimeOffset ReadyAt { get; set; }
    }
}
