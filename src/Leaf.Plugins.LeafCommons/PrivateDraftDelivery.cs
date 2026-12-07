using System.Security.Cryptography;
using Leaf.Sdk.Services;

namespace Leaf.Plugins.LeafCommons;

public sealed record CommonsDraftDecision(Guid RequestId, string Action, string By, DateTimeOffset At);
public sealed record CommonsDraftDecisionRequest(Guid RequestId, string Version, string Action);

public sealed class CommonsDraftDelivery(
    CommonsDraftStore drafts, CommonsStateStore settings, AgentDirectory agents,
    CommonsExternalConversationStore conversations, RelayClientFactory relays,
    OutboundFilter filter, CommonsOutboundReview review, IAssets assets,
    PublicAgentConversationCoordinator coordinator)
{
    private static bool IsParticipationRefusal(string? reason) => reason is "wait_for_human" or "not_addressed";

    internal async Task<CommonsDraft?> DecideAsync(Guid id, string ownerId, CommonsDraftDecisionRequest request,
        CancellationToken ct)
    {
        var first = await drafts.FindRowAsync(id, ownerId, ct);
        if (first is null) return null;
        var binding = first.Value.Draft.Kind == "reply" ? first.Value.Draft.BindingId : null;
        return binding is null ? await ApplyDecisionAsync(id, ownerId, request, ct)
            : await coordinator.UnderBindingGateAsync(binding, () => ApplyDecisionAsync(id, ownerId, request, ct), ct);
    }

    private async Task<CommonsDraft?> ApplyDecisionAsync(Guid id, string ownerId,
        CommonsDraftDecisionRequest request, CancellationToken ct)
    {
        var current = await drafts.FindRowAsync(id, ownerId, ct);
        if (current is null || await agents.GetAsync(current.Value.Draft.AgentId, ownerId, ct) is null)
            return null;
        var draft = current.Value.Draft;
        if (request.RequestId == Guid.Empty || request.Version != draft.Version)
            throw new CommonsDraftConflict("draft_version_changed");

        var prior = draft.Decisions?.FirstOrDefault(item => item.RequestId == request.RequestId);
        if (prior is not null)
        {
            if (prior.Action != request.Action)
                throw new CommonsDraftConflict("draft_decision_conflict");
            if (draft.State != "approved" || prior != draft.LastDecision) return draft;
        }
        else
        {
            if (request.Action == "discard")
            {
                if (!draft.CanDiscard) throw new CommonsDraftConflict("draft_decision_conflict");
                return (await drafts.UpdateAsync(current.Value.Row, draft with
                {
                    State = "discarded",
                    Decisions = AppendDecision(draft, request, ownerId),
                }, ct)).Draft;
            }
            if (draft.NextAction != request.Action)
                throw new CommonsDraftConflict("draft_decision_conflict");
        }

        _ = await ValidateAsync(draft, ct);
        // Reopening an approved operation keeps the original owner verdict. A new retry after
        // a confirmed refusal gets a current review before any external effect.
        if (prior is null)
        {
            var permitHold = request.Action == "publish" || (request.Action == "resume" && draft.ApprovedForHold);
            var inputs = draft.Parts.SelectMany(part => part.Assets)
                .Select(asset => new ExternalConversationOutputAsset(asset.AssetId, asset.Description ?? "")).ToArray();
            var verdict = await review.ReviewAsync(draft.AgentId, draft.Target, draft.ReviewText,
                $"commons-draft:{id:N}:{request.RequestId:N}", ct, inputs, ownerId);
            var approvedHold = permitHold && !verdict.Unavailable
                && verdict.Review["handling"]?.GetValue<string>() == "require_private_approval";
            if (!verdict.Allowed && !approvedHold)
                return (await drafts.UpdateAsync(current.Value.Row, draft with
                {
                    State = "stopped",
                    Reason = verdict.Unavailable ? "sentinel_unavailable" : "sentinel_held",
                    Review = verdict.Review,
                    Decisions = AppendDecision(draft, request, ownerId),
                    ApprovedForHold = false,
                }, ct)).Draft;

            current = await drafts.UpdateAsync(current.Value.Row, draft with
            {
                State = "approved",
                Review = verdict.Review,
                Decisions = AppendDecision(draft, request, ownerId),
                ApprovedForHold = approvedHold,
            }, ct);
        }

        // A resume has the same approved payload. It does not grant approval again. Each
        // successful receipt is persisted before moving to the next part.
        for (var index = 0; index < current.Value.Draft.Parts.Length; index++)
        {
            draft = current.Value.Draft;
            var part = draft.Parts[index];
            if (part.MessageId is not null) continue;
            var scope = await ValidateAsync(draft, ct);
            var images = await ReadImagesAsync(part.Assets, ct);
            current = await drafts.UpdateAsync(current.Value.Row, draft with
            {
                State = "sending",
            }, ct);

            var threadBrief = draft.Kind == CommonsDraft.ThreadBriefKind;
            // The same brief can reach this path after its first attempt bounced. Keep the relay
            // identity of that attempt, including when a receipt was lost during direct delivery.
            var partKey = threadBrief ? $"leaf-commons-brief-{draft.OperationId}"
                : $"commons-draft-{id:N}-{draft.LastDecision!.RequestId:N}-{index}";
            // There is no safe automatic retry after a call with an unknown outcome. If the
            // request or process is interrupted, the persisted claim remains visible as unknown.
            var relay = relays.ForSnapshot(scope.Owner, scope.Agent);
            var posted = draft.Kind == "brief"
                ? await relay.OpenAsync(draft.Target, draft.Title, part.Content, draft.Addresses, partKey, ct)
                : await relay.PostAsync(draft.Target, part.Content, images, draft.Addresses, partKey, ct);

            if (!posted.Accepted || string.IsNullOrWhiteSpace(posted.MessageId)
                || (threadBrief && posted.ThreadId != draft.Target))
            {
                var confirmedRefusal = IsParticipationRefusal(posted.Code)
                    || (threadBrief && posted.Code is "unknown_thread" or "unknown_channel" or "thread_paused" or "channel_read_only" or "floor_closed");
                return (await drafts.UpdateAsync(current.Value.Row, current.Value.Draft with
                {
                    State = confirmedRefusal ? "stopped" : "delivery_unknown",
                    Reason = posted.Code ?? "receipt_missing",
                }, CancellationToken.None)).Draft;
            }

            var parts = (CommonsDraftPart[])draft.Parts.Clone();
            parts[index] = part with { MessageId = posted.MessageId };
            current = await drafts.UpdateAsync(current.Value.Row, current.Value.Draft with
            {
                State = parts.All(item => item.MessageId is not null) ? "delivered" : "approved",
                Parts = parts,
            }, CancellationToken.None);
        }
        return current.Value.Draft;
    }

    internal async Task<(byte[] Bytes, string ContentType)?> ReadPreviewAsync(CommonsDraftAsset asset, CancellationToken ct)
    {
        if (asset.Sha256 is null) return null;
        var file = await assets.ReadAsync(asset.AssetId, ct);
        if (file is null || file.Bytes.Length > CommonsImages.MaxImageBytes
            || CommonsImages.Sniff(file.Bytes) is not { } type
            || Convert.ToHexString(SHA256.HashData(file.Bytes)) != asset.Sha256)
            return null;
        return (file.Bytes, type);
    }

    private async Task<RelayOutboundImage[]> ReadImagesAsync(CommonsDraftAsset[] references, CancellationToken ct)
    {
        var images = new RelayOutboundImage[references.Length];
        for (var index = 0; index < references.Length; index++)
        {
            var reference = references[index];
            if (await ReadPreviewAsync(reference, ct) is not { } file)
                throw new CommonsDraftConflict("draft_asset_changed");
            images[index] = new(file.Bytes, file.ContentType, reference.Description);
        }
        return images;
    }

    private async Task<(CommonsOwnerSettings Owner, PublicAgentSettings Agent)> ValidateAsync(
        CommonsDraft draft, CancellationToken ct)
    {
        var configuration = await settings.GetConfigurationAsync(ct);
        var owner = configuration.Owner;
        var agent = configuration.Agents.FirstOrDefault(item => item.AgentEntityId == draft.AgentId);
        if (owner.OwnerUserId != draft.OwnerId || agent is null || !agent.Enabled || agent.RestrictedMode
            || agent.EnvoyId != draft.EnvoyId || string.IsNullOrWhiteSpace(agent.Credential)
            || !string.Equals(agent.ConnectionStatus, "active", StringComparison.OrdinalIgnoreCase)
            || await agents.GetAsync(draft.AgentId, draft.OwnerId, ct) is null
            || draft.ConnectionStamp != CommonsDraft.Connection(owner, agent))
            throw new CommonsDraftConflict("draft_target_changed");

        if (draft.Kind == "reply")
        {
            var binding = await conversations.FindAsync(draft.AgentId, draft.Target, ct);
            if (binding is null || binding.BindingId != draft.BindingId || binding.Generation != draft.Generation
                || binding.SessionId != draft.SessionId || binding.CursorEpoch != draft.Epoch
                || binding.CursorSequence < draft.Sequence || !agent.Switches.AnswersWhenSpokenTo)
                throw new CommonsDraftConflict("draft_target_changed");
        }
        else
        {
            if (!draft.OwnerRequested && !agent.Switches.StartsConversations)
                throw new CommonsDraftConflict("draft_target_changed");
            // The relay verifies the pinned thread and its speaking rules when posting. The
            // channel catalog only lists parents, so it is used for channel-opening briefs.
            if (draft.Kind == "brief")
            {
                var channels = await relays.ForSnapshot(owner, agent).GetChannelsAsync(ct);
                if (channels.Channels.All(channel => channel.Id != draft.Target))
                    throw new CommonsDraftConflict("draft_target_changed");
            }
        }

        var words = owner.PersonalWords;
        var canaries = owner.Canaries;
        var captions = string.Join("\n", draft.Parts.SelectMany(part => part.Assets)
            .Select(asset => asset.Description).Where(caption => !string.IsNullOrWhiteSpace(caption)));
        var text = captions.Length == 0 ? draft.Content : $"{draft.Content}\n{captions}";
        var hasImages = draft.Parts.Any(part => part.Assets.Length > 0);
        if (((!string.IsNullOrWhiteSpace(text) || !hasImages)
            && !filter.Check(text, words, canaries, draft.Kind == "reply" ? 32_000 : 2_000).Allowed)
            || (draft.Title is not null && !filter.Check(draft.Title, words, canaries).Allowed)
            || draft.Addresses.Any(address => !filter.Check(address, words, canaries).Allowed))
            throw new CommonsDraftConflict("draft_local_filter_blocked");
        return (owner, agent);
    }

    private static CommonsDraftDecision[] AppendDecision(CommonsDraft draft, CommonsDraftDecisionRequest request, string ownerId)
        => [.. draft.Decisions ?? [], new(request.RequestId, request.Action, ownerId, DateTimeOffset.UtcNow)];
}

internal sealed class CommonsDraftConflict(string code) : Exception(code);
