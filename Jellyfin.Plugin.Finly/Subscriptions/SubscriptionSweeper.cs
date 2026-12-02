using System.Runtime.CompilerServices;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Finly.Subscriptions;

/// <summary>
/// Once a day, ends the subscriptions whose sign-in is gone or that are past their 60 days
/// (PROTOCOL.md § 12.2). Its timer callback catches everything: an exception thrown on a timer
/// thread stops the whole server.
/// </summary>
public sealed class SubscriptionSweeper : IHostedService, IDisposable
{
    /// <summary>How long after the server starts the first sweep runs.</summary>
    public static readonly TimeSpan FirstSweep = TimeSpan.FromMinutes(10);

    /// <summary>How often a sweep runs after that.</summary>
    public static readonly TimeSpan Interval = TimeSpan.FromDays(1);

    private readonly Action _sweep;
    private readonly ILogger _logger;
    private Timer? _timer;

    /// <summary>Initializes a new instance of the <see cref="SubscriptionSweeper"/> class.</summary>
    /// <param name="subscriptions">The subscriptions.</param>
    /// <param name="logger">The logger.</param>
    public SubscriptionSweeper(SubscriptionService subscriptions, ILogger<SubscriptionSweeper> logger)
        : this(() => subscriptions.Prune(), logger)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="SubscriptionSweeper"/> class, with its sweep given.</summary>
    /// <param name="sweep">The sweep.</param>
    /// <param name="logger">The logger.</param>
    internal SubscriptionSweeper(Action sweep, ILogger logger)
    {
        _sweep = sweep;
        _logger = logger;
    }

    /// <summary>
    /// Runs one sweep. Never throws. It names no Jellyfin member itself, so a member missing from this
    /// server's Jellyfin fails inside <see cref="Sweep"/>, where it is caught.
    /// </summary>
    public void Tick()
    {
        try
        {
            Sweep();
        }
        catch (Exception e)
        {
            try
            {
                _logger.LogError(e, "Finly's daily check of its subscriptions failed");
            }
            catch (Exception)
            {
                // Nothing more to do: never let it reach the timer thread.
            }
        }
    }

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        _timer = new Timer(_ => Tick(), null, FirstSweep, Interval);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken)
    {
        _timer?.Change(Timeout.Infinite, Timeout.Infinite);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _timer?.Dispose();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void Sweep() => _sweep();
}
