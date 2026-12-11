using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Leaf.Sdk;
using Leaf.Sdk.Services;
using SkiaSharp;

namespace Leaf.Plugins.LeafCommons;

public static class AvatarSources
{
    public const string AgentAvatar = "agent-avatar";
    public const string Outfit = "outfit";
    /// <summary>An image the owner chose for the public side only (<c>custom_avatar_asset</c>).</summary>
    public const string Custom = "custom";

    public static bool IsValid(string? value) => value is AgentAvatar or Outfit or Custom;

    public static async Task<string?> ValidateAsync(
        string? value, IAvatarImageSource source, CancellationToken ct = default)
    {
        if (!IsValid(value)) return "invalid_avatar_source";
        return value == Outfit && !await source.IsOutfitsAvailableAsync(ct)
            ? "outfit_unavailable"
            : null;
    }

    /// <summary>
    /// The custom image an owner's settings save asks for. <c>null</c> keeps <paramref name="current"/>,
    /// an empty value clears it, anything else must be a local RedLeaf Asset of an image type.
    /// A value equal to the current one is not read again, so a later-deleted Asset does not block
    /// unrelated edits: the sync reports it instead.
    /// </summary>
    public static async Task<(string? AssetId, string? Error)> ResolveCustomAssetAsync(
        string? requested, string? current, string source, string agentEntityId,
        IAvatarImageSource images, CancellationToken ct = default)
    {
        string? assetId;
        if (requested is null) assetId = current;
        else if (string.IsNullOrWhiteSpace(requested)) assetId = null;
        else
        {
            assetId = RedLeafAvatarImageSource.AssetId(requested);
            if (assetId is null) return (null, "custom_avatar_asset_not_local");
            if (!string.Equals(assetId, current, StringComparison.Ordinal))
            {
                try { await images.ResolveAsync(Custom, agentEntityId, assetId, ct); }
                catch (AvatarSyncException error) { return (null, error.Reason); }
            }
        }
        return source == Custom && assetId is null ? (null, "custom_avatar_missing") : (assetId, null);
    }

    /// <summary>
    /// An Outfit marked nsfw, read as Nova's public self-context reads it: <c>true</c> or a string
    /// <c>bool.TryParse</c> accepts ("true", "True"). Such an outfit is never published as an avatar.
    /// </summary>
    public static bool IsNsfw(JsonObject data)
        => data["nsfw"] is JsonValue value
           && (value.TryGetValue<bool>(out var flag) ? flag
               : value.TryGetValue<string>(out var text) && bool.TryParse(text, out var parsed) && parsed);
}

public sealed class AvatarSyncException(string reason) : Exception(reason)
{
    public string Reason { get; } = reason;
}

/// <param name="FallbackReason">Set when the image is not the selected source's, e.g. <c>outfit_nsfw</c>
/// when the Agent avatar stands in for an nsfw outfit.</param>
public sealed record AvatarImage(
    byte[] Bytes,
    string ContentType,
    string? AssetId = null,
    string? SourceReference = null,
    string? FallbackReason = null);
public sealed record PreparedAvatar(byte[] Bytes, string ContentType, string ContentHash);
public sealed record AvatarUploadResult(string AvatarKey, string AvatarUrl, string ContentHash, bool Changed);
public sealed record AvatarSyncResult(bool Uploaded, string ContentHash, string? AvatarUrl = null);

public interface IAvatarImageSource
{
    Task<bool> IsOutfitsAvailableAsync(CancellationToken ct = default);
    /// <param name="customAssetId">The Agent's <c>custom_avatar_asset</c>: the image of the <c>custom</c>
    /// source, and the stand-in for an nsfw outfit when set.</param>
    Task<AvatarImage> ResolveAsync(string source, string agentEntityId, string? customAssetId = null,
        CancellationToken ct = default);
}

public interface IAvatarUploader
{
    Task<AvatarUploadResult> UploadAvatarAsync(byte[] bytes, string contentType, CancellationToken ct = default);
}

