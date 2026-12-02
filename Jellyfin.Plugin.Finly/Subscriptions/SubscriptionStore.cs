using System.Text.Json;
using System.Text.Json.Serialization;

namespace Jellyfin.Plugin.Finly.Subscriptions;

/// <summary>
/// The plugin's subscriptions file, in its data folder. Every save writes a new file and moves it
/// over the old one, so a crash leaves either the old file or the new one. Its contents are never logged.
/// </summary>
public sealed class SubscriptionStore
{
    /// <summary>The file's name in the plugin's data folder.</summary>
    public const string FileName = "subscriptions.json";

    private const int FileVersion = 1;

    private static readonly JsonSerializerOptions Options = new() { WriteIndented = false };

    private readonly Func<string> _folder;

    /// <summary>Initializes a new instance of the <see cref="SubscriptionStore"/> class.</summary>
    /// <param name="folder">The plugin's data folder, read at the first load or save.</param>
    public SubscriptionStore(Func<string> folder)
    {
        _folder = folder;
    }

    /// <summary>Gets the file's full path.</summary>
    public string FilePath => Path.Combine(_folder(), FileName);

    /// <summary>Deletes the subscriptions file in a data folder, if there is one.</summary>
    /// <param name="folder">The plugin's data folder.</param>
    public static void DeleteIn(string folder)
    {
        if (!Directory.Exists(folder))
        {
            return;
        }

        var path = Path.Combine(folder, FileName);
        File.Delete(path);
        File.Delete(path + ".new");
        if (!Directory.EnumerateFileSystemEntries(folder).Any())
        {
            Directory.Delete(folder);
        }
    }

    /// <summary>Reads the file. A missing file is no subscriptions.</summary>
    /// <returns>The subscriptions.</returns>
    /// <exception cref="InvalidDataException">The file isn't one this plugin can read.</exception>
    public IReadOnlyList<Subscription> Load()
    {
        var path = FilePath;
        if (!File.Exists(path))
        {
            return Array.Empty<Subscription>();
        }

        FileModel? file;
        try
        {
            using var stream = File.OpenRead(path);
            file = JsonSerializer.Deserialize<FileModel>(stream, Options);
        }
        catch (JsonException e)
        {
            // The exception's message can quote the file; keep only its kind.
            throw new InvalidDataException("The subscriptions file isn't valid JSON (" + e.GetType().Name + ").");
        }

        if (file?.Version != FileVersion || file.Subscriptions is null)
        {
            throw new InvalidDataException("The subscriptions file has a version this plugin doesn't read.");
        }

        var subscriptions = new List<Subscription>(file.Subscriptions.Count);
        foreach (var row in file.Subscriptions)
        {
            if (row.DeviceId is null || row.Handle is null || row.PublicKey is null
                || !Base64Url.TryDecode(row.PublicKey, out var key))
            {
                throw new InvalidDataException("The subscriptions file has a row this plugin doesn't read.");
            }

            subscriptions.Add(new Subscription(row.UserId, row.DeviceId, row.DeviceRowId, row.Handle, key, row.BlobVersion, row.Created, row.Renewed));
        }

        return subscriptions;
    }

    /// <summary>Replaces the file with these subscriptions, atomically.</summary>
    /// <param name="subscriptions">Every subscription.</param>
    public void Save(IEnumerable<Subscription> subscriptions)
    {
        var path = FilePath;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var file = new FileModel
        {
            Version = FileVersion,
            Subscriptions = subscriptions.Select(s => new RowModel
            {
                UserId = s.UserId,
                DeviceId = s.DeviceId,
                DeviceRowId = s.DeviceRowId,
                Handle = s.Handle,
                PublicKey = Base64Url.Encode(s.PublicKey),
                BlobVersion = s.BlobVersion,
                Created = s.Created,
                Renewed = s.Renewed,
            }).ToList(),
        };

        var temporary = path + ".new";
        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        // FileMode.Create keeps the mode of a file left over from a crash, so start from none.
        File.Delete(temporary);
        using (var stream = new FileStream(temporary, options))
        {
            JsonSerializer.Serialize(stream, file, Options);
            stream.Flush(flushToDisk: true);
        }

        File.Move(temporary, path, overwrite: true);
    }

    private sealed class FileModel
    {
        [JsonPropertyName("version")]
        public int Version { get; set; }

        [JsonPropertyName("subscriptions")]
        public List<RowModel>? Subscriptions { get; set; }
    }

    private sealed class RowModel
    {
        [JsonPropertyName("userId")]
        public Guid UserId { get; set; }

        [JsonPropertyName("deviceId")]
        public string? DeviceId { get; set; }

        [JsonPropertyName("deviceRowId")]
        public int DeviceRowId { get; set; }

        [JsonPropertyName("handle")]
        public string? Handle { get; set; }

        [JsonPropertyName("publicKey")]
        public string? PublicKey { get; set; }

        [JsonPropertyName("blobVersion")]
        public int BlobVersion { get; set; }

        [JsonPropertyName("created")]
        public DateTimeOffset Created { get; set; }

        [JsonPropertyName("renewed")]
        public DateTimeOffset Renewed { get; set; }
    }
}
