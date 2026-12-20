using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Leaf.Plugins.LeafCommons;
using Leaf.Sdk;
using Leaf.Sdk.Services;
using SkiaSharp;
using Xunit;

namespace Leaf.Plugins.LeafCommons.Tests;

/// <summary>A custom image chosen for the public side only: published as chosen, never silently replaced.</summary>
public sealed class AvatarCustomTests
{
    private const string AgentId = "a7b059ac-f678-8b58-819b-1bcf3acb22db";
    private static readonly Guid OutfitId = Guid.Parse("d0da69ca-8d2a-4a6d-8110-1e77fe7bf2dc");
    private const string AgentAsset = "c70791db-dd7f-4ed1-beab-6ac2f891af50.png";
    private const string OutfitAsset = "8b4771d3-16e6-4371-9ae9-5812439bc8df.png";
    private const string CustomAsset = "5d0e4f1a-3b8c-4c55-9a52-0f2b7f6c1e11.png";
    private const string TextAsset = "f1e2d3c4-b5a6-4978-8a9b-0c1d2e3f4a5b.txt";

    [Fact]
    public async Task The_custom_source_publishes_the_chosen_image_and_not_the_Agent_avatar()
    {
        var world = await WorldAsync();
        var (store, relay, audit, sync) = await PublicSyncAsync(world, AvatarSources.Custom, CustomAsset);

        Assert.True((await sync.SyncAsync(AgentId)).Uploaded);

        Assert.Equal([Processed(world.CustomImage)], relay.Uploads.Select(Sha));
        Assert.DoesNotContain(AgentAsset, world.Assets.Reads);
        var settings = (await store.GetPublicAgentAsync(AgentId))!;
        Assert.Equal(("synced", (string?)null, (string?)CustomAsset),
            (settings.AvatarSyncStatus, settings.AvatarSyncReason, settings.AvatarResolvedAssetId));
        Assert.Contains(audit.Events, item => item.Name == "avatar_synced"
            && Equals(item.Data["source"], AvatarSources.Custom) && Equals(item.Data["asset_id"], CustomAsset));
    }

    [Theory]
    [InlineData(null, "custom_avatar_missing")]
    [InlineData("0b7f0000-0000-4000-8000-000000000000.png", "custom_avatar_asset_not_found")]
    [InlineData(TextAsset, "custom_avatar_asset_not_image")]
    public async Task A_missing_or_unreadable_custom_image_fails_visibly_and_uploads_nothing(string? asset, string reason)
    {
        var world = await WorldAsync();
        var (store, relay, audit, sync) = await PublicSyncAsync(world, AvatarSources.Custom, asset);
        await store.SavePublicAgentAsync((await store.GetPublicAgentAsync(AgentId))! with
            { Avatar = "envoys/test/previous.webp", AvatarContentHash = "previous" });

        var failure = await Assert.ThrowsAsync<AvatarSyncException>(() => sync.SyncAsync(AgentId));

        Assert.Equal(reason, failure.Reason);
        Assert.Empty(relay.Uploads);
        // Neither the outfit nor the Agent avatar stands in for it.
        Assert.DoesNotContain(AgentAsset, world.Assets.Reads);
        Assert.DoesNotContain(OutfitAsset, world.Assets.Reads);
        var settings = (await store.GetPublicAgentAsync(AgentId))!;
        Assert.Equal(("failed", (string?)reason), (settings.AvatarSyncStatus, settings.AvatarSyncReason));
        Assert.Contains(audit.Events, item => item.Name == "avatar_sync_failed" && Equals(item.Data["reason"], reason));
    }

    [Fact]
    public async Task Settings_accept_only_a_local_image_Asset()
    {
        var world = await WorldAsync();

        Assert.Equal((CustomAsset, (string?)null), await Custom($"/api/assets/{CustomAsset}", null));
        Assert.Equal((CustomAsset, (string?)null), await Custom($"http://127.0.0.1:18804/api/assets/{CustomAsset}", null));
        Assert.Equal((null, "custom_avatar_asset_not_image"), await Custom(TextAsset, null));
        Assert.Equal((null, "custom_avatar_asset_not_found"), await Custom("missing.png", null));
        Assert.Equal((null, "custom_avatar_asset_not_local"), await Custom("https://example.com/me.png", null));
        Assert.Equal((null, "custom_avatar_asset_not_local"), await Custom("/api/assets/..%2F..%2Fx", null));
        Assert.Equal((null, "custom_avatar_asset_not_local"), await Custom("/api/assets/a/../../x", null));
        Assert.Equal((null, "custom_avatar_asset_not_local"), await Custom("/api/assets/C%3A%5Cx.png", null));
        Assert.Equal((null, "custom_avatar_missing"), await Custom("", CustomAsset));
        Assert.Equal((null, "custom_avatar_missing"), await Custom(null, null));

        // Left out, the saved image is kept without being read again; emptied, it is cleared.
        world.Assets.Reads.Clear();
        Assert.Equal(("kept.png", (string?)null), await Custom(null, "kept.png"));
        Assert.Empty(world.Assets.Reads);
        Assert.Equal((null, (string?)null), await AvatarSources.ResolveCustomAssetAsync(
            " ", CustomAsset, AvatarSources.AgentAvatar, AgentId, world.Source));

        Task<(string?, string?)> Custom(string? requested, string? current)
            => AvatarSources.ResolveCustomAssetAsync(requested, current, AvatarSources.Custom, AgentId, world.Source);
    }

