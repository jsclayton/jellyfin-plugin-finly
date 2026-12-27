using System.Security.Cryptography;
using Jellyfin.Plugin.Finly.Subscriptions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Finly.Sending;

/// <summary>
/// At start-up, seals one empty message to a throwaway key in each blob version and drops the blobs, so that a plugin
/// that can't seal says so in the log once, rather than only when a new title arrives. A server that can't seal
/// version 2 never offers it (PROTOCOL.md § 11.1).
/// </summary>
/// <remarks>
/// Sealing needs <c>BouncyCastle.Cryptography.dll</c>, which the plugin ships and the server loads only at the first
/// seal. If it is missing or doesn't load, every delivery would be dropped with a warning. This check logs one clear
/// error instead. It changes nothing else, sends nothing, and never stops the server: it catches everything, in a
/// method that names no BouncyCastle type.
/// </remarks>
public sealed class SealCheck : IHostedService
{
    private static readonly IReadOnlyList<int> Both = new[] { Blob.Version1, Blob.Version2 };
    private static readonly IReadOnlyList<int> Version1Only = new[] { Blob.Version1 };

    // Each seal is tried once, by whoever asks first: the start-up check, or a request that comes before it.
    private readonly Lazy<Exception?> _failure;
    private readonly Lazy<Exception?> _signedFailure;
    private readonly ILogger<SealCheck> _logger;

    /// <summary>Initializes a new instance of the <see cref="SealCheck"/> class.</summary>
    /// <param name="logger">The logger.</param>
    public SealCheck(ILogger<SealCheck> logger)
        : this(SealToThrowawayKey, SealSignedToThrowawayKey, logger)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="SealCheck"/> class, with its seals.</summary>
    /// <param name="seal">The version 1 seal to try: in the plugin, <see cref="SealToThrowawayKey"/>.</param>
    /// <param name="sealSigned">The version 2 seal to try: in the plugin, <see cref="SealSignedToThrowawayKey"/>.</param>
    /// <param name="logger">The logger.</param>
    internal SealCheck(Action seal, Action sealSigned, ILogger<SealCheck> logger)
    {
        _failure = new Lazy<Exception?>(() => Try(seal));
        _signedFailure = new Lazy<Exception?>(() => Try(sealSigned));
        _logger = logger;
    }

    /// <summary>Gets the blob versions the plugin offers on this server: version 2 only when it can seal it.</summary>
    public IReadOnlyList<int> BlobVersions => _signedFailure.Value is null ? Both : Version1Only;

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            if (_failure.Value is { } e)
            {
                if (IsLoadFailure(e))
                {
                    _logger.LogError(
                        "Finly can't seal notifications, so it will send none: BouncyCastle.Cryptography.dll didn't load ({Kind}). Reinstall the plugin, so that its folder holds every file of its zip.",
                        e.GetType().Name);
                }
                else
                {
                    _logger.LogError("Finly can't seal notifications, so it will send none: a test seal failed ({Kind})", e.GetType().Name);
                }
            }
            else if (_signedFailure.Value is { } signed)
            {
                _logger.LogError("Finly can't sign notifications, so it offers apps only the format without a signature: a test seal failed ({Kind})", signed.GetType().Name);
            }
        }
        catch
        {
            // Nothing a log can do stops the server.
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>Seals an empty message to a new random key, which nobody holds the private half of, and drops the blob.</summary>
    internal static void SealToThrowawayKey() => Blob.Seal(new byte[PushMessage.Size], ThrowawayKey());

    /// <summary>The same in version 2, with a new sender key that is dropped too.</summary>
    internal static void SealSignedToThrowawayKey() =>
        Blob.SealSigned(new byte[PushMessage.Size], ThrowawayKey(), SenderKey.New().PrivateKey);

    /// <summary>Tries a seal, and gives what it threw, or <c>null</c>.</summary>
    private static Exception? Try(Action seal)
    {
        try
        {
            seal();
            return null;
        }
        catch (Exception e)
        {
            return e;
        }
    }

    private static byte[] ThrowawayKey()
    {
        var key = new byte[PublicKeys.Length];
        do
        {
            RandomNumberGenerator.Fill(key);
        }
        while (!PublicKeys.IsUsable(key));

        return key;
    }

    /// <summary>Whether an exception says an assembly, or a type in it, didn't load.</summary>
    private static bool IsLoadFailure(Exception? e)
    {
        for (; e is not null; e = e.InnerException)
        {
            if (e is FileNotFoundException or FileLoadException or BadImageFormatException or TypeLoadException)
            {
                return true;
            }
        }

        return false;
    }
}
