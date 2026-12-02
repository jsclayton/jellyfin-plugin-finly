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
    /// Not sent, through no fault of the subscription: the relay was busy or unreachable after every re-send.
    /// The titles are kept for the subscription's next slot, and no push is counted.
    /// </summary>
    NotSent = 0,

    /// <summary>The relay answered <c>accepted</c>: the titles are cleared, and the push counts for pacing.</summary>
    Accepted,

    /// <summary>The relay answered <c>refused</c>: the titles are cleared, and the subscription is kept.</summary>
    Refused,

    /// <summary>The relay answered <c>gone</c>: the subscription is deleted.</summary>
    Gone,
}

/// <summary>
/// Seals and sends a batch to the relay (PROTOCOL.md § 9 and § 12.6). The batcher hands it one batch at a time,
/// and waits for it.
/// </summary>
public interface IBatchSender
{
    /// <summary>Seals and sends every delivery.</summary>
    /// <param name="batch">The deliveries, one per subscription.</param>
    /// <param name="cancellationToken">Stops the send when the server stops.</param>
    /// <returns>One outcome per delivery, in the batch's order.</returns>
    Task<IReadOnlyList<DeliveryOutcome>> SendAsync(IReadOnlyList<Delivery> batch, CancellationToken cancellationToken);
}

/// <summary>The sender until sealing and sending are built: it sends nothing, so every titles list is kept.</summary>
public sealed class UnsentBatchSender : IBatchSender
{
    /// <inheritdoc />
    public Task<IReadOnlyList<DeliveryOutcome>> SendAsync(IReadOnlyList<Delivery> batch, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<DeliveryOutcome>>(batch.Select(_ => DeliveryOutcome.NotSent).ToArray());
}