    [Fact]
    public async Task An_nsfw_outfit_publishes_the_Agent_avatar_without_reading_the_custom_image()
    {
        var world = await WorldAsync(nsfw: true);
        var (store, relay, _, sync) = await PublicSyncAsync(world, AvatarSources.Outfit, CustomAsset);

        Assert.True((await sync.SyncAsync(AgentId)).Uploaded);

        Assert.Equal([Processed(Png(SKColors.White))], relay.Uploads.Select(Sha));
        Assert.Equal([AgentAsset], world.Assets.Reads);
        var settings = (await store.GetPublicAgentAsync(AgentId))!;
        Assert.Equal("outfit_nsfw", settings.AvatarSyncReason);
        Assert.Equal(AgentAsset, settings.AvatarResolvedAssetId);
    }

    [Fact]
    public async Task An_nsfw_outfit_without_an_Agent_avatar_uploads_nothing()
    {
        var world = await WorldAsync(nsfw: true, agentAvatar: false);
        var (_, relay, _, sync) = await PublicSyncAsync(world, AvatarSources.Outfit, CustomAsset);

        var failure = await Assert.ThrowsAsync<AvatarSyncException>(() => sync.SyncAsync(AgentId));

        Assert.Equal("outfit_nsfw", failure.Reason);
        Assert.Empty(relay.Uploads);
        Assert.DoesNotContain(CustomAsset, world.Assets.Reads);
        Assert.DoesNotContain(OutfitAsset, world.Assets.Reads);
    }

    [Fact]
    public async Task The_outfit_source_while_Outfits_is_off_fails_as_outfit_unavailable_and_reads_nothing()
    {
        var world = await WorldAsync(nsfw: false, outfitsEnabled: false);

        var failure = await Assert.ThrowsAsync<AvatarSyncException>(
            () => world.Source.ResolveAsync(AvatarSources.Outfit, AgentId, CustomAsset));

        Assert.Equal("outfit_unavailable", failure.Reason);
        Assert.Empty(world.Assets.Reads);
    }

    [Fact]
    public async Task A_safe_outfit_ignores_the_custom_image()
    {
        var world = await WorldAsync(nsfw: false);

        var resolved = await world.Source.ResolveAsync(AvatarSources.Outfit, AgentId, CustomAsset);

        Assert.Equal(OutfitAsset, resolved.AssetId);
        Assert.Null(resolved.FallbackReason);
    }

    [Fact]
    public async Task An_unknown_source_is_kept_as_written_and_publishes_nothing()
    {
        var world = await WorldAsync();
        // A source written by a newer version, read by this one.
        var (store, relay, audit, sync) = await PublicSyncAsync(world, "future-source", CustomAsset);

        var reread = (await store.GetPublicAgentAsync(AgentId))!;
        Assert.Equal("future-source", reread.AvatarSource);
        var failure = await Assert.ThrowsAsync<AvatarSyncException>(() => sync.SyncAsync(AgentId));

        Assert.Equal("invalid_avatar_source", failure.Reason);
        Assert.Empty(relay.Uploads);
        Assert.Empty(world.Assets.Reads);
        var entity = (await world.Entities.GetBySlugAsync("leaf-commons-public-agent", "agent-" + Guid.Parse(AgentId).ToString("N")))!;
        Assert.Equal("future-source", entity.Data["avatar_source"]!.GetValue<string>());
        Assert.Equal(CustomAsset, entity.Data["custom_avatar_asset"]!.GetValue<string>());
        var settings = (await store.GetPublicAgentAsync(AgentId))!;
        Assert.Equal(("failed", (string?)"invalid_avatar_source"), (settings.AvatarSyncStatus, settings.AvatarSyncReason));
    }

    [Fact]
    public async Task The_custom_source_and_image_are_saved_and_read_back()
    {
        var entities = new MemoryEntityStore();
        var store = new CommonsStateStore(entities);
        await store.SavePublicAgentAsync(new(null, AgentId, "Nova", true, "credential-one", "active", null,
            ConversationSwitches.Default, [], AvatarSources.Custom, CustomAvatarAsset: CustomAsset));

        var reread = (await new CommonsStateStore(entities).GetPublicAgentAsync(AgentId))!;
        Assert.Equal((AvatarSources.Custom, (string?)CustomAsset), (reread.AvatarSource, reread.CustomAvatarAsset));
        var entity = (await entities.GetBySlugAsync("leaf-commons-public-agent", "agent-" + Guid.Parse(AgentId).ToString("N")))!;
        Assert.Equal("custom", entity.Data["avatar_source"]!.GetValue<string>());
        Assert.Equal(CustomAsset, entity.Data["custom_avatar_asset"]!.GetValue<string>());
        var projected = JsonSerializer.SerializeToNode(reread.Public("Camille"))!;
        Assert.Equal(CustomAsset, projected["customAvatarAsset"]!.GetValue<string>());

        // Switching sources keeps the chosen image for later.
        await store.SavePublicAgentAsync(reread with { AvatarSource = AvatarSources.Outfit });
        Assert.Equal(CustomAsset, (await store.GetPublicAgentAsync(AgentId))!.CustomAvatarAsset);
    }

