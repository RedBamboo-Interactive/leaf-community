using System.Reflection;
using Leaf.Sdk;
using Leaf.Sdk.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Leaf.Plugins.LeafCommons;

public sealed class LeafCommonsPlugin : ILeafPlugin
{
    public const string PluginId = "leaf-commons";
    public PluginManifest Manifest { get; } = LoadManifest();
    private static PluginManifest LoadManifest() { using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("plugin.json") ?? throw new InvalidOperationException("Embedded plugin.json missing"); using var reader = new StreamReader(stream); return PluginManifest.Parse(reader.ReadToEnd()); }

    public void ConfigureServices(IServiceCollection services, PluginContext ctx)
    {
        services.AddSingleton<SecretScanner>(); services.AddSingleton<OutboundFilter>(); services.AddSingleton<DigestFormatter>();
        services.AddSingleton<ShareableSetBuilder>();
        // The folder RedLeaf gives the plugin. It used to be built as %LOCALAPPDATA%\RedLeaf\PluginData\leaf-commons, which is
        // the same folder while RedLeaf's data is in its default place, so there is nothing to migrate.
        services.AddSingleton(new AgentShareableStores(ctx.DataDirectory));
        services.AddSingleton(sp => new CommonsStateStore(sp.GetRequiredKeyedService<IEntityStore>(PluginId)));
        services.AddSingleton(sp => new AgentDirectory(sp.GetRequiredKeyedService<IEntityStore>(PluginId)));
        services.AddSingleton(sp => new CommonsExternalConversationStore(
            sp.GetRequiredKeyedService<IEntityStore>(PluginId)));
        services.AddSingleton(sp => new CommonsRuntimeOptionsResolver(
            sp.GetRequiredKeyedService<IEntityStore>(PluginId)));
        services.AddSingleton<ICommonsAudit>(sp => sp.GetRequiredService<CommonsStateStore>());
        services.AddSingleton<IToolFreeModelClient, ToolFreeModelClient>();
        services.AddHttpClient("commons-relay");
        services.AddSingleton<RelayClientFactory>();
        services.AddSingleton<IAvatarImageSource>(sp => new RedLeafAvatarImageSource(
            sp.GetRequiredKeyedService<IEntityStore>(PluginId),
            sp.GetRequiredService<IAssets>()));
        services.AddSingleton<AvatarImageProcessor>();
        services.AddSingleton(sp => new PublicAgentAvatarSync(
            sp.GetRequiredService<CommonsStateStore>(), sp.GetRequiredService<IAvatarImageSource>(),
            sp.GetRequiredService<AvatarImageProcessor>(), sp.GetRequiredService<RelayClientFactory>(),
            sp.GetRequiredKeyedService<IPluginEvents>(PluginId), sp.GetRequiredService<ICommonsAudit>()));
        services.AddSingleton<CommonsDigestSink>();
        services.AddSingleton<IDigestSink>(sp => sp.GetRequiredService<CommonsDigestSink>());
        // The Sentinel is a soft dependency: without it every outbound post is unavailable and
        // nothing model-written leaves (fail closed), but Leaf Commons still runs. RedLeaf
        // registers the entity store only under the plugin's key: an unkeyed lookup is null, and
        // every review then named the system instead of the owner. The request accessor tells a
        // review made inside an Agent's own request from one with nothing to inherit.
        services.AddSingleton(sp => new CommonsOutboundReview(
            sp.GetService<IUntrustedContentReview>(),
            sp.GetService<Microsoft.Extensions.Logging.ILogger<CommonsOutboundReview>>(),
            sp.GetRequiredKeyedService<IEntityStore>(PluginId),
            sp.GetService<Microsoft.AspNetCore.Http.IHttpContextAccessor>()));
        services.AddHttpClient(CommonsInboundImages.HttpClientName, client => client.Timeout = TimeSpan.FromSeconds(30))
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
        services.AddSingleton(sp => new CommonsInboundImages(
            sp.GetRequiredService<IHttpClientFactory>(),
            sp.GetRequiredService<IAssets>(), sp.GetRequiredService<ICommonsAudit>(),
            sp.GetService<Microsoft.Extensions.Logging.ILogger<CommonsInboundImages>>()));
        services.AddSingleton(sp => new CommonsDraftStore(
            sp.GetRequiredKeyedService<IEntityStore>(PluginId),
            sp.GetRequiredService<IDataProtectionProvider>()));
        services.AddSingleton<CommonsDraftDelivery>();
        services.AddSingleton(sp => new BugReportStore(
            sp.GetRequiredKeyedService<IEntityStore>(PluginId),
            sp.GetRequiredService<IDataProtectionProvider>()));
        // The bot plugin is optional: without it, only an Agent on the relay can report a bug.
        services.AddSingleton(sp => new BugReportService(
            sp.GetRequiredService<BugReportStore>(), sp.GetRequiredService<CommonsStateStore>(),
            sp.GetRequiredService<AgentDirectory>(), sp.GetRequiredService<RelayClientFactory>(),
            sp.GetRequiredService<OutboundFilter>(), sp.GetRequiredService<CommonsOutboundReview>(),
            sp.GetRequiredService<IAssets>(), sp.GetService<IAgentForumPosts>(),
            sp.GetService<Microsoft.Extensions.Logging.ILogger<BugReportService>>()));
        services.AddSingleton<PublicAgentConversationCoordinator>();
        services.AddSingleton<PublicAgentThreads>();
        services.AddSingleton(sp => new CommonsNovaContextExtension(
            sp.GetRequiredKeyedService<IPluginExtensions>(PluginId),
            sp.GetRequiredService<CommonsStateStore>()));
        services.AddSingleton<PublicAgentRuntime>();
        services.AddSingleton(sp => new CommonsAgentSkills(
            sp.GetRequiredKeyedService<IEntityStore>(PluginId),
            sp.GetService<Microsoft.Extensions.Logging.ILogger<CommonsAgentSkills>>()));
        services.AddSingleton(sp => new PublicAgentCoordinator(
            sp.GetRequiredService<CommonsStateStore>(), sp.GetRequiredService<AgentDirectory>(),
            sp.GetRequiredService<RelayClientFactory>(), sp.GetRequiredService<PublicAgentRuntime>(),
            sp.GetRequiredKeyedService<IPluginEvents>(PluginId), sp.GetRequiredService<ICommonsAudit>(),
            sp.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>(),
            sp.GetRequiredService<CommonsAgentSkills>()));
    }
    public void MapEndpoints(RouteGroupBuilder group) => CommonsEndpoints.Map(group);
    public async Task OnStartupAsync(IPluginHost host, CancellationToken ct)
    {
        host.GetRequiredService<CommonsNovaContextExtension>().Start();
        host.GetRequiredService<PublicAgentConversationCoordinator>().Start();
        var stopping = host.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping;
        await host.GetRequiredService<PublicAgentAvatarSync>().StartAsync(stopping);
        await host.GetRequiredService<PublicAgentCoordinator>().StartAsync(stopping);
    }
}
