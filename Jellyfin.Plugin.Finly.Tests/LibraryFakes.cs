using System.Reflection;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.Finly.Sending;
using Jellyfin.Plugin.Finly.Subscriptions;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.LiveTv;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Globalization;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jellyfin.Plugin.Finly.Tests;

/// <summary>
/// The tests that run Jellyfin's own visibility code. It reads the library, the rating table and the recordings
/// through static properties of <see cref="BaseItem"/> and <see cref="Video"/>, so these tests don't run in parallel with each other.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class JellyfinStatics
{
    public const string Name = "Jellyfin's statics";
}

/// <summary>Answers each call to an interface through one function: enough of a large Jellyfin interface for a test.</summary>
public class Stand : DispatchProxy
{
    internal Func<MethodInfo, object?[], object?> Answer { get; set; } = (m, _) => throw new NotSupportedException(m.Name);

    internal static T For<T>(Func<MethodInfo, object?[], object?> answer)
        where T : class
    {
        var proxy = DispatchProxy.Create<T, Stand>();
        ((Stand)(object)proxy).Answer = answer;
        return proxy;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => Answer(targetMethod!, args ?? Array.Empty<object?>());
}

/// <summary>
/// Jellyfin's library, held in a dictionary: <c>GetItemById</c>, the add and update events, and what Jellyfin's
/// visibility code asks of it. Anything else throws.
/// </summary>
internal sealed class FakeLibrary
{
    private EventHandler<ItemChangeEventArgs>? _added;
    private EventHandler<ItemChangeEventArgs>? _updated;

    public FakeLibrary()
    {
        Manager = Stand.For<ILibraryManager>(Answer);
    }

    public ILibraryManager Manager { get; }

    public Dictionary<Guid, BaseItem> Items { get; } = new();

    /// <summary>Gets or sets what <c>GetItemById</c> throws, when it should.</summary>
    public Exception? Failure { get; set; }

    public bool IsListened => _added is not null && _updated is not null;

    /// <summary>The scan creates the item: it is in the library, and <c>ItemAdded</c> fires.</summary>
    public void Add(BaseItem item)
    {
        Items[item.Id] = item;
        _added?.Invoke(Manager, new ItemChangeEventArgs { Item = item });
    }

    /// <summary>Puts an item in the library without an event: a library folder, or an item already there.</summary>
    public T Put<T>(T item)
        where T : BaseItem
    {
        Items[item.Id] = item;
        return item;
    }

    /// <summary>Metadata lands on an item: <c>ItemUpdated</c> fires.</summary>
    public void Update(BaseItem item) =>
        _updated?.Invoke(Manager, new ItemChangeEventArgs { Item = item, UpdateReason = ItemUpdateType.MetadataDownload });

    /// <summary>Raises <c>ItemAdded</c> with these arguments, whatever they are.</summary>
    public void RaiseAdded(ItemChangeEventArgs e) => _added?.Invoke(Manager, e);

    private object? Answer(MethodInfo method, object?[] args)
    {
        switch (method.Name)
        {
            case "add_ItemAdded":
                _added += (EventHandler<ItemChangeEventArgs>)args[0]!;
                return null;
            case "remove_ItemAdded":
                _added -= (EventHandler<ItemChangeEventArgs>)args[0]!;
                return null;
            case "add_ItemUpdated":
                _updated += (EventHandler<ItemChangeEventArgs>)args[0]!;
                return null;
            case "remove_ItemUpdated":
                _updated -= (EventHandler<ItemChangeEventArgs>)args[0]!;
                return null;
            case "GetItemById" when !method.IsGenericMethod && args.Length == 1:
                if (Failure is not null)
                {
                    throw Failure;
                }

                return Items.GetValueOrDefault((Guid)args[0]!);
            case "GetCollectionFolders":
                // The tests' libraries are reached through each item's parents, where Jellyfin checks access too.
                return new List<Folder>();
            default:
                throw new NotSupportedException(method.Name);
        }
    }
}

/// <summary>
/// A server's library and people, with the plugin listening: Jellyfin's own items and users, a library and a rating
/// table in memory, and a sender that records each batch.
/// </summary>
internal sealed class NewsServer : IDisposable
{
    private static readonly Dictionary<string, int> Ratings = new(StringComparer.OrdinalIgnoreCase)
    {
        ["G"] = 0,
        ["TV-Y"] = 0,
        ["PG"] = 10,
        ["TV-PG"] = 10,
        ["PG-13"] = 13,
        ["TV-14"] = 14,
        ["R"] = 17,
        ["TV-MA"] = 17,
    };

