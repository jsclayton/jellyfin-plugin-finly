using System.Net;
using System.Text;
using System.Text.Json;
using Jellyfin.Plugin.Finly.Sending;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Security;

namespace Jellyfin.Plugin.Finly.Tests;

/// <summary>
/// The tests' clock. The test moves it by hand, and its timers fire only when the test says: a wait
/// (<c>Task.Delay</c>), a request's timeout or the listener's own timer blocks until then. So a test reads every
/// time off this clock, and no test waits in real time.
/// </summary>
internal sealed class QueueTime : TimeProvider
{
    private readonly Lock _lock = new();
    private readonly List<QueueTimer> _timers = new();
    private DateTimeOffset _now = new(2026, 12, 1, 19, 1, 40, TimeSpan.Zero);

    public DateTimeOffset Now
    {
        get
        {
            lock (_lock)
            {
                return _now;
            }
        }

        set
        {
            lock (_lock)
            {
                _now = value;
            }
        }
    }

    /// <summary>Gets the timers made and not yet disposed, in the order they were made.</summary>
    public IReadOnlyList<QueueTimer> Timers
    {
        get
        {
            lock (_lock)
            {
                return _timers.ToList();
            }
        }
    }

    public override DateTimeOffset GetUtcNow() => Now;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new QueueTimer(this, callback, state);
        lock (_lock)
        {
            _timers.Add(timer);
        }

        timer.Change(dueTime, period);
        return timer;
    }

    /// <summary>
    /// The clock goes back, as when someone sets it: the time now is earlier, and every timer still has as long to
    /// run as it had.
    /// </summary>
    public void GoBack(TimeSpan by)
    {
        lock (_lock)
        {
            _now -= by;
            foreach (var timer in _timers)
            {
                timer.DueAt -= by;
            }
        }
    }

    /// <summary>The timer due first among those <paramref name="may"/> allows, or <c>null</c> when none is set.</summary>
    public QueueTimer? Next(Func<QueueTimer, bool>? may = null)
    {
        lock (_lock)
        {
            return _timers.Where(t => t.DueAt is not null && (may is null || may(t))).MinBy(t => t.DueAt);
        }
    }

    /// <summary>The timer's time comes: the clock moves to it, and the timer is no longer set. False when it wasn't set.</summary>
    public bool Take(QueueTimer timer)
    {
        lock (_lock)
        {
            if (timer.DueAt is not { } dueAt)
            {
                return false;
            }

            if (dueAt > _now)
            {
                _now = dueAt;
            }

            timer.DueAt = null;
            return true;
        }
    }

    /// <summary>
    /// Fires the timer due first among those <paramref name="may"/> allows, after moving the clock to it. False when
    /// no such timer is set.
    /// </summary>
    public bool FireNext(Func<QueueTimer, bool>? may = null)
    {
        if (Next(may) is not { } next || !Take(next))
        {
            return false;
        }

        next.Fire();
        return true;
    }

    /// <summary>
    /// Runs a task to its end: fires its waits (the gap, <c>retryAfter</c>) one at a time, however long each is, and
    /// a request's timeout only while <paramref name="holding"/> says the relay holds a request it will never answer.
    /// A request in flight elsewhere is never timed out early.
    /// </summary>
    public async Task<T> Run<T>(Task<T> task, Func<bool>? holding = null)
    {
        await Run((Task)task, holding);
        return await task;
    }

    /// <inheritdoc cref="Run{T}(Task{T}, Func{bool}?)"/>
    public async Task Run(Task task, Func<bool>? holding = null)
    {
        if (!await RunUpTo(task, TimeSpan.MaxValue, holding))
        {
            throw new InvalidOperationException("The task never ended.");
        }

        await task;
    }

    /// <summary>
    /// Runs a task until it ends, or until it blocks on a wait longer than <paramref name="longest"/>: shorter waits
    /// fire, one at a time, and that one doesn't. A request's timeout fires only while <paramref name="holding"/> says
    /// the relay holds a request it will never answer.
    /// </summary>
    /// <returns>True when the task ended, false when it is blocked on a longer wait.</returns>
    public async Task<bool> RunUpTo(Task task, TimeSpan longest, Func<bool>? holding = null)
    {
        for (var turns = 0; !task.IsCompleted; turns++)
        {
            if (turns > 30_000)
            {
                throw new InvalidOperationException("The task never ended.");
            }

            if (FireNext(t => t.IsWait && t.Length <= longest) || (holding?.Invoke() == true && FireNext(t => t.IsTimeout)))
            {
                continue;
            }

            if (Next(t => t.IsWait) is not null)
            {
                // It waits for longer than the test lets pass.
                return false;
            }

            // Let work on other threads reach its next wait.
            await Task.Delay(1);
        }

        await task;
        return true;
    }

    internal void Set(QueueTimer timer, TimeSpan dueTime)
    {
        lock (_lock)
        {
            timer.DueAt = dueTime == Timeout.InfiniteTimeSpan ? null : _now + dueTime;
            timer.Length = dueTime;
        }
    }

    internal void Remove(QueueTimer timer)
    {
        lock (_lock)
        {
            timer.DueAt = null;
            _timers.Remove(timer);
        }
    }
}

