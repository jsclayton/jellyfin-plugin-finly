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
    private int _rows;

    /// <summary>Initializes a new instance of the <see cref="NewsServer"/> class.</summary>
    /// <param name="sender">Makes the sender from the plugin's settings. None means a <see cref="RecordingSender"/>.</param>
    /// <param name="relay">A stand-in relay. None means Finly's relay.</param>
    public NewsServer(Func<Configuration.FinlySettings, IBatchSender>? sender = null, string relay = Jellyfin.Plugin.Finly.Configuration.FinlySettings.FinlyRelay)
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

        Batcher = new Batcher(_server.Subscriptions, Library.Manager, Users, sender?.Invoke(_server.Settings) ?? Sender, _server.Settings, Time, NullLogger<Batcher>.Instance);
        Listener = new NewContentListener(Library.Manager, Batcher, Time, Logger);
        Listener.StartAsync(CancellationToken.None).GetAwaiter().GetResult();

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

    public ManualTime Time => _server.Time;

    public FakeDeviceManager Devices => _server.Devices;

    public SubscriptionService Subscriptions => _server.Subscriptions;

    public Configuration.PluginConfiguration Configuration => _server.Configuration;

    public Configuration.FinlySettings Settings => _server.Settings;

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
    public Subscription Subscribe(User user, string deviceId, byte[]? publicKey = null, string? handle = null)
    {
        var row = ++_rows;
        Devices.SignIn(user.Id, deviceId, row, "token-" + row);
        return Subscriptions.Register(new SignIn(user.Id, deviceId, row), handle ?? "handle-" + row, publicKey ?? TestServer.Key(), 1)!;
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

    /// <summary>The timer fires, as Jellyfin's would.</summary>
    public Task Tick() => Listener.TickAsync();

    /// <summary>The adds go quiet: the quiet wait passes and the timer fires.</summary>
    public Task Quiet()
    {
        Advance(Burst.QuietWait);
        return Tick();
    }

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

/// <summary>The sender seam, recording each batch it is handed, and answering as the test says.</summary>
internal sealed class RecordingSender : IBatchSender
{
    public List<IReadOnlyList<Delivery>> Batches { get; } = new();

    public Func<Delivery, DeliveryOutcome> Answer { get; set; } = _ => DeliveryOutcome.Accepted;

    public Exception? Failure { get; set; }

    public Task<IReadOnlyList<DeliveryOutcome>> SendAsync(IReadOnlyList<Delivery> batch, CancellationToken cancellationToken)
    {
        Batches.Add(batch);
        if (Failure is not null)
        {
            throw Failure;
        }

        return Task.FromResult<IReadOnlyList<DeliveryOutcome>>(batch.Select(Answer).ToArray());
    }
}
