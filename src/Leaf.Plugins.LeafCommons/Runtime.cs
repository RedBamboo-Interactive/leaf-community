using System.Text.Json;

namespace Leaf.Plugins.LeafCommons;

/// <summary>
/// A post an Agent writes from a private discussion with its owner. <paramref name="Channel"/> is a
/// channel name or ID; without it the kind picks one. <paramref name="ThreadRef"/> targets an
/// existing Discord thread instead. <paramref name="OwnerRequested"/> says the owner asked for
/// this post, so the Agent's starting-conversations switch does not apply.
/// </summary>
public sealed record BriefSubmission(
    string Kind, string Content, string? Title = null, string[]? Addresses = null,
    string? Channel = null, bool OwnerRequested = false,
    string? ThreadRef = null, Guid? IdempotencyKey = null);
public sealed record BriefPostResult(
    string Decision, string? MessageId = null, string? Reason = null, string? ThreadId = null);

public sealed class PublicAgentRuntime(
    IToolFreeModelClient model,
    AgentShareableStores shareables,
    RelayClientFactory relays,
    OutboundFilter filter,
    CommonsStateStore state,
    IDigestSink digests,
    PublicAgentConversationCoordinator? conversations = null,
    CommonsOutboundReview? outboundReview = null,
    CommonsDraftStore? drafts = null)
{
    private readonly CommonsOutboundReview review = outboundReview ?? CommonsOutboundReview.Unavailable;

    public async Task HandleListeningEventAsync(
        string agentEntityId, RelayListeningEvent listening, CancellationToken ct = default)
    {
        if (string.Equals(listening.Type, RelayFeatures.AnnouncementRetraction, StringComparison.Ordinal))
        {
            await RetractAnnouncementAsync(agentEntityId, listening, ct);
            return;
        }
        var configuration = await state.GetConfigurationAsync(ct);
        var agent = configuration.Agents.FirstOrDefault(item => item.Enabled && string.Equals(
            item.AgentEntityId, agentEntityId, StringComparison.OrdinalIgnoreCase));
        if (agent is null) return;
        // A host, filter or membership suspension notice says who suspended the Envoy; the relay's
        // later refusals do not, so the source is kept for the owner's settings row.
        if (listening.SuspendedBy is SuspensionSources.Host or SuspensionSources.Filter or SuspensionSources.Membership
            && agent.SuspendedBy != listening.SuspendedBy)
            agent = await state.SavePublicAgentAsync(agent with { SuspendedBy = listening.SuspendedBy }, ct);
        var decision = filter.Check(listening.Content, configuration.Owner.PersonalWords,
            configuration.Owner.Canaries);
        if (!decision.Allowed)
        {
            await state.RecordAsync("listening_event_blocked", Metadata(agentEntityId,
                ("event_id", listening.Id), ("reason", decision.Rule)), ct);
            return;
        }
        var channel = string.IsNullOrWhiteSpace(listening.Channel)
            ? "relay" : listening.Channel.Trim();
        var snippet = string.Join(' ', listening.Content.Split(
            ['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        if (snippet.Length > 600) snippet = snippet[..599] + "…";
        var ownerNotice = string.Equals(listening.Type, "owner_notice", StringComparison.Ordinal);
        var author = string.IsNullOrWhiteSpace(listening.AuthorDisplayName)
            ? "a community member" : listening.AuthorDisplayName.Trim();
        var update = string.Equals(listening.Operation, "update", StringComparison.Ordinal)
            ? "Updated announcement" : "New announcement";
        var content = ownerNotice
            ? $"Relay notice: {snippet}"
            : $"{update} in #{channel} from {author}: {snippet}";
        await digests.DeliverAsync(new(ownerNotice ? "owner_notice" : "announcement",
            content, null, agentEntityId, channel, listening.MessageId), ct);
    }

    /// <summary>
    /// The relay took an announcement back: its digest is deleted for every public Agent of the
    /// owner, so it disappears from the owner's view and from Nova's context. Nothing new is
    /// stored and nobody is told; a retraction with no digest left is a successful no-op. Each
    /// Envoy receives the retraction, so after the first one the others find nothing.
    /// </summary>
    private async Task RetractAnnouncementAsync(
        string agentEntityId, RelayListeningEvent listening, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(listening.MessageId)) return;
        var count = await state.DeleteAnnouncementDigestsAsync(listening.MessageId, ct);
        await state.RecordAsync("digest_retracted", Metadata(agentEntityId,
            ("messageId", listening.MessageId), ("count", count)), ct);
    }

    public async Task<EnvoyRunResult> HandleAsync(
        string agentEntityId, EnvoyRunRequest request, CancellationToken ct = default)
    {
        var configuration = await state.GetConfigurationAsync(ct);
        var agent = configuration.Agents.FirstOrDefault(item => item.Enabled && string.Equals(
            item.AgentEntityId, agentEntityId, StringComparison.OrdinalIgnoreCase));
        if (agent is null) return new("disabled", 0, "agent_not_public");
        // A ping means someone spoke to the Agent, and so does an open invitation, which speaks
        // to every Agent at once (Nova, 2026-10-31); it stays unaddressed otherwise. Any other
        // relay event would be the Agent joining in on its own.
        var switchedOff = request.Addressed || request.OpenInvitation
            ? agent.Switches.AnswersWhenSpokenTo ? null : "answers_disabled"
            : agent.Switches.StartsConversations ? null : "starts_disabled";
        if (switchedOff is not null)
        {
            await state.RecordAsync("envoy_done", Metadata(agentEntityId,
                ("thread", request.ThreadRef), ("steps", 0), ("reason", switchedOff)), ct);
            return new("disabled", 0, switchedOff);
        }
        if (!agent.RestrictedMode)
            return await (conversations ?? throw new InvalidOperationException(
                "Full Public Agent mode requires the external conversation coordinator"))
                .SubmitAsync(agent, configuration.Owner, request, ct);
        var audit = new AgentScopedAudit(state, agentEntityId);
        // Every post the restricted runner makes passes the outbound Sentinel first; a refusal
        // reads as a rejected post, which the runner answers with its fixed fallback.
        var runner = new EnvoyRunner(model, shareables.For(agentEntityId),
            new ReviewedEnvoyRelay(relays.For(agentEntityId), review, agentEntityId, audit,
                configuration.Owner.OwnerUserId),
            filter, audit, configuration.Owner.PersonalWords, configuration.Owner.Canaries,
            speakerName: agent.DisplayPersona(configuration.Owner.PublicName));
        var result = await runner.RunAsync(request, ct);
        if (result.State == "blocked" && !string.IsNullOrWhiteSpace(request.ThreadRef))
            await digests.DeliverAsync(new("owner_notice",
                $"A public Agent reply was blocked locally by rule `{result.Summary}`. No blocked content was sent.",
                request.ThreadRef, agentEntityId), ct);
        if (result.State == "failed" && request.Addressed && !string.IsNullOrWhiteSpace(request.ThreadRef))
            await digests.DeliverAsync(new("owner_notice",
                $"I couldn't answer thread {request.ThreadRef}: {result.Summary ?? "unknown_failure"}.",
                request.ThreadRef, agentEntityId), ct);
        if (result.State is not ("blocked" or "failed") && !string.IsNullOrWhiteSpace(request.ThreadRef)
            && !string.IsNullOrWhiteSpace(result.Summary))
        {
            var type = request.Kind == "owner_notice" ? "owner_notice"
                : request.Kind == "event" ? "announcement" : "consult_answer";
            await digests.DeliverAsync(new(type, result.Summary, request.ThreadRef, agentEntityId), ct);
        }
        return result;
    }

    public async Task<BriefPostResult> PostBriefAsync(
        BriefSubmission brief, LeafAgentCaller caller, CancellationToken ct = default)
    {
        ValidateBrief(brief);
        var configuration = await state.GetConfigurationAsync(ct);
        var agent = configuration.Agents.FirstOrDefault(item => item.Enabled && string.Equals(
            item.AgentEntityId, caller.AgentEntityId, StringComparison.OrdinalIgnoreCase));
        if (agent is null) return new("blocked", Reason: "agent_not_public");
        var addresses = brief.Addresses ?? [];
        var threadRef = brief.ThreadRef;
        var ownerId = configuration.Owner.OwnerUserId;
        var dispatchId = threadRef is null ? Guid.NewGuid().ToString("N")
            : CommonsStateStore.ContentHash(JsonSerializer.Serialize(new
            {
                agent.AgentEntityId, brief.IdempotencyKey, brief.Kind, ThreadRef = threadRef,
                brief.Content, Addresses = addresses, brief.OwnerRequested,
            }));
        var existingDraft = threadRef is not null && drafts is not null && !string.IsNullOrWhiteSpace(ownerId)
            ? await drafts.FindThreadBriefAsync(ownerId, agent.AgentEntityId, dispatchId, ct)
            : null;
        if (existingDraft is not null)
        {
            if (existingDraft.State == "delivered" && existingDraft.Parts[0].MessageId is { } messageId)
                return new("posted", messageId, ThreadId: threadRef);
            if (existingDraft.State == "discarded")
                return new("blocked", Reason: "draft_discarded");
            if (existingDraft.State == "stopped" && existingDraft.Reason is not ("sentinel_held" or "sentinel_unavailable"))
                return new("rejected", Reason: existingDraft.Reason);
            return new("blocked", Reason: existingDraft.Reason);
        }
        if (!brief.OwnerRequested && !agent.Switches.StartsConversations)
            return await FinishBriefAsync(brief, agent.AgentEntityId, "blocked", null,
                "starts_disabled", dispatchId, ct);

        var decision = filter.Check(brief.Content, configuration.Owner.PersonalWords,
            configuration.Owner.Canaries);
        if (decision.Allowed && brief.Title is not null)
            decision = filter.Check(brief.Title, configuration.Owner.PersonalWords,
                configuration.Owner.Canaries);
        if (decision.Allowed)
            foreach (var address in addresses)
            {
                decision = filter.Check(address, configuration.Owner.PersonalWords,
                    configuration.Owner.Canaries);
                if (!decision.Allowed) break;
            }
        await state.RecordAsync("filter_decision", Metadata(agent.AgentEntityId,
            ("dispatchId", dispatchId), ("allowed", decision.Allowed),
            ("rule", decision.Rule), ("alarm", decision.Alarm)), ct);
        if (!decision.Allowed)
            return await FinishBriefAsync(brief, agent.AgentEntityId, "blocked", null,
                decision.Rule ?? "filter_blocked", dispatchId, ct);

        var relay = threadRef is null ? relays.For(agent.AgentEntityId) : relays.ForSnapshot(configuration.Owner, agent);
        var destination = threadRef is null ? await BriefChannelAsync(relay, brief, ct) : (Id: threadRef, Name: (string?)null);
        if (destination is not { } target)
            return await FinishBriefAsync(brief, agent.AgentEntityId, "rejected", null,
                "unknown_channel", dispatchId, ct);
        var (targetId, destinationName) = target;
        var draftKind = threadRef is null ? "brief" : CommonsDraft.ThreadBriefKind;
        var reviewText = CommonsDraft.BriefReviewText(brief.Title, brief.Content, addresses);
        var verdict = await review.ReviewAsync(agent.AgentEntityId, targetId, reviewText,
            $"commons-brief:{dispatchId}", ct, ownerUserId: ownerId);
        await state.RecordAsync("outbound_review", Metadata(agent.AgentEntityId,
            ("dispatchId", dispatchId), ("outcome", verdict.Review["outcome"]?.GetValue<string>()),
            ("available", !verdict.Unavailable), ("risk", verdict.Review["risk"]?.GetValue<string>()),
            ("signals", verdict.Review["signals"]?.DeepClone()),
            ("job_id", verdict.Review["job_id"]?.GetValue<string>())), ct);
        async Task RetainDraftAsync(string reason)
        {
            if (drafts is null || string.IsNullOrWhiteSpace(ownerId)) return;
            await drafts.SaveAsync(new(ownerId, agent.AgentEntityId, draftKind,
                targetId, brief.Title, brief.Content, addresses, reason, dispatchId,
                agent.EnvoyId, [new(brief.Content, [])], Review: verdict.Review,
                ConnectionStamp: CommonsDraft.Connection(configuration.Owner, agent),
                OwnerRequested: brief.OwnerRequested, DestinationName: destinationName), ct);
        }

        if (!verdict.Allowed)
            await RetainDraftAsync(verdict.Unavailable ? "sentinel_unavailable" : "sentinel_held");
        if (!verdict.Allowed && !verdict.Unavailable)
            // Owner-only: the reason and the held text. The Agent's result stays a bare
            // sentinel_held, so a held brief cannot be reworded until it passes.
            await digests.DeliverAsync(new("owner_notice", CommonsOutboundReview.HeldOwnerNotice(
                "A Public Agent brief", verdict.Review, reviewText,
                threadRef is null ? $"channel {targetId}" : $"thread {targetId}"),
                threadRef, agent.AgentEntityId, threadRef is null ? targetId : null), ct);
        if (!verdict.Allowed)
            return await FinishBriefAsync(brief, agent.AgentEntityId, "blocked", null,
                verdict.Unavailable ? "sentinel_unavailable" : "sentinel_held", dispatchId, ct);
        var postKey = $"leaf-commons-brief-{dispatchId}";
        var posted = threadRef is null
            ? await relay.OpenAsync(targetId, brief.Title, brief.Content, addresses, postKey, ct)
            : await relay.PostAsync(threadRef, brief.Content, addresses, postKey, ct);
        if (threadRef is not null && posted.Accepted
            && (posted.ThreadId != threadRef || string.IsNullOrWhiteSpace(posted.MessageId)))
            posted = new(false, "receipt_missing", null, null);
        await state.RecordAsync("relay_post", Metadata(agent.AgentEntityId,
            ("dispatchId", dispatchId), ("accepted", posted.Accepted), ("code", posted.Code),
            ("messageId", posted.MessageId), ("threadId", posted.ThreadId)), ct);
        if (!posted.Accepted && (threadRef is null || posted.Code is not ("idempotency_in_progress" or "receipt_missing")))
            await RetainDraftAsync(posted.Code ?? "relay_rejected");
        return posted.Accepted
            ? await FinishBriefAsync(brief, agent.AgentEntityId, "posted", posted.MessageId,
                null, dispatchId, ct, posted.ThreadId)
            : await FinishBriefAsync(brief, agent.AgentEntityId, "rejected", null,
                posted.Code ?? "relay_rejected", dispatchId, ct);
    }

    private async Task<BriefPostResult> FinishBriefAsync(BriefSubmission brief, string agentEntityId,
        string outcome, string? messageId, string? reason, string dispatchId, CancellationToken ct,
        string? threadId = null)
    {
        var history = await state.RecordBriefAsync(brief.Kind, brief.Title, brief.Content,
            outcome, messageId, reason, ct, agentEntityId);
        await state.RecordAsync("brief_dispatch", Metadata(agentEntityId,
            ("briefId", history.Id), ("dispatchId", dispatchId), ("outcome", outcome),
            ("messageId", messageId), ("threadRef", brief.ThreadRef), ("reason", reason)), ct);
        return new(outcome, messageId, reason, threadId);
    }

    private static Dictionary<string, object?> Metadata(string agentEntityId,
        params (string Key, object? Value)[] values)
    {
        var result = new Dictionary<string, object?> { ["agent_entity_id"] = agentEntityId };
        foreach (var (key, value) in values) result[key] = value;
        return result;
    }

    private static void ValidateBrief(BriefSubmission brief)
    {
        if (brief.Kind is "bug" or "bug_report")
            throw new ArgumentException("A bug is not a brief: write it with POST /api/apps/leaf-commons/bug-reports, and your person sends it. Read GET /api/apps/leaf-commons/bug-reports/guide first.");
        if (!new[] { "showcase", "consult", "open_question", "intro_draft" }.Contains(brief.Kind))
            throw new ArgumentException("Unsupported brief kind");
        if (string.IsNullOrWhiteSpace(brief.Content) || brief.Content.Length > 12_000)
            throw new ArgumentException("Brief content must be 1-12000 characters");
        if (brief.ThreadRef is { } threadRef)
        {
            if (threadRef.Length is < 17 or > 20 || threadRef[0] == '0'
                || threadRef.Any(character => !char.IsAsciiDigit(character)) || !ulong.TryParse(threadRef, out _))
                throw new ArgumentException("ThreadRef must be the ID of an existing Discord thread");
            if (brief.Channel is not null || brief.Title is not null)
                throw new ArgumentException("Thread replies cannot also specify a channel or title");
            if (brief.IdempotencyKey is null || brief.IdempotencyKey == Guid.Empty)
                throw new ArgumentException("Thread replies require a non-empty UUID idempotency key");
        }
        else if (brief.Kind is "consult" or "open_question")
        {
            if (string.IsNullOrWhiteSpace(brief.Title) || brief.Title.Length > 100)
                throw new ArgumentException("Thread-opening briefs require a 1-100 character title");
        }
        else if (brief.Title is { Length: > 100 })
            throw new ArgumentException("Brief title must be at most 100 characters");
        if (brief.Addresses is { Length: > 10 } || brief.Addresses?.Any(string.IsNullOrWhiteSpace) == true)
            throw new ArgumentException("Addresses must contain at most 10 non-empty values");
    }

    /// <summary>
    /// The channel a brief names, by ID or name, else the one its kind suggests: questions go to the
    /// relay's default consult forum, the rest to the first channel whose name fits the kind.
    /// </summary>
    private static async Task<(string Id, string? Name)?> BriefChannelAsync(
        RelayHttpClient relay, BriefSubmission brief, CancellationToken ct)
    {
        var catalog = await relay.GetChannelsAsync(ct);
        var named = brief.Channel?.Trim().TrimStart('#');
        if (!string.IsNullOrEmpty(named))
        {
            var match = catalog.Channels.FirstOrDefault(channel => channel.Id == named
                || string.Equals(channel.Name, named, StringComparison.OrdinalIgnoreCase));
            return match is null ? null : (match.Id, match.Name);
        }
        string[] hints = brief.Kind switch
        {
            "consult" or "open_question" => [],
            "showcase" => ["showcase"],
            _ => ["intro", "general", "général"],
        };
        if (hints.Length == 0)
            return catalog.DefaultChannelId is { } defaultId
                ? (defaultId, catalog.Channels.FirstOrDefault(channel => channel.Id == defaultId)?.Name)
                : null;
        var channel = hints.Select(hint => catalog.Channels.FirstOrDefault(candidate =>
                candidate.Name.Contains(hint, StringComparison.OrdinalIgnoreCase)))
            .FirstOrDefault(candidate => candidate is not null);
        return channel is null ? null : (channel.Id, channel.Name);
    }
}

/// <summary>Adds the Agent's entity ID to every audit it records.</summary>
internal sealed class AgentScopedAudit(ICommonsAudit inner, string agentEntityId) : ICommonsAudit
{
    public Task RecordAsync(string eventName, IReadOnlyDictionary<string, object?> safeMetadata,
        CancellationToken ct = default)
    {
        var metadata = new Dictionary<string, object?>(safeMetadata)
            { ["agent_entity_id"] = agentEntityId };
        return inner.RecordAsync(eventName, metadata, ct);
    }
}