    private readonly TestServer _server;
    private readonly List<Task> _runs = new();

    // Whether the sender is the plugin's own, whose requests wait for each other.
    private readonly bool _waits;
    private int _rows;

    /// <summary>Initializes a new instance of the <see cref="NewsServer"/> class.</summary>
    /// <param name="sender">Makes the sender from the plugin's settings and the server's clock. None means a <see cref="RecordingSender"/>.</param>
    /// <param name="relay">A stand-in relay. None means Finly's relay.</param>
    public NewsServer(Func<Configuration.FinlySettings, QueueTime, IBatchSender>? sender = null, string relay = Jellyfin.Plugin.Finly.Configuration.FinlySettings.FinlyRelay)
    {
        _server = new TestServer(relay);
        BaseItem.LibraryManager = Library.Manager;
        BaseItem.LocalizationManager = Stand.For<ILocalizationManager>((m, a) => m.Name == nameof(ILocalizationManager.GetRatingScore)
            ? (Ratings.TryGetValue((string)a[0]!, out var score) ? new ParentalRatingScore(score, null) : null)
            : throw new NotSupportedException(m.Name));

        // A library reads its options (enabled or not) from options.xml in its folder: here, the defaults.
        CollectionFolder.XmlSerializer = new RecordingXml();
        BaseItem.Logger = NullLogger<BaseItem>.Instance;
        Video.RecordingsManager = Stand.For<IRecordingsManager>((m, _) => m.Name == nameof(IRecordingsManager.GetActiveRecordingInfo)
            ? null
            : throw new NotSupportedException(m.Name));

        Users = Stand.For<IUserManager>((m, a) => m.Name switch
        {
            nameof(IUserManager.GetUserById) => UserFailure is { } failure ? throw failure : People.GetValueOrDefault((Guid)a[0]!),
            nameof(IUserManager.GetUsers) => People.Values,
            _ => throw new NotSupportedException(m.Name),
        });

        _waits = sender is not null;
        Batcher = new Batcher(_server.Subscriptions, Library.Manager, Users, sender?.Invoke(_server.Settings, Time) ?? Sender, _server.Settings, Time, BatcherLogger);
        Listener = new NewContentListener(Library.Manager, Batcher, Time, Logger);
        Listener.StartAsync(CancellationToken.None).GetAwaiter().GetResult();
        Timer = Time.Timers[^1];

        Movies = Library.Put(NewLibrary("Movies"));
        Shows = Library.Put(NewLibrary("Shows"));
        Kids = Library.Put(NewLibrary("Kids"));
    }

    public FakeLibrary Library { get; } = new();

    public Dictionary<Guid, User> People { get; } = new();

    public Exception? UserFailure { get; set; }

    public IUserManager Users { get; }

    public RecordingSender Sender { get; } = new();

    public Batcher Batcher { get; }

    public NewContentListener Listener { get; }

    public RecordingLogger<NewContentListener> Logger { get; } = new();

    public RecordingLogger<Batcher> BatcherLogger { get; } = new();

    public QueueTime Time => _server.Time;

    /// <summary>Gets the listener's timer. It fires only when a test says so: <see cref="Tick"/>, or <see cref="RunTo"/>.</summary>
    public QueueTimer Timer { get; }

    /// <summary>Gets or sets whether the relay holds a request it will never answer, so that its timeout may fire.</summary>
    public Func<bool> Holding { get; set; } = () => false;

    public FakeDeviceManager Devices => _server.Devices;

    public SubscriptionService Subscriptions => _server.Subscriptions;

    public Configuration.PluginConfiguration Configuration => _server.Configuration;

    public Configuration.FinlySettings Settings => _server.Settings;

