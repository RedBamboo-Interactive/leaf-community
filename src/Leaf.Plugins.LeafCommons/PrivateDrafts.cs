using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using Leaf.Sdk;
using Leaf.Sdk.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

namespace Leaf.Plugins.LeafCommons;

public sealed record CommonsDraft(
    string OwnerId, string AgentId, string Kind, string Target, string? Title, string Content,
    string[] Addresses, string Reason, string OperationId, string? EnvoyId,
    CommonsDraftPart[] Parts, string? BindingId = null, long? Generation = null,
    string? SessionId = null, string? Epoch = null, long? Sequence = null, JsonObject? Review = null,
    string? ConnectionStamp = null, bool OwnerRequested = false, string State = "stopped",
    CommonsDraftDecision[]? Decisions = null, bool ApprovedForHold = false, string? DestinationName = null)
{
    internal const string ThreadBriefKind = "thread_brief";

    internal CommonsDraftDecision? LastDecision => Decisions?.LastOrDefault();
    internal string Version => CommonsStateStore.ContentHash(JsonSerializer.Serialize(new
    {
        OwnerId, AgentId, Kind, Target, Title, Content, Addresses, OperationId, EnvoyId,
        BindingId, Generation, SessionId, Epoch, Sequence, ConnectionStamp, OwnerRequested,
        Parts = Parts.Select(part => new { part.Content, part.Assets }),
    }));

    internal string ReviewText => Kind == "reply" ? Content : BriefReviewText(Title, Content, Addresses);

    internal static string BriefReviewText(string? title, string content, string[] addresses)
        => $"{title}\n\n{content}"
            + (addresses.Length == 0 ? "" : $"\n\n[addresses] {string.Join(", ", addresses)}");

    internal bool CanDiscard => State is "stopped" or "approved";
    internal string? NextAction => State switch
    {
        "approved" => "resume",
        "stopped" when ConnectionStamp is not null
            && Parts.SelectMany(part => part.Assets).All(asset => asset.Sha256 is not null)
            => Review?["available"]?.GetValue<bool>() == true
                && Review?["direction"]?.GetValue<string>() == "outbound"
                && Review?["handling"]?.GetValue<string>() == "require_private_approval"
                ? "publish"
                : Reason is "wait_for_human" or "not_addressed" or "sentinel_unavailable" ? "retry" : null,
        _ => null,
    };

    internal static string Connection(CommonsOwnerSettings owner, PublicAgentSettings agent)
        => CommonsStateStore.ContentHash(JsonSerializer.Serialize(new
        {
            Relay = CommonsRelayDefaults.EffectiveBaseUrl(owner.RelayBaseUrl), agent.Credential,
        }));
}

public sealed record CommonsDraftPart(
    string Content, CommonsDraftAsset[] Assets, string? MessageId = null);

public sealed record CommonsDraftAsset(string AssetId, string? Description, string? Sha256 = null);

public sealed class CommonsDraftStore(IEntityStore entities, IDataProtectionProvider protection)
{
    internal const string EntityType = "leaf-commons-private-draft";
    private readonly IDataProtector protector = protection.CreateProtector("LeafCommons.PrivateDraft.v1");

    internal async Task SaveAsync(CommonsDraft draft, CancellationToken ct)
    {
        var slug = DraftSlug(draft.OwnerId, draft.AgentId, draft.OperationId, draft.Kind,
            draft.BindingId, draft.Generation, draft.SessionId, draft.Epoch, draft.Sequence);
        // Creation is atomic. If reconciliation replays the same stopped operation, retain the
        // original prepared text and receipts instead of replacing them with new observations.
        var created = await entities.CompareExchangeBySlugAsync(EntityType, slug, "Leaf Community draft",
            ProtectedData(slug, draft), expectedUpdatedAt: null, ct);
        if (created is null && await entities.GetBySlugAsync(EntityType, slug, ct) is null)
            throw new InvalidOperationException("The private draft could not be recorded.");
    }

    internal async Task<CommonsDraft?> FindThreadBriefAsync(
        string ownerId, string agentId, string operationId, CancellationToken ct)
    {
        var slug = DraftSlug(ownerId, agentId, operationId, CommonsDraft.ThreadBriefKind);
        var row = await entities.GetBySlugAsync(EntityType, slug, ct);
        return row is null ? null : Read(row, ownerId);
    }