/// <summary>One of <see cref="QueueTime"/>'s timers. It fires once per <c>Change</c>.</summary>
internal sealed class QueueTimer : ITimer
{
    private readonly QueueTime _time;
    private readonly TimerCallback _callback;
    private readonly object? _state;

    public QueueTimer(QueueTime time, TimerCallback callback, object? state)
    {
        _time = time;
        _callback = callback;
        _state = state;
    }

    /// <summary>Gets or sets when it is due, or <c>null</c> when it is stopped or has fired.</summary>
    public DateTimeOffset? DueAt { get; set; }

    /// <summary>Gets or sets how long it was last set for.</summary>
    public TimeSpan Length { get; set; }

    /// <summary>Gets a value indicating whether it is a cancellation's timer: a request's timeout, not a wait.</summary>
    public bool IsTimeout => _state is CancellationTokenSource;

    /// <summary>
    /// Gets a value indicating whether it is a wait: a <c>Task.Delay</c>, whose timer carries its task. The listener's
    /// own timer carries nothing, and fires only when a test fires it.
    /// </summary>
    public bool IsWait => _state is Task;

    public bool Change(TimeSpan dueTime, TimeSpan period)
    {
        _time.Set(this, dueTime);
        return true;
    }

    public void Fire() => _callback(_state);

    public void Dispose() => _time.Remove(this);

    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }
}

/// <summary>One request the plugin made, as the relay saw it.</summary>
internal sealed record SentRequest(HttpMethod Method, Uri Uri, IReadOnlyList<string> Headers, string UserAgent, string ContentType, string Body, DateTimeOffset At)
{
    /// <summary>Gets the body's pairs: each one's handle and blob.</summary>
    public IReadOnlyList<(string Handle, string Blob)> Pairs =>
        JsonDocument.Parse(Body).RootElement.GetProperty("pairs").EnumerateArray()
            .Select(p => (p.GetProperty("handle").GetString()!, p.GetProperty("blob").GetString()!))
            .ToList();
}

/// <summary>
/// The relay, as the plugin's HTTP handler sees it: it records every request and answers as the test says. A
/// <c>null</c> answer hangs until the request is cancelled.
/// </summary>
internal sealed class FakeRelay : HttpMessageHandler
{
    private readonly TimeProvider _time;
    private int _holding;

    public FakeRelay(TimeProvider time)
    {
        _time = time;
    }

    public List<SentRequest> Requests { get; } = new();

    /// <summary>Gets how many requests were cancelled while the relay held them.</summary>
    public int Cancelled { get; private set; }

    /// <summary>Gets a value indicating whether the relay holds a request it will never answer.</summary>
    public bool Holding => Volatile.Read(ref _holding) > 0;

    /// <summary>Gets or sets the answer to each request. By default every pair is accepted.</summary>
    public Func<SentRequest, HttpResponseMessage?> Answer { get; set; } = r => Answers(r.Pairs.Select(_ => "accepted"));

    /// <summary>A 200 with these answers and this <c>retryAfter</c>.</summary>
    public static HttpResponseMessage Answers(IEnumerable<string> answers, int retryAfter = 0) =>
        Status(HttpStatusCode.OK, JsonSerializer.Serialize(new { answers, retryAfter }));

