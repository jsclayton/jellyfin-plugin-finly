using System.Security.Cryptography;
using Jellyfin.Plugin.Finly.Subscriptions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Finly.Sending;

/// <summary>
/// At start-up, seals one empty message to a throwaway key and drops the blob, so that a plugin that can't seal says so
/// in the log once, rather than only when a new title arrives.
/// </summary>
/// <remarks>
/// Sealing needs <c>BouncyCastle.Cryptography.dll</c>, which the plugin ships and the server loads only at the first
/// seal. If it is missing or doesn't load, every delivery would be dropped with a warning. This check logs one clear
/// error instead. It changes nothing else, sends nothing, and never stops the server: it catches everything, in a
/// method that names no BouncyCastle type.
/// </remarks>
public sealed class SealCheck : IHostedService
{
    private readonly Action _seal;
    private readonly ILogger<SealCheck> _logger;

    /// <summary>Initializes a new instance of the <see cref="SealCheck"/> class.</summary>
    /// <param name="logger">The logger.</param>
    public SealCheck(ILogger<SealCheck> logger)
        : this(SealToThrowawayKey, logger)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="SealCheck"/> class, with its seal.</summary>
    /// <param name="seal">The seal to try: in the plugin, <see cref="SealToThrowawayKey"/>.</param>
    /// <param name="logger">The logger.</param>
    internal SealCheck(Action seal, ILogger<SealCheck> logger)
    {
        _seal = seal;
        _logger = logger;
    }

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            _seal();
        }
        catch (Exception e)
        {
            try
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
            catch
            {
                // Nothing a log can do stops the server.
            }
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>Seals an empty message to a new random key, which nobody holds the private half of, and drops the blob.</summary>
    internal static void SealToThrowawayKey()
    {
        var key = new byte[PublicKeys.Length];
        do
        {
            RandomNumberGenerator.Fill(key);
        }
        while (!PublicKeys.IsUsable(key));

        Blob.Seal(new byte[PushMessage.Size], key);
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
