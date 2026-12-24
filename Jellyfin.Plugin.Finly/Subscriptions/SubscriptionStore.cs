using System.Text.Json;
using System.Text.Json.Serialization;

namespace Jellyfin.Plugin.Finly.Subscriptions;

/// <summary>
/// The plugin's subscriptions file, in its data folder. Every save writes a new file and moves it
/// over the old one, so a crash leaves either the old file or the new one. Its contents are never logged.
/// A file the plugin can't read is moved aside, never written over; one from a later version is left alone.
/// Once the plugin is uninstalled, the store is retired: it reads no subscriptions and writes none.
/// </summary>
/// <remarks>
/// The rename isn't fsynced on its folder: .NET can't open a folder to flush it. After a power loss the
/// old file may come back, and each app registers again at its next daily check.
/// </remarks>
public sealed class SubscriptionStore
{
    /// <summary>The file's name in the plugin's data folder.</summary>
    public const string FileName = "subscriptions.json";

    /// <summary>What a file the plugin couldn't read is called once it is moved aside. Only the newest is kept.</summary>
    public const string UnreadFileName = FileName + ".unread";

    private const int FileVersion = 1;

    private static readonly JsonSerializerOptions Options = new() { WriteIndented = false };

    private readonly Func<string> _folder;
    private readonly Func<bool> _isRetired;

    /// <summary>Initializes a new instance of the <see cref="SubscriptionStore"/> class.</summary>
    /// <param name="folder">The plugin's data folder, read at the first load or save.</param>
    /// <param name="isRetired">Whether the plugin has been uninstalled. None means it never is.</param>
    public SubscriptionStore(Func<string> folder, Func<bool>? isRetired = null)
    {
        _folder = folder;
        _isRetired = isRetired ?? (() => false);
    }

    /// <summary>Gets the file's full path.</summary>
    public string FilePath => Path.Combine(_folder(), FileName);

    /// <summary>Gets a value indicating whether the plugin has been uninstalled, so nothing is read or written.</summary>
    public bool IsRetired => _isRetired();

    /// <summary>Gets a value indicating whether a file the plugin couldn't read is kept beside the subscriptions file now.</summary>
    public bool HasUnreadFile => File.Exists(UnreadFilePath);

    private string UnreadFilePath => Path.Combine(_folder(), UnreadFileName);

    /// <summary>
    /// Deletes the subscriptions file in a data folder, whichever version wrote it, and what is kept beside it.
    /// </summary>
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

        // After the file itself: a file moved aside meanwhile is deleted here, and none can be moved after.
        File.Delete(Path.Combine(folder, UnreadFileName));
        if (!Directory.EnumerateFileSystemEntries(folder).Any())
        {
            Directory.Delete(folder);
        }
    }

    /// <summary>Reads the file. A missing file, or a retired store, is no subscriptions.</summary>
    /// <returns>The subscriptions.</returns>
    /// <exception cref="UnreadableFileException">The file isn't one this plugin can read. It is still in place.</exception>
    /// <exception cref="IOException">The file couldn't be read now.</exception>
    /// <exception cref="UnauthorizedAccessException">The server may not read the file.</exception>
    public IReadOnlyList<Subscription> Load()
    {
        if (IsRetired)
        {
            return Array.Empty<Subscription>();
        }

        var path = FilePath;
        if (!File.Exists(path))
        {
            return Array.Empty<Subscription>();
        }

        var rows = ReadRows(path);
        var subscriptions = new List<Subscription>(rows.Count);
        foreach (var row in rows)
        {
            if (row?.DeviceId is null || row.Handle is null || row.PublicKey is null
                || !Base64Url.TryDecode(row.PublicKey, out var key))
            {
                throw new UnreadableFileException(UnreadableKind.BadRows);
            }

            subscriptions.Add(new Subscription(row.UserId, row.DeviceId, row.DeviceRowId, row.Handle, key, row.BlobVersion, row.Created, row.Renewed));
        }

        return subscriptions;
    }

    /// <summary>
    /// Moves a file the plugin can't read aside, to <see cref="UnreadFileName"/>, over an earlier one. A retired
    /// store moves nothing.
    /// </summary>
    /// <exception cref="IOException">The file couldn't be moved. It is still in place.</exception>
    /// <exception cref="UnauthorizedAccessException">The server may not move the file. It is still in place.</exception>
    public void MoveAside()
    {
        if (!IsRetired)
        {
            File.Move(FilePath, UnreadFilePath, overwrite: true);
        }
    }

    /// <summary>Replaces the file with these subscriptions, atomically. A retired store writes nothing.</summary>
    /// <param name="subscriptions">Every subscription.</param>
    public void Save(IEnumerable<Subscription> subscriptions)
    {
        if (IsRetired)
        {
            return;
        }

        var path = FilePath;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var file = new FileModel
        {
            Version = FileVersion,
            Subscriptions = subscriptions.Select(RowModel? (s) => new RowModel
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

        // The plugin was uninstalled during this save, possibly after it deleted the file: delete it again.
        if (IsRetired)
        {
            DeleteIn(Path.GetDirectoryName(path)!);
        }
    }

    /// <summary>
    /// Reads the file's rows. The version is judged before them: a later version's rows may be nothing this one knows.
    /// </summary>
    private static List<RowModel?> ReadRows(string path)
    {
        // An exception from the parser can quote the file, so only its kind is kept.
        JsonDocument json;
        try
        {
            using var stream = File.OpenRead(path);
            json = JsonDocument.Parse(stream);
        }
        catch (JsonException)
        {
            throw new UnreadableFileException(UnreadableKind.NotJson);
        }

        using (json)
        {
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("version", out var version) || version.ValueKind != JsonValueKind.Number)
            {
                throw new UnreadableFileException(UnreadableKind.NoKnownVersion);
            }

            if (!version.TryGetInt32(out var number) || number != FileVersion)
            {
                throw new UnreadableFileException(version.GetDouble() > FileVersion ? UnreadableKind.LaterVersion : UnreadableKind.NoKnownVersion);
            }

            try
            {
                return root.Deserialize<FileModel>(Options)?.Subscriptions ?? throw new UnreadableFileException(UnreadableKind.BadRows);
            }
            catch (JsonException)
            {
                throw new UnreadableFileException(UnreadableKind.BadRows);
            }
        }
    }

    private sealed class FileModel
    {
        [JsonPropertyName("version")]
        public int Version { get; set; }

        [JsonPropertyName("subscriptions")]
        public List<RowModel?>? Subscriptions { get; set; }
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