public sealed class RedLeafAvatarImageSource(IEntityStore entities, IAssets assets) : IAvatarImageSource
{
    public async Task<bool> IsOutfitsAvailableAsync(CancellationToken ct = default)
    {
        var plugin = await entities.GetBySlugAsync("plugin", "outfits", ct);
        var enabled = await entities.GetBySlugAsync("plugin-status", "enabled", ct);
        return plugin is not null && enabled is not null
            && String(plugin.Data, "status") == enabled.Id.ToString();
    }

    public async Task<AvatarImage> ResolveAsync(string source, string agentEntityId, string? customAssetId = null,
        CancellationToken ct = default)
    {
        if (!AvatarSources.IsValid(source)) throw new AvatarSyncException("invalid_avatar_source");
        var agent = await ResolveAgentAsync(agentEntityId, ct)
            ?? throw new AvatarSyncException("agent_not_found");
        string? assetValue;
        // The custom image never falls back to anything: missing or unreadable, the sync fails
        // and says why, and the relay keeps its previous avatar.
        if (source == AvatarSources.Custom) return await ReadCustomAsync(customAssetId, agent.Id.ToString(), ct);
        if (source == AvatarSources.Outfit)
        {
            if (!await IsOutfitsAvailableAsync(ct)) throw new AvatarSyncException("outfit_unavailable");
            // Match the Outfits read contract: the Agent's `outfit` field is the
            // current override, and that outfit entity's `asset` is the image.
            var outfitId = String(agent.Data, "outfit");
            if (string.IsNullOrWhiteSpace(outfitId)) throw new AvatarSyncException("outfit_not_selected");
            if (!Guid.TryParse(outfitId, out var parsed)) throw new AvatarSyncException("outfit_not_found");
            var outfit = await entities.GetAsync(parsed, ct);
            if (outfit?.TypeSlug != "outfit") throw new AvatarSyncException("outfit_not_found");
            var owner = String(outfit.Data, "agent");
            if (!string.Equals(owner, agent.Id.ToString(), StringComparison.OrdinalIgnoreCase))
                throw new AvatarSyncException("outfit_agent_mismatch");
            // An nsfw outfit is never read, let alone published: the custom image stands in when
            // the owner chose one (failing visibly if it is unreadable), else the Agent avatar, and
            // when there is none nothing is uploaded at all.
            if (AvatarSources.IsNsfw(outfit.Data))
            {
                if (!string.IsNullOrWhiteSpace(customAssetId))
                    return await ReadCustomAsync(customAssetId, agent.Id.ToString(), ct) with
                        { FallbackReason = "outfit_nsfw_custom" };
                try
                {
                    return await ReadAssetAsync(AvatarValue(agent.Data), agent.Id.ToString(), ct) with
                        { FallbackReason = "outfit_nsfw" };
                }
                catch (AvatarSyncException) { throw new AvatarSyncException("outfit_nsfw"); }
            }
            assetValue = String(outfit.Data, "asset");
            if (string.IsNullOrWhiteSpace(assetValue)) throw new AvatarSyncException("outfit_asset_missing");
            return await ReadAssetAsync(assetValue, outfit.Id.ToString(), ct);
        }
        assetValue = AvatarValue(agent.Data);
        return await ReadAssetAsync(assetValue, agent.Id.ToString(), ct);
    }