    /// <summary>Gets the subscriptions file.</summary>
    public SubscriptionStore Store => _server.Store;

    /// <summary>Gets the server under the library: its files and its routes.</summary>
    public TestServer Server => _server;

    /// <summary>The dashboard page's state, as an admin reads it.</summary>
    public Answer Admin() => _server.Admin();

    public CollectionFolder Movies { get; }

    public CollectionFolder Shows { get; }

    public CollectionFolder Kids { get; }

    private static CollectionFolder NewLibrary(string name)
    {
        var id = Guid.NewGuid();
        return new CollectionFolder { Id = id, Name = name, Path = "/config/root/default/" + name + "-" + id.ToString("N") };
    }

    /// <summary>A user who may see every library, with no rating limit.</summary>
    public User Person(string name, Action<User>? policy = null)
    {
        var user = new User(name, "Default", "Default");
        user.SetPermission(PermissionKind.EnableAllFolders, true);
        policy?.Invoke(user);
        People[user.Id] = user;
        return user;
    }

    /// <summary>A user who may see only the Kids library, capped at PG.</summary>
    public User Child(string name) => Person(name, user =>
    {
        user.SetPermission(PermissionKind.EnableAllFolders, false);
        user.SetPreference(PreferenceKind.EnabledFolders, new[] { Kids.Id });
        user.MaxParentalRatingScore = Ratings["PG"];
    });

    /// <summary>A sign-in of this user with a subscription, to this public key or a placeholder.</summary>
    public Subscription Subscribe(User user, string deviceId, byte[]? publicKey = null, string? handle = null, int blobVersion = Blob.Version1)
    {
        var row = ++_rows;
        Devices.SignIn(user.Id, deviceId, row, "token-" + row);
        return Subscriptions.Register(new SignIn(user.Id, deviceId, row), handle ?? "handle-" + row, publicKey ?? TestServer.Key(), blobVersion)!;
    }

    public Movie Movie(CollectionFolder library, string? rating = null, string name = "A Movie") =>
        new() { Id = Guid.NewGuid(), Name = name, OfficialRating = rating, ParentId = library.Id };

    public Series Series(CollectionFolder library, string? rating = null, string name = "A Show") =>
        new() { Id = Guid.NewGuid(), Name = name, OfficialRating = rating, ParentId = library.Id };

    public Season Season(Series series, int number = 1) =>
        new() { Id = Guid.NewGuid(), Name = "Season " + number, IndexNumber = number, ParentId = series.Id, SeriesId = series.Id };

    public Episode Episode(Season season, int number = 1) =>
        new() { Id = Guid.NewGuid(), Name = "Episode " + number, IndexNumber = number, ParentId = season.Id, SeasonId = season.Id, SeriesId = season.SeriesId };

    /// <summary>The scan adds these items, in order, at the current time.</summary>
    public void Add(params BaseItem[] items)
    {
        foreach (var item in items)
        {
            Library.Add(item);
        }
    }

    public void Advance(TimeSpan by) => Time.Now += by;

    /// <summary>
    /// The timer fires, as Jellyfin's would. With the recording sender, a run has nothing to wait for: one that
    /// waits anyway fails the test, where awaiting it would hang.
    /// </summary>
    public Task Tick() => _waits ? Listener.TickAsync() : NoWait(Listener.TickAsync());

    /// <summary>The adds go quiet: the quiet wait passes and the timer fires.</summary>
    public Task Quiet()
    {
        Advance(Burst.QuietWait);
        return Tick();
    }

    private async Task NoWait(Task run)
    {
        if (!await Time.RunUpTo(run, TimeSpan.Zero))
        {
            throw new InvalidOperationException("The run waits for " + Time.Next(t => t.IsWait)?.Length + ", and nothing in this test moves the clock.");
        }
    }

    /// <summary>Runs a task to its end, firing each of its waits, however long (<see cref="QueueTime.Run(Task, Func{bool}?)"/>).</summary>
    public Task Run(Task task) => Time.Run(task, Holding);