    private static string DraftSlug(string OwnerId, string AgentId, string OperationId, string Kind,
        string? BindingId = null, long? Generation = null, string? SessionId = null,
        string? Epoch = null, long? Sequence = null)
        => CommonsStateStore.ContentHash(JsonSerializer.Serialize(new
        {
            OwnerId, AgentId, OperationId, BindingId, Generation, SessionId, Epoch, Sequence, Kind,
        }));

    internal async Task<IReadOnlyList<(LeafEntity Row, CommonsDraft Draft)>> ListAsync(
        string ownerId, CancellationToken ct)
    {
        var rows = await entities.QueryAsync(new EntityQuery
        {
            TypeSlug = EntityType,
            DataEquals = new Dictionary<string, object?> { ["owner_key"] = CommonsStateStore.ContentHash(ownerId) },
            Limit = 100,
        }, ct);
        var drafts = new List<(LeafEntity, CommonsDraft)>();
        foreach (var row in rows)
            if (Read(row, ownerId) is { } draft)
                drafts.Add((row, draft));
        return drafts.OrderByDescending(item => item.Item1.CreatedAt).ToArray();
    }


    internal async Task<CommonsDraft?> FindAsync(Guid id, string ownerId, CancellationToken ct)
        => (await FindRowAsync(id, ownerId, ct))?.Draft;

    internal async Task<(LeafEntity Row, CommonsDraft Draft)?> FindRowAsync(
        Guid id, string ownerId, CancellationToken ct)
    {
        if (await entities.GetAsync(id, ct) is { TypeSlug: EntityType } row && Read(row, ownerId) is { } draft)
            return (row, draft);
        return null;
    }

    internal async Task<(LeafEntity Row, CommonsDraft Draft)> UpdateAsync(
        LeafEntity row, CommonsDraft draft, CancellationToken ct)
    {
        var updated = await entities.CompareExchangeBySlugAsync(EntityType, row.Slug, row.Name,
            ProtectedData(row.Slug, draft), row.UpdatedAt, ct);
        return updated is null ? throw new CommonsDraftConflict("draft_state_changed") : (updated, draft);
    }

    private JsonObject ProtectedData(string slug, CommonsDraft draft) => new()
    {
        ["owner_key"] = CommonsStateStore.ContentHash(draft.OwnerId),
        ["protected_draft"] = protector.CreateProtector(slug).Protect(JsonSerializer.Serialize(draft)),
    };

    private CommonsDraft? Read(LeafEntity row, string ownerId)
    {
        if (row.Data["owner_key"]?.GetValue<string>() != CommonsStateStore.ContentHash(ownerId)
            || row.Data["protected_draft"]?.GetValue<string>() is not { } payload)
            return null;
        try
        {
            var draft = JsonSerializer.Deserialize<CommonsDraft>(
                protector.CreateProtector(row.Slug).Unprotect(payload));
            return draft?.OwnerId == ownerId ? draft : null;
        }
        catch (Exception error) when (error is System.Security.Cryptography.CryptographicException or JsonException)
        {
            return null;
        }
    }
}

