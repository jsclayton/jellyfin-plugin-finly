using System.Reflection;
using System.Runtime.Loader;
using Jellyfin.Plugin.Finly.Sending;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Finly.Tests;

/// <summary>The seal the plugin tries at start-up, so that a plugin that can't seal says so once.</summary>
public sealed class SealCheckTests
{
    private readonly RecordingLogger<SealCheck> _logger = new();

    [Fact]
    public async Task SealThatWorksLogsNothing()
    {
        await new SealCheck(_logger).StartAsync(CancellationToken.None);

        Assert.Empty(_logger.Entries);
    }

    [Fact]
    public async Task BouncyCastleThatDoesntLoadLogsOneClearError()
    {
        var check = new SealCheck(
            () => throw new FileNotFoundException("Could not load file or assembly 'BouncyCastle.Cryptography, Version=2.0.0.0'."),
            _logger);

        var start = check.StartAsync(CancellationToken.None);

        Assert.True(start.IsCompletedSuccessfully);
        var entry = Assert.Single(_logger.Entries);
        Assert.Equal(LogLevel.Error, entry.Level);
        Assert.Contains("BouncyCastle.Cryptography.dll didn't load", entry.Message, StringComparison.Ordinal);
        await check.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task TypeThatDoesntLoadInsideAnotherExceptionIsALoadFailureToo()
    {
        var check = new SealCheck(() => throw new TypeInitializationException("Hpke", new TypeLoadException()), _logger);

        await check.StartAsync(CancellationToken.None);

        var entry = Assert.Single(_logger.Entries);
        Assert.Equal(LogLevel.Error, entry.Level);
        Assert.Contains("BouncyCastle.Cryptography.dll didn't load", entry.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SealThatFailsOtherwiseLogsOneErrorAndNeverStopsTheServer()
    {
        var check = new SealCheck(() => throw new InvalidOperationException(), _logger);

        var start = check.StartAsync(CancellationToken.None);

        Assert.True(start.IsCompletedSuccessfully);
        var entry = Assert.Single(_logger.Entries);
        Assert.Equal(LogLevel.Error, entry.Level);
        Assert.Contains("a test seal failed", entry.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LoggerThatThrowsNeverStopsTheServer()
    {
        var check = new SealCheck(() => throw new FileNotFoundException(), new ThrowingLogger());

        await check.StartAsync(CancellationToken.None);
    }

    [Fact]
    public async Task PluginLoadedWithoutBouncyCastleLogsOneClearError()
    {
        // The plugin's own assembly, in a load context that can't find BouncyCastle, as on a server whose plugin folder
        // lacks it. Everything else comes from the tests' own context.
        var context = new WithoutBouncyCastle();
        try
        {
            var plugin = context.LoadFromAssemblyPath(typeof(SealCheck).Assembly.Location);
            var type = plugin.GetType(typeof(SealCheck).FullName!, throwOnError: true)!;
            var logger = Activator.CreateInstance(typeof(RecordingLogger<>).MakeGenericType(type))!;
            var check = Activator.CreateInstance(type, logger)!;

            var start = (Task)type.GetMethod(nameof(SealCheck.StartAsync))!.Invoke(check, new object[] { CancellationToken.None })!;
            await start;

            var entries = (System.Collections.IList)logger.GetType().GetProperty("Entries")!.GetValue(logger)!;
            var entry = ((LogLevel Level, string Message, Exception? Exception))Assert.Single(entries)!;
            Assert.Equal(LogLevel.Error, entry.Level);
            Assert.Contains("BouncyCastle.Cryptography.dll didn't load", entry.Message, StringComparison.Ordinal);
            Assert.True(context.Refused > 0);
        }
        finally
        {
            context.Unload();
        }
    }

    [Fact]
    public void ThrowawaySealRuns()
    {
        SealCheck.SealToThrowawayKey();
    }

    /// <summary>A load context that holds the plugin's assembly, and fails to load BouncyCastle.</summary>
    private sealed class WithoutBouncyCastle : AssemblyLoadContext
    {
        public WithoutBouncyCastle()
            : base(isCollectible: true)
        {
        }

        public int Refused { get; private set; }

        protected override Assembly? Load(AssemblyName name)
        {
            if (name.Name == "BouncyCastle.Cryptography")
            {
                // Returning null would fall back to the tests' context, which has it. Fail as a missing file does.
                Refused++;
                throw new FileNotFoundException($"Could not load file or assembly '{name.FullName}'.", name.Name);
            }

            // Everything else falls back to the tests' context.
            return null;
        }
    }

    private sealed class ThrowingLogger : ILogger<SealCheck>
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            throw new InvalidOperationException("the log is broken");
    }
}
