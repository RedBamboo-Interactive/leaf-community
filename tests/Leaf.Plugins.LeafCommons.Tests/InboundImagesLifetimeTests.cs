using System.Diagnostics;
using System.Net;
using System.Runtime.CompilerServices;
using Leaf.Sdk;
using Leaf.Sdk.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Leaf.Plugins.LeafCommons.Tests;

/// <summary>
/// RedLeaf restarts its host in place, so a disposed container must become collectable.
/// <c>DefaultHttpClientFactory</c> is not disposed with its container: its cleanup timer runs for
/// as long as an expired handler is still referenced. A client kept by a singleton of the same
/// container therefore roots the whole host from the static timer queue, for ever.
/// </summary>
public sealed class InboundImagesLifetimeTests
{
    /// <summary>The factory looks at expired handlers every ten seconds; this allows several looks.</summary>
    private static readonly TimeSpan CollectionBudget = TimeSpan.FromSeconds(45);

    [Fact]
    public async Task A_disposed_container_that_downloaded_an_image_is_collected()
    {
        var provider = DownloadThenDispose();

        var waited = Stopwatch.StartNew();
        while (IsAliveAfterFullCollection(provider) && waited.Elapsed < CollectionBudget)
            await Task.Delay(500);

        Assert.False(IsAliveAfterFullCollection(provider),
            $"The disposed service provider is still reachable after {waited.Elapsed.TotalSeconds:0} s.");
    }

    /// <summary>Every strong reference to the container lives and dies in here.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference DownloadThenDispose()
        => Task.Run(DownloadThenDisposeAsync).GetAwaiter().GetResult();

    private static async Task<WeakReference> DownloadThenDisposeAsync()
    {
        var expired = new HandlerExpiry(CommonsInboundImages.HttpClientName);
        var plugin = new LeafCommonsPlugin();
        var services = new ServiceCollection();
        services.AddLogging(logging => logging.SetMinimumLevel(LogLevel.Debug).AddProvider(expired));
        plugin.ConfigureServices(services, new PluginContext
        {
            Manifest = plugin.Manifest,
            PluginDirectory = Path.GetTempPath(),
            DevMode = true,
            DataDirectory = Path.GetTempPath(),
        });
        // What the kernel provides to the image path, in memory.
        services.AddKeyedSingleton<IEntityStore>(LeafCommonsPlugin.PluginId, new MemoryEntityStore());
        services.AddSingleton<IAssets>(new MemoryAssets());
        // The plugin's own named client, with the network replaced and the shortest lifetime allowed.
        services.AddHttpClient(CommonsInboundImages.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(() => new NotFoundHandler());
        services.Configure<HttpClientFactoryOptions>(CommonsInboundImages.HttpClientName,
            options => options.HandlerLifetime = TimeSpan.FromSeconds(1));

        var provider = services.BuildServiceProvider();
        await using (provider)
        {
            var result = await provider.GetRequiredService<CommonsInboundImages>().ResolveAsync(
                "agent", "request",
                [new("1", "shot.png", "image/png", 100, "https://cdn.discordapp.com/shot.png")], 0);
            Assert.Equal(1, result.Omitted);
            Assert.Equal("image_fetch_failed", Assert.Single(await provider
                .GetRequiredService<CommonsStateStore>().ListAuditsAsync()).Metadata["reason"]!.GetValue<string>());
            await expired.Task.WaitAsync(TimeSpan.FromSeconds(30));
        }
        return new WeakReference(provider);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool IsAliveAfterFullCollection(WeakReference reference)
    {
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true);
        return reference.IsAlive;
    }

    private sealed class NotFoundHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
    }

    /// <summary>Completes when the factory logs that the named client's handler has expired.</summary>
    private sealed class HandlerExpiry(string clientName) : ILoggerProvider, ILogger
    {
        private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Task => completion.Task;

        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (eventId.Name == "HandlerExpired"
                && formatter(state, exception).Contains(clientName, StringComparison.Ordinal))
                completion.TrySetResult();
        }

        public void Dispose() { }
    }
}