    /// <summary>
    /// Time passes until <paramref name="until"/>, as on a real server: the listener's timer and every wait due by
    /// then fire in their order, and each run goes on until it ends or reaches a wait that ends later. A request the
    /// relay holds times out if its time comes.
    /// </summary>
    public async Task RunTo(DateTimeOffset until)
    {
        for (var turns = 0; ; turns++)
        {
            if (turns > 30_000)
            {
                throw new InvalidOperationException("Time never got there.");
            }

            bool Blocks(QueueTimer t) => t.IsWait || (t.IsTimeout && Holding());
            if (Time.Next(t => t == Timer || Blocks(t)) is { } next && next.DueAt <= until)
            {
                if (next != Timer)
                {
                    Time.FireNext(t => t == next);
                }
                else if (Time.Take(next))
                {
                    // As the timer's callback does, keeping the run's task.
                    _runs.Add(Listener.TickAsync());
                }

                continue;
            }

            _runs.RemoveAll(r => r.IsCompleted);
            if (_runs.Count == 0 || Time.Next(Blocks) is not null)
            {
                break;
            }

            // A run is at work on another thread: let it reach its next wait.
            await Task.Delay(1);
        }

        if (until > Time.Now)
        {
            Time.Now = until;
        }
    }

    /// <summary>Time passes: <see cref="RunTo"/>, this long from now.</summary>
    public Task RunFor(TimeSpan time) => RunTo(Time.Now + time);

    /// <summary>The titles each subscription got in the batch, by handle.</summary>
    public static Dictionary<string, Delivery> ByHandle(IReadOnlyList<Delivery> batch) =>
        batch.ToDictionary(d => d.Subscription.Handle);

    public void Dispose()
    {
        Listener.StopAsync(CancellationToken.None).GetAwaiter().GetResult();
        Listener.Dispose();
        _server.Dispose();
    }
}

/// <summary>
/// The sender seam, recording each batch it is handed, and answering as the test says: every delivery in requests of
/// <see cref="PerRequest"/>, each answered as the relay would.
/// </summary>
internal sealed class RecordingSender : IBatchSender
{
    public List<IReadOnlyList<Delivery>> Batches { get; } = new();

    public Func<Delivery, DeliveryOutcome> Answer { get; set; } = _ => DeliveryOutcome.Accepted;

    /// <summary>Gets or sets the wait an <see cref="DeliveryOutcome.Again"/> asks for.</summary>
    public TimeSpan RetryAfter { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>Gets or sets how many deliveries one request holds.</summary>
    public int PerRequest { get; set; } = 100;

    /// <summary>Gets or sets a value indicating whether the relay answered each pair itself.</summary>
    public bool FromRelay { get; set; } = true;

    /// <summary>Gets or sets what the sender throws when it is handed a batch, when it should.</summary>
    public Exception? Failure { get; set; }

    /// <summary>Gets or sets what the sender throws after its first request's answers, when it should.</summary>
    public Exception? FailureAfterTheFirstRequest { get; set; }

    /// <summary>Gets or sets what the sender waits for before its first request, so a test can keep a run going.</summary>
    public Task? Until { get; set; }

    /// <summary>Gets or sets answers the sender hands over as they are, in place of its own.</summary>
    public Func<IReadOnlyList<Delivery>, IEnumerable<RequestAnswers>>? Raw { get; set; }

    public IAsyncEnumerable<RequestAnswers> SendAsync(IReadOnlyList<Delivery> batch, CancellationToken cancellationToken)
    {
        Batches.Add(batch);
        if (Failure is not null)
        {
            throw Failure;
        }

        return Requests(batch);
    }

    private async IAsyncEnumerable<RequestAnswers> Requests(IReadOnlyList<Delivery> batch)
    {
        await (Until ?? Task.CompletedTask);
        if (Raw is not null)
        {
            foreach (var answers in Raw(batch))
            {
                yield return answers;
            }

            yield break;
        }

        foreach (var request in batch.Chunk(PerRequest))
        {
            yield return new RequestAnswers(request.Select(d => new DeliveryAnswer(d, Answer(d), RetryAfter)).ToArray(), FromRelay);
            if (FailureAfterTheFirstRequest is not null)
            {
                throw FailureAfterTheFirstRequest;
            }
        }
    }
}
