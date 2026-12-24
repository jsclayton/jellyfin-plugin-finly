using System.Runtime.CompilerServices;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Finly.Sending;

/// <summary>
/// Hears new movies, episodes, seasons and series, keeps their IDs in the current burst, and hands each burst to
/// the <see cref="Batcher"/> once it goes quiet (PROTOCOL.md § 12.3). It also wakes the batcher when a subscription
/// it holds back (for pacing, for an answer that asked to send again later, or because it is parked) may be sent.
/// </summary>
/// <remarks>
/// Every callback it registers (the two event handlers, the timer, start and stop) catches everything, in a method
/// that names no Jellyfin member: a member missing from this server's Jellyfin fails when the method naming it is
/// compiled, and an exception that escapes on an event or timer thread stops the whole server.
/// </remarks>
public sealed class NewContentListener : IHostedService, IDisposable
{
    /// <summary>How long the listener waits before it tries again after a run failed.</summary>
    public static readonly TimeSpan AfterFailure = TimeSpan.FromMinutes(1);

    private readonly ILibraryManager _library;
    private readonly Batcher _batcher;
    private readonly TimeProvider _time;
    private readonly ILogger<NewContentListener> _logger;
    private readonly Burst _burst = new();
    private readonly SemaphoreSlim _running = new(1, 1);
    private readonly Lock _scheduleLock = new();
    private readonly CancellationTokenSource _stopping = new();
    private ITimer? _timer;
    private DateTimeOffset _notBefore = DateTimeOffset.MinValue;
    private volatile bool _stopped;

    /// <summary>Initializes a new instance of the <see cref="NewContentListener"/> class.</summary>
    /// <param name="library">Jellyfin's library, whose adds and updates it hears.</param>
    /// <param name="batcher">The batcher.</param>
    /// <param name="time">The clock, and its timer.</param>
    /// <param name="logger">The logger.</param>
    public NewContentListener(ILibraryManager library, Batcher batcher, TimeProvider time, ILogger<NewContentListener> logger)
    {
        _library = library;
        _batcher = batcher;
        _time = time;
        _logger = logger;
    }

    /// <summary>Gets the current burst.</summary>
    internal Burst Burst => _burst;

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            _timer = _time.CreateTimer(_ => OnTimer(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            Listen();
        }
        catch (Exception e)
        {
            LogError(e, "Finly couldn't start listening for new content");
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken)
    {
        try
        {
            lock (_scheduleLock)
            {
                _stopped = true;
                _timer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            }

            _stopping.Cancel();
            StopListening();
        }
        catch (Exception e)
        {
            LogError(e, "Finly couldn't stop listening for new content");
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _timer?.Dispose();
        _stopping.Dispose();
        _running.Dispose();
    }

    /// <summary>
    /// Ends the burst if it has gone quiet, or sends what the batcher held if its time has come, then sets the timer
    /// for what comes next. Never throws. One run at a time: a call while one runs returns at once, and the run in
    /// progress sets the timer when it ends.
    /// </summary>
    /// <returns>A task that ends with the run.</returns>
    public async Task TickAsync()
    {
        try
        {
            if (!_running.Wait(0))
            {
                return;
            }
        }
        catch (Exception e)
        {
            LogError(e, "Finly couldn't check for news");
            return;
        }

        try
        {
            var now = _time.GetUtcNow();
            var items = _burst.TakeIfEnded(now);
            if (items is not null)
            {
                await _batcher.EndBurstAsync(items, _stopping.Token).ConfigureAwait(false);
            }
            else if (_batcher.NextSlot is not null)
            {
                // The batcher sends what may now be sent. It works the slot out again either way, so a timer that
                // fires before the slot (the clock went back) is set again from the clock as it is now.
                await _batcher.SendHeldAsync(_stopping.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (_stopped)
        {
            // The server is stopping.
        }
        catch (Exception e)
        {
            // Don't try again at once: whatever failed would likely fail again, as fast as the timer allows.
            lock (_scheduleLock)
            {
                _notBefore = _time.GetUtcNow() + AfterFailure;
            }

            LogError(e, "Finly couldn't send news of new content");
        }
        finally
        {
            try
            {
                _running.Release();
            }
            catch (Exception)
            {
                // Disposed while running: the server is stopping.
            }

            Schedule();
        }
    }

    /// <summary>An item was added: keep its ID if it is a movie, an episode, a season or a series.</summary>
    /// <param name="sender">The library.</param>
    /// <param name="e">The item.</param>
    internal void OnItemAdded(object? sender, ItemChangeEventArgs e)
    {
        try
        {
            HearAdd(e);
            Schedule();
        }
        catch (Exception exception)
        {
            LogError(exception, "Finly couldn't take note of a new item");
        }
    }

    /// <summary>An item was updated: if it is in the burst, its metadata may have landed, so the wait restarts.</summary>
    /// <param name="sender">The library.</param>
    /// <param name="e">The item.</param>
    internal void OnItemUpdated(object? sender, ItemChangeEventArgs e)
    {
        try
        {
            if (HearUpdate(e))
            {
                Schedule();
            }
        }
        catch (Exception exception)
        {
            LogError(exception, "Finly couldn't take note of an updated item");
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void Listen()
    {
        _library.ItemAdded += OnItemAdded;
        _library.ItemUpdated += OnItemUpdated;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void StopListening()
    {
        _library.ItemAdded -= OnItemAdded;
        _library.ItemUpdated -= OnItemUpdated;
    }

    /// <summary>
    /// Keeps the item's ID only: its rating and tags aren't read yet, so who may see it is judged when the burst ends.
    /// A virtual item (a missing episode made up from metadata) is not new content.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void HearAdd(ItemChangeEventArgs e)
    {
        if (e.Item is (Movie or Episode or Season or Series) and { IsVirtualItem: false } item)
        {
            _burst.Add(item.Id, _time.GetUtcNow());
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool HearUpdate(ItemChangeEventArgs e) =>
        e.Item is { } item && _burst.Touch(item.Id, _time.GetUtcNow());

    private void OnTimer()
    {
        try
        {
            _ = TickAsync();
        }
        catch (Exception e)
        {
            LogError(e, "Finly's timer failed");
        }
    }

    /// <summary>Sets the timer for the burst's end or the next held slot, whichever comes first.</summary>
    private void Schedule()
    {
        try
        {
            lock (_scheduleLock)
            {
                if (_timer is null || _stopped)
                {
                    return;
                }

                var next = Earlier(_burst.EndsAt, _batcher.NextSlot);
                if (next is not { } at)
                {
                    _timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                    return;
                }

                if (at < _notBefore)
                {
                    at = _notBefore;
                }

                var due = at - _time.GetUtcNow();
                _timer.Change(due > TimeSpan.Zero ? due : TimeSpan.Zero, Timeout.InfiniteTimeSpan);
            }
        }
        catch (Exception e)
        {
            LogError(e, "Finly couldn't set its timer");
        }
    }

    private static DateTimeOffset? Earlier(DateTimeOffset? a, DateTimeOffset? b) =>
        a is null ? b : b is null ? a : a < b ? a : b;

    private void LogError(Exception e, string message)
    {
        try
        {
            _logger.LogError(e, "{Message}", message);
        }
        catch (Exception)
        {
            // Nothing more to do: never let it reach the event or timer thread.
        }
    }
}
