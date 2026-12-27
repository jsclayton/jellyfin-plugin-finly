using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Jellyfin.Plugin.Finly.Sending;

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
    /// Deletes the subscriptions file in a data folder, whichever version wrote it, and what is kept beside it, then
    /// the folder if it is empty. A file that can't be deleted doesn't stop the others from being tried.
    /// </summary>
    /// <param name="folder">The plugin's data folder.</param>
    /// <exception cref="DirectoryNotFoundException">The folder that holds the data folder is gone, so nothing could be deleted.</exception>
    /// <exception cref="IOException">One file or the folder couldn't be deleted.</exception>
    /// <exception cref="UnauthorizedAccessException">The server may not delete one file or the folder.</exception>
    /// <exception cref="AggregateException">More than one couldn't be deleted: each failure is in it.</exception>
    public static void DeleteIn(string folder)
    {
        var path = Path.Combine(folder, FileName);
        var failures = new List<Exception>();

        // The file moved aside comes after the file itself: one moved aside meanwhile is deleted here, and none can
        // be moved after. Nothing asks first whether the folder is there: a folder that can't be reached would
        // answer no, and its files would count as deleted.
        foreach (var file in new[] { path, path + ".new", Path.Combine(folder, UnreadFileName) })
        {
            try
            {
                File.Delete(file);
            }
            catch (DirectoryNotFoundException e)
            {
                // No data folder, so none of its files. Under a plugins folder that is there, nobody ever
                // registered. With that gone too, the files may only be away: one failure for all three.
                if (!HoldingFolderIsThere(folder))
                {
                    failures.Add(e);
                }

                break;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                failures.Add(e);
            }
        }

        // A file that couldn't be deleted is still in the folder.
        if (failures.Count == 0)
        {
            try
            {
                if (!Directory.EnumerateFileSystemEntries(folder).Any())
                {
                    Directory.Delete(folder);
                }
            }
            catch (DirectoryNotFoundException)
            {
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                failures.Add(e);
            }
        }

        if (failures.Count == 1)
        {
            ExceptionDispatchInfo.Throw(failures[0]);
        }
        else if (failures.Count > 1)
        {
            throw new AggregateException(failures);
        }
    }

    /// <summary>
    /// Reads the file. Only a file that isn't there, or a retired store, is no subscriptions: a file that may be
    /// there but can't be reached now is an error, so nothing takes it for a server with no file and writes over it.
    /// </summary>
    /// <returns>The subscriptions.</returns>
    /// <exception cref="UnreadableFileException">The file isn't one this plugin can read. It is still in place.</exception>
    /// <exception cref="DirectoryNotFoundException">The folder that holds the data folder is gone: the file may only be away.</exception>
    /// <exception cref="IOException">The file couldn't be read now.</exception>
    /// <exception cref="UnauthorizedAccessException">The server may not read the file, or search its folder.</exception>
    public IReadOnlyList<Subscription> Load()
    {
        if (IsRetired)
        {
            return Array.Empty<Subscription>();
        }

        // Never ask first whether the file exists: that answers no for a folder that can't be searched, too.
        var folder = _folder();
        FileStream stream;
        try
        {
            stream = File.OpenRead(Path.Combine(folder, FileName));
        }
        catch (FileNotFoundException)
        {
            return Array.Empty<Subscription>();
        }
        catch (DirectoryNotFoundException) when (HoldingFolderIsThere(folder))
        {
            // No data folder yet, under a plugins folder that is there: nobody has registered.
            return Array.Empty<Subscription>();
        }

        List<RowModel?> rows;
        using (stream)
        {
            rows = ReadRows(stream);
        }

        var subscriptions = new List<Subscription>(rows.Count);
        foreach (var row in rows)
        {
            if (row?.DeviceId is null || row.Handle is null || row.PublicKey is null
                || !Base64Url.TryDecode(row.PublicKey, out var key))
            {
                throw new UnreadableFileException(UnreadableKind.BadRows);
            }

            // A version 2 row with no usable sender key isn't a bad row, which would end every subscription in the file.
            // An earlier version of the plugin leaves such a row behind, since it drops the field it doesn't know.
            var sender = row.BlobVersion == Blob.Version2 ? SenderKey.Read(row.SenderPrivateKeyText) : null;
            subscriptions.Add(new Subscription(row.UserId, row.DeviceId, row.DeviceRowId, row.Handle, key, row.BlobVersion, row.Created, row.Renewed, sender));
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

    /// <summary>
    /// Replaces the file with these subscriptions, atomically. A retired store writes nothing. The data folder is
    /// made if it isn't there, but never the folder that holds it.
    /// </summary>
    /// <param name="subscriptions">Every subscription.</param>
    /// <exception cref="DirectoryNotFoundException">The folder that holds the data folder is gone. Nothing is made in its place.</exception>
    public void Save(IEnumerable<Subscription> subscriptions)
    {
        if (IsRetired)
        {
            return;
        }

        // A new file made where a disk is away would be hidden when the disk is back, and stay there.
        var folder = _folder();
        if (!HoldingFolderIsThere(folder))
        {
            throw new DirectoryNotFoundException("The folder that holds the plugin's data folder isn't there.");
        }

        var path = Path.Combine(folder, FileName);
        Directory.CreateDirectory(folder);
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
                SenderPrivateKey = s.SenderKey is { } sender ? JsonValue.Create(Base64Url.Encode(sender.PrivateKey)) : null,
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
            DeleteIn(folder);
        }
    }

    /// <summary>
    /// Whether the folder that holds the data folder is there: Jellyfin's plugins folder. Jellyfin makes it at every
    /// start and loads the plugin from it, so when it is gone, the disk it is on is away, and a data folder that
    /// isn't found says nothing about the file. An error counts as gone: the caller then fails and writes nothing.
    /// </summary>
    private static bool HoldingFolderIsThere(string folder) =>
        Directory.Exists(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder))));

    /// <summary>
    /// Reads the file's rows. The version is judged before them: a later version's rows may be nothing this one knows.
    /// </summary>
    private static List<RowModel?> ReadRows(FileStream stream)
    {
        // An exception from the parser can quote the file, so only its kind is kept.
        JsonDocument json;
        try
        {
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

        /// <summary>
        /// Gets or sets the sender's private key, as base64url, in a version 2 row only. It is any JSON at all, so that
        /// one of the wrong type doesn't make the file unreadable.
        /// </summary>
        [JsonPropertyName("senderPrivateKey")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public JsonNode? SenderPrivateKey { get; set; }

        [JsonIgnore]
        public string? SenderPrivateKeyText => SenderPrivateKey is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
    }
}
