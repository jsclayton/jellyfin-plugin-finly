using Jellyfin.Plugin.Finly.Subscriptions;

namespace Jellyfin.Plugin.Finly.Sending;

/// <summary>One subscription's part of a batch: whom it goes to, and the message to seal to its key.</summary>
/// <param name="Subscription">The subscription: its handle, its public key and its blob version.</param>
/// <param name="Message">The message. The sender encodes it when it seals, which sets <c>sealedAt</c>.</param>
public sealed record Delivery(Subscription Subscription, PushMessage Message);

/// <summary>What became of one delivery, as the batcher needs it (PROTOCOL.md § 12.6, step 4).</summary>
public enum DeliveryOutcome
{
    /// <summary>
    /// Not sent, through no fault of the subscription, and with no wait to send it again after: the relay doesn't
    /// serve this route version, or the send failed. The titles are kept for the subscription's next slot, and no
    /// push is counted.
    /// </summary>
    NotSent = 0,

    /// <summary>The relay answered <c>accepted</c>: the titles are cleared, and the push counts for pacing.</summary>
    Accepted,

    /// <summary>The relay answered <c>refused</c>: the titles are cleared, and the subscription is kept.</summary>
    Refused,

    /// <summary>The relay answered <c>gone</c>: the subscription is deleted.</summary>
    Gone,

    /// <summary>
    /// The relay answered <c>again</c>, or the request got no usable answer: the titles are kept, to be sent again
    /// after <see cref="DeliveryAnswer.RetryAfter"/>. No push is counted.
    /// </summary>
    Again,
}

/// <summary>One delivery's answer.</summary>
/// <param name="Delivery">The delivery, as the batch held it.</param>
/// <param name="Outcome">What became of it.</param>
/// <param name="RetryAfter">With <see cref="DeliveryOutcome.Again"/>, how long to wait before it is sent again.</param>
public readonly record struct DeliveryAnswer(Delivery Delivery, DeliveryOutcome Outcome, TimeSpan RetryAfter = default);

/// <summary>The answers to the deliveries of one request, handed over when they arrive.</summary>
/// <param name="Answers">One answer per delivery of the request.</param>
/// <param name="FromRelay">
/// Whether the relay answered each pair itself (a <c>200</c> with one answer per pair). False for anything the
/// sender settled without it: a request that failed as a whole, or a delivery that was never posted.
/// </param>
public sealed record RequestAnswers(IReadOnlyList<DeliveryAnswer> Answers, bool FromRelay);

/// <summary>
/// Seals and sends a batch to the relay (PROTOCOL.md § 9 and § 12.6). The batcher hands it one batch at a time.
/// </summary>
public interface IBatchSender
{
    /// <summary>
    /// Seals every delivery, and sends them one request at a time. Each request's answers are handed over as soon
    /// as they arrive, before the next request starts. It sends nothing twice: what is sent again, and when, is the
    /// batcher's to decide.
    /// </summary>
    /// <param name="batch">The deliveries, one per subscription.</param>
    /// <param name="cancellationToken">Stops the send when the server stops.</param>
    /// <returns>Each request's answers, in the order the requests were made. Every delivery is answered once.</returns>
    IAsyncEnumerable<RequestAnswers> SendAsync(IReadOnlyList<Delivery> batch, CancellationToken cancellationToken);
}