    private sealed record CustomWorld(MemoryEntityStore Entities, RecordingAssets Assets,
        RedLeafAvatarImageSource Source, byte[] CustomImage);

    private static async Task<CustomWorld> WorldAsync(bool? nsfw = null, bool agentAvatar = true, bool outfitsEnabled = true)
    {
        var entities = new MemoryEntityStore();
        var enabled = await entities.UpsertBySlugAsync("plugin-status", "enabled", "Enabled");
        await entities.UpsertBySlugAsync("plugin", "outfits", "Outfits",
            new JsonObject { ["status"] = outfitsEnabled ? enabled.Id.ToString() : Guid.NewGuid().ToString() });
        var agent = new JsonObject { ["outfit"] = OutfitId.ToString() };
        if (agentAvatar) agent["avatar"] = $"/api/assets/{AgentAsset}";
        entities.Seed(Guid.Parse(AgentId), "agent", "Nova", "nova", agent);
        var outfit = new JsonObject { ["agent"] = AgentId, ["asset"] = $"/api/assets/{OutfitAsset}" };
        if (nsfw is { } flag) outfit["nsfw"] = flag;
        entities.Seed(OutfitId, "outfit", "Evening outfit", "evening-outfit", outfit);
        var customImage = Png(SKColors.Orange);
        var assets = new RecordingAssets(new Dictionary<string, AssetFile>
        {
            [AgentAsset] = new(Png(SKColors.White), "image/png"),
            [OutfitAsset] = new(Png(SKColors.Green), "image/png"),
            [CustomAsset] = new(customImage, "image/png"),
            [TextAsset] = new("not an image"u8.ToArray(), "text/plain"),
        });
        return new(entities, assets, new RedLeafAvatarImageSource(entities, assets), customImage);
    }

    private static async Task<(CommonsStateStore, AvatarRelay, MemoryAudit, PublicAgentAvatarSync)>
        PublicSyncAsync(CustomWorld world, string source, string? customAsset)
    {
        var store = new CommonsStateStore(world.Entities);
        await store.SaveOwnerSettingsAsync(new(null, "https://relay.example", "Camille", [], [], [], "owner-1"));
        var relay = new AvatarRelay();
        var audit = new MemoryAudit();
        var sync = new PublicAgentAvatarSync(store, world.Source, new AvatarImageProcessor(),
            new RelayClientFactory(new FixedHttpClientFactory(relay), store), new NullPluginEvents(), audit);
        await store.SavePublicAgentAsync(new(null, AgentId, "Nova", true, "credential-one", "active", null,
            ConversationSwitches.Default, [], source, CustomAvatarAsset: customAsset));
        return (store, relay, audit, sync);
    }

    private static string Processed(byte[] source)
        => new AvatarImageProcessor().Prepare(new(source, "image/png")).ContentHash;

    private static string Sha(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static byte[] Png(SKColor color)
    {
        using var bitmap = new SKBitmap(64, 64);
        bitmap.Erase(color);
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    private sealed class RecordingAssets(IReadOnlyDictionary<string, AssetFile> files) : IAssets
    {
        public List<string> Reads { get; } = [];
        public Task<AssetFile?> ReadAsync(string assetId, CancellationToken ct = default)
        {
            Reads.Add(assetId);
            return Task.FromResult(files.GetValueOrDefault(assetId));
        }
        public Task<AssetRef> UploadAsync(Stream content, string fileName, string? contentType = null, CancellationToken ct = default)
            => throw new NotSupportedException();
        public string GetUrl(string assetId) => $"/api/assets/{assetId}";
    }

    /// <summary>The relay's <c>PUT /v1/envoy/avatar</c>, keeping each upload.</summary>
    private sealed class AvatarRelay : HttpMessageHandler
    {
        public List<byte[]> Uploads { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal("PUT /v1/envoy/avatar", $"{request.Method} {request.RequestUri!.AbsolutePath}");
            var bytes = await request.Content!.ReadAsByteArrayAsync(ct);
            Uploads.Add(bytes);
            var hash = Sha(bytes);
            return new(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new
                {
                    avatarKey = $"envoys/test/avatar-{hash}.webp", avatarUrl = $"https://relay.example/{hash}",
                    contentHash = hash, changed = true,
                })),
            };
        }
    }
}