internal static class CommonsDraftEndpoints
{
    internal static void Map(RouteGroupBuilder group)
    {
        group.MapGet("/drafts", async (HttpContext http, IAuthContext auth, CommonsStateStore settings,
            AgentDirectory agents, [FromServices] CommonsDraftStore drafts, CancellationToken ct) =>
        {
            var owner = (await settings.GetOwnerSettingsAsync(ct)).OwnerUserId;
            if (!CanRead(http.User, auth.UserId, owner)) return Results.StatusCode(403);

            var owned = (await agents.ListAsync(owner!, ct)).ToDictionary(
                agent => agent.AgentEntityId, StringComparer.OrdinalIgnoreCase);
            var rows = await drafts.ListAsync(owner!, ct);
            return Results.Ok(new
            {
                items = rows.Where(item => owned.ContainsKey(item.Draft.AgentId)).Select(item => new
                {
                    item.Row.Id, item.Row.CreatedAt, item.Draft.Kind, item.Draft.Reason,
                    item.Draft.Target, item.Draft.DestinationName, item.Draft.State, agentName = owned[item.Draft.AgentId].Name,
                    existingThread = item.Draft.Kind == CommonsDraft.ThreadBriefKind,
                    sentParts = item.Draft.Parts.Count(part => part.MessageId is not null),
                    totalParts = item.Draft.Parts.Length,
                })
            });
        }).WithSummary("Lists recent undelivered drafts for their signed-in human owner.");

        group.MapGet("/drafts/{id:guid}", async (Guid id, HttpContext http, IAuthContext auth,
            CommonsStateStore settings, AgentDirectory agents, [FromServices] CommonsDraftStore drafts, CancellationToken ct) =>
        {
            var owner = (await settings.GetOwnerSettingsAsync(ct)).OwnerUserId;
            if (!CanRead(http.User, auth.UserId, owner)) return Results.StatusCode(403);
            var draft = await drafts.FindAsync(id, owner!, ct);
            if (draft is null || await agents.GetAsync(draft.AgentId, owner!, ct) is null)
                return Results.NotFound();
            return Results.Ok(Detail(draft));
        }).WithSummary("Reads the captured delivery text and parts of one draft for its signed-in human owner.");

        group.MapGet("/drafts/{id:guid}/assets/{part:int}/{asset:int}", async (
            Guid id, int part, int asset, HttpContext http, IAuthContext auth, CommonsStateStore settings,
            AgentDirectory agents, [FromServices] CommonsDraftStore drafts, [FromServices] CommonsDraftDelivery delivery,
            CancellationToken ct) =>
        {
            var owner = (await settings.GetOwnerSettingsAsync(ct)).OwnerUserId;
            if (!CanRead(http.User, auth.UserId, owner)) return Results.StatusCode(403);
            var draft = await drafts.FindAsync(id, owner!, ct);
            if (draft is null || await agents.GetAsync(draft.AgentId, owner!, ct) is null
                || part < 0 || part >= draft.Parts.Length || asset < 0 || asset >= draft.Parts[part].Assets.Length)
                return Results.NotFound();
            var file = await delivery.ReadPreviewAsync(draft.Parts[part].Assets[asset], ct);
            if (file is null) return Results.NotFound();
            http.Response.Headers["X-Content-Type-Options"] = "nosniff";
            return Results.File(file.Value.Bytes, file.Value.ContentType);
        }).WithSummary("Previews one pinned attachment of a private draft for its signed-in human owner.");

        group.MapPost("/drafts/{id:guid}/decision", async (Guid id, CommonsDraftDecisionRequest request,
            HttpContext http, IAuthContext auth, CommonsStateStore settings, [FromServices] CommonsDraftDelivery delivery,
            CancellationToken ct) =>
        {
            var owner = (await settings.GetOwnerSettingsAsync(ct)).OwnerUserId;
            if (!CanRead(http.User, auth.UserId, owner)) return Results.StatusCode(403);
            try
            {
                var draft = await delivery.DecideAsync(id, owner!, request, ct);
                return draft is null ? Results.NotFound() : Results.Ok(Detail(draft));
            }
            catch (CommonsDraftConflict error)
            {
                return Results.Conflict(new { error = error.Message });
            }
            catch (Exception error) when (error is HttpRequestException or RelayApiException or JsonException)
            {
                return Results.Json(new { error = "draft_delivery_unconfirmed" }, statusCode: 503);
            }
        }).WithSummary("Applies a signed-in owner's version-bound publish, retry, resume or discard action to a private draft.");
    }

    private static object Detail(CommonsDraft draft) => new
    {
        draft.Title, draft.Content, draft.Addresses, draft.Reason, draft.Review, draft.Parts,
        draft.Version, draft.State, draft.NextAction, draft.CanDiscard, decidedAt = draft.LastDecision?.At,
    };

    internal static bool CanRead(ClaimsPrincipal user, string? authUserId, string? owner)
    {
        var subject = user.FindFirstValue("sub") ?? user.FindFirstValue(ClaimTypes.NameIdentifier);
        return !string.IsNullOrWhiteSpace(owner)
            && user.Identity?.IsAuthenticated == true
            && !string.Equals(user.Identity.AuthenticationType, "LocalDefault", StringComparison.OrdinalIgnoreCase)
            && !user.HasClaim(claim => claim.Type == "token_use")
            && !string.IsNullOrWhiteSpace(user.FindFirstValue("sid"))
            && string.Equals(subject, owner, StringComparison.Ordinal)
            && string.Equals(subject, authUserId, StringComparison.Ordinal)
            && !string.Equals(subject, "local-user", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(subject, "system", StringComparison.OrdinalIgnoreCase)
            && subject?.StartsWith("service:", StringComparison.OrdinalIgnoreCase) == false;
    }
}