    /// <summary>An answer with this status and body.</summary>
    public static HttpResponseMessage Status(HttpStatusCode status, string body = "{}") =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var content = request.Content!;
        var headers = request.Headers.Select(h => h.Key).Concat(content.Headers.Select(h => h.Key)).ToList();
        var sent = new SentRequest(
            request.Method,
            request.RequestUri!,
            headers,
            request.Headers.UserAgent.ToString(),
            content.Headers.ContentType?.ToString() ?? string.Empty,
            await content.ReadAsStringAsync(cancellationToken),
            _time.GetUtcNow());
        Requests.Add(sent);
        if (Answer(sent) is { } answer)
        {
            return answer;
        }

        Interlocked.Increment(ref _holding);
        try
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            Cancelled++;
            throw;
        }
        finally
        {
            Interlocked.Decrement(ref _holding);
        }

        throw new InvalidOperationException("unreachable");
    }
}

/// <summary>An X25519 key pair, as the app makes one per subscription.</summary>
internal sealed record KeyPair(byte[] Private, byte[] Public)
{
    public static KeyPair New()
    {
        // A test key, made fresh for each test and never used anywhere real.
        var key = new X25519PrivateKeyParameters(new SecureRandom());
        return new KeyPair(key.GetEncoded(), key.GeneratePublicKey().GetEncoded());
    }
}

/// <summary>What the app does with a blob (PROTOCOL.md § 13): open it with HPKE. The plugin never opens one.</summary>
internal static class Opener
{
    /// <summary>Opens a version 1 blob with the recipient's private key. Throws on any change, a wrong key or a wrong version.</summary>
    public static byte[] Open(byte[] blob, byte[] privateKey)
    {
        if (blob.Length < 1 + Hpke.KeyLength + Hpke.TagLength || blob[0] != Blob.Version1)
        {
            throw new InvalidDataException("not a v1 blob");
        }

        var enc = blob[1..(1 + Hpke.KeyLength)];
        var shared = Hpke.SharedSecret(Agree(privateKey, enc), [.. enc, .. PublicOf(privateKey)]);
        var (key, nonce) = Hpke.KeySchedule(Hpke.ModeBase, shared, Blob.Info(Blob.Version1));
        return Hpke.Aead(false, key, nonce, blob[..1], blob[(1 + Hpke.KeyLength)..]);
    }

    /// <summary>
    /// Opens a version 2 blob with the recipient's private key and the sender's public key. Throws on any change, a
    /// wrong key, another sender or a wrong version.
    /// </summary>
    public static byte[] OpenSigned(byte[] blob, byte[] privateKey, byte[] senderPublicKey)
    {
        if (blob.Length < 1 + Hpke.KeyLength + Hpke.TagLength || blob[0] != Blob.Version2)
        {
            throw new InvalidDataException("not a v2 blob");
        }

        var enc = blob[1..(1 + Hpke.KeyLength)];
        byte[] dh = [.. Agree(privateKey, enc), .. Agree(privateKey, senderPublicKey)];
        var shared = Hpke.SharedSecret(dh, [.. enc, .. PublicOf(privateKey), .. senderPublicKey]);
        var (key, nonce) = Hpke.KeySchedule(Hpke.ModeAuth, shared, Blob.Info(Blob.Version2));
        return Hpke.Aead(false, key, nonce, blob[..1], blob[(1 + Hpke.KeyLength)..]);
    }

    /// <summary>The public half of an X25519 private key.</summary>
    public static byte[] PublicOf(byte[] privateKey) => new X25519PrivateKeyParameters(privateKey).GeneratePublicKey().GetEncoded();

    private static byte[] Agree(byte[] privateKey, byte[] publicKey)
    {
        var dh = new byte[Hpke.KeyLength];
        new X25519PrivateKeyParameters(privateKey).GenerateSecret(new X25519PublicKeyParameters(publicKey), dh, 0);
        return dh;
    }

    /// <summary>Opens a blob sent as base64url.</summary>
    public static byte[] Open(string blob, byte[] privateKey) => Open(Bytes(blob), privateKey);

    public static byte[] Bytes(string base64Url) =>
        Subscriptions.Base64Url.TryDecode(base64Url, out var bytes) ? bytes : throw new FormatException("not base64url");
}