    private async Task<AvatarImage> ReadCustomAsync(string? customAssetId, string sourceReference, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(customAssetId)) throw new AvatarSyncException("custom_avatar_missing");
        try { return await ReadAssetAsync(customAssetId, sourceReference, ct); }
        catch (AvatarSyncException error) { throw new AvatarSyncException("custom_" + error.Reason); }
    }

    private async Task<AvatarImage> ReadAssetAsync(string? assetValue, string sourceReference, CancellationToken ct)
    {
        var assetId = AssetId(assetValue) ?? throw new AvatarSyncException("avatar_asset_not_local");
        var file = await assets.ReadAsync(assetId, ct) ?? throw new AvatarSyncException("avatar_asset_not_found");
        if (!file.ContentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
            throw new AvatarSyncException("avatar_asset_not_image");
        return new(file.Bytes, file.ContentType, assetId, sourceReference);
    }

    private async Task<LeafEntity?> ResolveAgentAsync(string value, CancellationToken ct)
    {
        LeafEntity? entity = Guid.TryParse(value, out var id)
            ? await entities.GetAsync(id, ct)
            : await entities.GetBySlugAsync(value, ct);
        return entity?.TypeSlug == "agent" ? entity : null;
    }

    private static string? AvatarValue(JsonObject data)
    {
        if (String(data, "avatar") is { } direct) return direct;
        if (data["avatar"] is not JsonObject avatar) return null;
        return String(avatar, "filename") ?? String(avatar, "url");
    }

    internal static string? AssetId(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var candidate = value.Trim();
        if (Uri.TryCreate(candidate, UriKind.Absolute, out var absolute))
        {
            if (!absolute.IsLoopback) return null;
            candidate = absolute.AbsolutePath;
        }
        const string prefix = "/api/assets/";
        if (candidate.StartsWith(prefix, StringComparison.Ordinal))
            candidate = Uri.UnescapeDataString(candidate[prefix.Length..]);
        else if (candidate.Contains('/', StringComparison.Ordinal) || candidate.Contains("\\", StringComparison.Ordinal)
                 || candidate.Contains("://", StringComparison.Ordinal))
            return null;
        // Decoded, an id is a single name: no separator, drive or parent segment may remain.
        return string.IsNullOrWhiteSpace(candidate) || candidate is "."
            || candidate.IndexOfAny(['/', '\\', ':']) >= 0 || candidate.Contains("..", StringComparison.Ordinal)
            ? null : candidate;
    }

    private static string? String(JsonObject data, string key)
        => data[key] is JsonValue value && value.TryGetValue<string>(out var result) ? result : null;
}

public sealed class AvatarImageProcessor
{
    public const int Dimension = 256;
    public const int MaximumBytes = 256 * 1024;
    private const int MaximumInputBytes = 20 * 1024 * 1024;

    public PreparedAvatar Prepare(AvatarImage input)
    {
        if (input.Bytes.Length == 0 || input.Bytes.Length > MaximumInputBytes)
            throw new AvatarSyncException("avatar_image_invalid");
        using var stream = new MemoryStream(input.Bytes, writable: false);
        using var bitmap = SKBitmap.Decode(stream) ?? throw new AvatarSyncException("avatar_image_invalid");
        if (bitmap.Width < 1 || bitmap.Height < 1 || bitmap.Width > 10_000 || bitmap.Height > 10_000)
            throw new AvatarSyncException("avatar_image_dimensions_invalid");
        using var resized = bitmap.Resize(new SKSizeI(Dimension, Dimension),
            new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear))
            ?? throw new AvatarSyncException("avatar_resize_failed");
        using var image = SKImage.FromBitmap(resized);
        for (var quality = 90; quality >= 30; quality -= 10)
        {
            using var encoded = image.Encode(SKEncodedImageFormat.Webp, quality)
                ?? throw new AvatarSyncException("avatar_encode_failed");
            var bytes = encoded.ToArray();
            if (bytes.Length <= MaximumBytes)
            {
                var hash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
                return new(bytes, "image/webp", hash);
            }
        }
        throw new AvatarSyncException("avatar_too_large");
    }
}

public sealed class AvatarSyncService(
    CommonsStateStore store,
    IAvatarImageSource source,
    AvatarImageProcessor processor,
    IAvatarUploader uploader,
    IPluginEvents events,
    ICommonsAudit audit) : IDisposable
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private IDisposable? subscription;

    public async Task StartAsync(CancellationToken stopping)
    {
        subscription = events.Subscribe("agent.avatar-changed", OnOutfitChangedAsync);
        stopping.Register(Dispose);
        await TrySyncAsync(stopping);
    }

    public async Task<AvatarSyncResult> SyncAsync(CommonsSettings? requested = null, CancellationToken ct = default)
    {
        await gate.WaitAsync(ct);
        CommonsSettings? settings = null;
        try
        {
            settings = requested ?? await store.GetSettingsAsync(ct);
            if (string.IsNullOrWhiteSpace(settings.Credential)) throw new AvatarSyncException("envoy_credential_missing");
            if (string.IsNullOrWhiteSpace(settings.AgentEntityId)) throw new AvatarSyncException("agent_not_configured");
            var image = await source.ResolveAsync(settings.AvatarSource, settings.AgentEntityId, ct: ct);
            var prepared = processor.Prepare(image);
            if (string.Equals(prepared.ContentHash, settings.AvatarContentHash, StringComparison.Ordinal))
            {
                await SaveOutcomeAsync(settings, "current", image.FallbackReason, image.AssetId, ct);
                return new(false, prepared.ContentHash);
            }
            var uploaded = await uploader.UploadAvatarAsync(prepared.Bytes, prepared.ContentType, ct);
            if (!string.Equals(uploaded.ContentHash, prepared.ContentHash, StringComparison.Ordinal))
                throw new AvatarSyncException("relay_avatar_hash_mismatch");
            await store.SaveSettingsAsync(settings with
            {
                Avatar = uploaded.AvatarKey,
                AvatarContentHash = prepared.ContentHash,
                AvatarSyncStatus = "synced",
                AvatarSyncReason = image.FallbackReason,
                AvatarResolvedAssetId = image.AssetId,
                AvatarSyncedAt = DateTimeOffset.UtcNow,
            }, ct);
            await audit.RecordAsync("avatar_synced", new Dictionary<string, object?>
            {
                ["source"] = settings.AvatarSource,
                ["agent_entity_id"] = settings.AgentEntityId,
                ["source_reference"] = image.SourceReference,
                ["asset_id"] = image.AssetId,
                ["content_hash"] = prepared.ContentHash,
                ["changed"] = uploaded.Changed,
                ["fallback_reason"] = image.FallbackReason,
            }, ct);
            return new(true, prepared.ContentHash, uploaded.AvatarUrl);
        }
        catch (AvatarSyncException error)
        {
            await RecordFailureAsync(settings, error.Reason);
            throw;
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            await RecordFailureAsync(settings, "unexpected_error");
            throw;
        }
        finally { gate.Release(); }
    }

    public Task<bool> IsOutfitsAvailableAsync(CancellationToken ct = default)
        => source.IsOutfitsAvailableAsync(ct);

    private async Task OnOutfitChangedAsync(PluginEvent evt)
    {
        if (evt.SourcePlugin != "outfits") return;
        var settings = await store.GetSettingsAsync();
        if (settings.AvatarSource != AvatarSources.Outfit) return;
        var changedAgent = evt.Payload["agentId"]?.GetValue<string>();
        if (!string.Equals(changedAgent, settings.AgentEntityId, StringComparison.OrdinalIgnoreCase)) return;
        await TrySyncAsync(CancellationToken.None);
    }

    private async Task TrySyncAsync(CancellationToken ct)
    {
        try { await SyncAsync(ct: ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch { }
    }

    private async Task SaveOutcomeAsync(
        CommonsSettings settings, string status, string? reason, string? assetId, CancellationToken ct)
    {
        await store.SaveSettingsAsync(settings with
        {
            AvatarSyncStatus = status,
            AvatarSyncReason = reason,
            AvatarResolvedAssetId = assetId,
            AvatarSyncedAt = DateTimeOffset.UtcNow,
        }, ct);
    }

    private async Task RecordFailureAsync(CommonsSettings? settings, string reason)
    {
        if (settings is not null)
        {
            try { await SaveOutcomeAsync(settings, "failed", reason, null, CancellationToken.None); }
            catch { /* The audit remains mandatory even if status persistence fails. */ }
        }
        try
        {
            await audit.RecordAsync("avatar_sync_failed", new Dictionary<string, object?>
            {
                ["source"] = settings?.AvatarSource,
                ["agent_entity_id"] = settings?.AgentEntityId,
                ["reason"] = reason,
            }, CancellationToken.None);
        }
        catch
        {
            // Do not replace the resolution exception with a secondary audit-write failure.
        }
    }

    public void Dispose()
    {
        subscription?.Dispose();
        subscription = null;
        gate.Dispose();
    }
}
