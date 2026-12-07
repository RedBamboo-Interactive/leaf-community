using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Leaf.Sdk.Services;
using Xunit;

namespace Leaf.Plugins.LeafCommons.Tests;

public sealed partial class ExternalConversationTests
{
    [Fact]
    public async Task Owner_can_publish_exact_held_brief_once_and_earlier_decisions_remain_idempotent()
    {
        using var relay = new DecisionRelay();
        var fixture = await CreateAsync(captureDrafts: true);
        using var coordinator = fixture.Coordinator;
        fixture.Sentinel.Decide = _ => TestSentinel.Leak;
        var delivery = CreateDraftDelivery(fixture, relay);
        var saved = await SaveDecisionDraftAsync(fixture, kind: "brief", reason: "sentinel_held",
            held: true, parts: [new("Exact synthetic brief", [])]);
        var request = RequestDecision(saved.Draft, "publish");

        Assert.Null(await delivery.DecideAsync(saved.RowId, "different-owner", request, default));
        var stale = await Assert.ThrowsAsync<CommonsDraftConflict>(() => delivery.DecideAsync(
            saved.RowId, "owner-1", request with { Version = "changed-content" }, default));
        Assert.Equal("draft_version_changed", stale.Message);
        Assert.Empty(relay.Sent);

        var released = await delivery.DecideAsync(saved.RowId, "owner-1", request, default);
        var duplicate = await delivery.DecideAsync(saved.RowId, "owner-1", request, default);
        Assert.Equal("delivered", released!.State);
        Assert.Equal(released.LastDecision, duplicate!.LastDecision);
        Assert.Equal("owner-1", released.LastDecision!.By);
        var post = Assert.Single(relay.Sent);
        Assert.Equal("Exact synthetic brief", (string?)post["content"]);
        Assert.Equal("Synthetic title", (string?)post["title"]);
        Assert.Equal(saved.Draft.Target, (string?)post["channelId"]);
    }

    [Fact]
    public async Task Owner_retry_sends_only_the_remaining_part_and_again_obeys_the_relay()
    {
        using var relay = new DecisionRelay { Refusal = "wait_for_human" };
        var fixture = await CreateAsync(captureDrafts: true);
        using var coordinator = fixture.Coordinator;
        var delivery = CreateDraftDelivery(fixture, relay);
        var saved = await SaveDecisionDraftAsync(fixture, kind: "reply", reason: "not_addressed",
            held: false, parts: [new("Already posted", [], "first-receipt"), new("Remaining part", [])]);

        var first = RequestDecision(saved.Draft, "retry");
        var blocked = await delivery.DecideAsync(saved.RowId, "owner-1", first, default);
        Assert.Equal("stopped", blocked!.State);
        Assert.Equal("wait_for_human", blocked.Reason);
        Assert.Equal("first-receipt", blocked.Parts[0].MessageId);
        Assert.Null(blocked.Parts[1].MessageId);
        Assert.Single(relay.Sent);

        relay.Refusal = null;
        var second = RequestDecision(blocked, "retry");
        var released = await delivery.DecideAsync(saved.RowId, "owner-1", second, default);
        Assert.Equal("delivered", released!.State);
        Assert.Equal("released-2", released.Parts[1].MessageId);
        await delivery.DecideAsync(saved.RowId, "owner-1", first, default);
        Assert.Equal(2, relay.Sent.Count);
        Assert.All(relay.Sent, post => Assert.Equal("Remaining part", (string?)post["content"]));
        Assert.NotEqual((string?)relay.Sent[0]["idempotencyKey"], (string?)relay.Sent[1]["idempotencyKey"]);
    }

    [Fact]
    public async Task Interrupted_request_leaves_the_delivery_unconfirmed_and_is_never_replayed()
    {
        using var relay = new DecisionRelay { Interrupt = true };
        var fixture = await CreateAsync(captureDrafts: true);
        using var coordinator = fixture.Coordinator;
        var delivery = CreateDraftDelivery(fixture, relay);
        var saved = await SaveDecisionDraftAsync(fixture, kind: "reply", reason: "not_addressed",
            held: false, parts: [new("Synthetic reply", [])]);
        var request = RequestDecision(saved.Draft, "retry");
        await Assert.ThrowsAsync<HttpRequestException>(() =>
            delivery.DecideAsync(saved.RowId, "owner-1", request, default));

        var reopened = CreateDraftDelivery(fixture, relay);
        var state = await reopened.DecideAsync(saved.RowId, "owner-1", request, default);
        Assert.Equal("sending", state!.State);
        Assert.Null(state.NextAction);
        Assert.Single(relay.Sent);
    }

    [Fact]
    public async Task Approved_retry_after_restart_preserves_the_confirmed_prefix()
    {
        using var relay = new DecisionRelay();
        var fixture = await CreateAsync(captureDrafts: true);
        using var coordinator = fixture.Coordinator;
        var saved = await SaveDecisionDraftAsync(fixture, kind: "reply", reason: "not_addressed",
            held: false, parts: [new("Already posted", [], "first-receipt"), new("Remaining part", [])]);
        var pending = await fixture.Drafts!.FindRowAsync(saved.RowId, "owner-1", default);
        var request = RequestDecision(saved.Draft, "retry");
        await fixture.Drafts.UpdateAsync(pending!.Value.Row, pending.Value.Draft with
        {
            State = "approved",
            Decisions = [new(request.RequestId, request.Action, "owner-1", DateTimeOffset.UtcNow)],
        }, default);

        var reopened = CreateDraftDelivery(fixture, relay);
        var state = await reopened.DecideAsync(saved.RowId, "owner-1", request, default);
        Assert.Equal("delivered", state!.State);
        Assert.Equal("first-receipt", state.Parts[0].MessageId);
        Assert.Equal("Remaining part", (string?)Assert.Single(relay.Sent)["content"]);
    }

    [Fact]
    public async Task Discard_and_changed_target_cannot_send_the_draft()
    {
        using var relay = new DecisionRelay();
        var fixture = await CreateAsync(captureDrafts: true);
        using var coordinator = fixture.Coordinator;
        var delivery = CreateDraftDelivery(fixture, relay);
        var saved = await SaveDecisionDraftAsync(fixture, kind: "reply", reason: "sentinel_held",
            held: true, parts: [new("Synthetic reply", [])]);
        var request = RequestDecision(saved.Draft, "publish");
        await fixture.State.SavePublicAgentAsync(fixture.Agent with { EnvoyId = "changed-envoy" });
        var changed = await Assert.ThrowsAsync<CommonsDraftConflict>(() =>
            delivery.DecideAsync(saved.RowId, "owner-1", request, default));
        Assert.Equal("draft_target_changed", changed.Message);

        var discarded = await delivery.DecideAsync(saved.RowId, "owner-1",
            RequestDecision(saved.Draft, "discard"), default);
        Assert.Equal("discarded", discarded!.State);
        await Assert.ThrowsAsync<CommonsDraftConflict>(() =>
            delivery.DecideAsync(saved.RowId, "owner-1", request, default));
        Assert.Empty(relay.Sent);
    }

    [Theory]
    [InlineData("publish", "sentinel_held", true)]
    [InlineData("retry", "not_addressed", false)]
    public async Task Lack_of_a_current_sentinel_review_still_withholds_delivery(string action, string reason, bool held)
    {
        using var relay = new DecisionRelay();
        var fixture = await CreateAsync(captureDrafts: true);
        using var coordinator = fixture.Coordinator;
        fixture.Sentinel.Decide = _ => UntrustedContentVerdict.Unavailable();
        var delivery = CreateDraftDelivery(fixture, relay);
        var saved = await SaveDecisionDraftAsync(fixture, kind: "reply", reason,
            held, parts: [new("Synthetic reply", [])]);

        var blocked = await delivery.DecideAsync(saved.RowId, "owner-1", RequestDecision(saved.Draft, action), default);
        Assert.Equal("sentinel_unavailable", blocked!.Reason);
        Assert.Equal("retry", blocked.NextAction);
        Assert.Empty(relay.Sent);
    }

    [Fact]
    public async Task Changed_asset_cannot_be_previewed_or_delivered_after_approval()
    {
        using var relay = new DecisionRelay();
        var fixture = await CreateAsync(captureDrafts: true);
        using var coordinator = fixture.Coordinator;
        var assets = new MemoryAssets();
        var bytes = new byte[] { 0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a, 0x01 };
        const string assetId = "synthetic.png";
        assets.Files[assetId] = new AssetFile(bytes, "image/png");
        var asset = new CommonsDraftAsset(assetId, "Synthetic image",
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)));
        var delivery = CreateDraftDelivery(fixture, relay, assets);
        var saved = await SaveDecisionDraftAsync(fixture, kind: "reply", reason: "sentinel_held",
            held: true, parts: [new("Synthetic reply with an image", [asset])]);

        Assert.NotNull(await delivery.ReadPreviewAsync(asset, default));
        bytes[^1] = 0x02;
        Assert.Null(await delivery.ReadPreviewAsync(asset, default));
        var changed = await Assert.ThrowsAsync<CommonsDraftConflict>(() => delivery.DecideAsync(
            saved.RowId, "owner-1", RequestDecision(saved.Draft, "publish"), default));
        Assert.Equal("draft_asset_changed", changed.Message);
        Assert.Empty(relay.Sent);
    }

    private static CommonsDraftDecisionRequest RequestDecision(CommonsDraft draft, string action)
        => new(Guid.NewGuid(), draft.Version, action);

    private static CommonsDraftDelivery CreateDraftDelivery(Fixture fixture, DecisionRelay relay, MemoryAssets? assets = null)
        => new(fixture.Drafts!, fixture.State, new AgentDirectory(fixture.Entities),
            new CommonsExternalConversationStore(fixture.Entities),
            new RelayClientFactory(new FixedHttpClientFactory(relay), fixture.State),
            new OutboundFilter(new SecretScanner()), new CommonsOutboundReview(fixture.Sentinel),
            assets ?? new MemoryAssets(), fixture.Coordinator);

    private static async Task<(Guid RowId, CommonsDraft Draft)> SaveDecisionDraftAsync(
        Fixture fixture, string kind, string reason, bool held, CommonsDraftPart[] parts)
    {
        fixture.Entities.Seed(Guid.Parse(AgentId), "agent", "Owned test agent", "owned-agent",
            new JsonObject { ["owner_id"] = "owner-1" });
        var binding = await new CommonsExternalConversationStore(fixture.Entities).SaveAsync(new(
            null, "binding-1", AgentId, "message:root", 1, "fake-external", "conversation-1",
            "session-1", "epoch-1", 1, "showcase", DateTimeOffset.UtcNow));
        var review = new JsonObject
        {
            ["available"] = true, ["direction"] = "outbound",
            ["handling"] = held ? "require_private_approval" : "normal",
        };
        var draft = new CommonsDraft("owner-1", AgentId, kind, kind == "reply" ? binding.ThreadRef : "showcase-id",
            kind == "brief" ? "Synthetic title" : null, string.Join(' ', parts.Select(part => part.Content)),
            [], reason, Guid.NewGuid().ToString("N"), fixture.Agent.EnvoyId, parts,
            binding.BindingId, binding.Generation, binding.SessionId, binding.CursorEpoch, 1, review,
            CommonsDraft.Connection(fixture.Owner, fixture.Agent));
        await fixture.Drafts!.SaveAsync(draft, default);
        var record = Assert.Single(await fixture.Drafts.ListAsync("owner-1", default));
        return (record.Row.Id, record.Draft);
    }

    private sealed class DecisionRelay : HttpMessageHandler
    {
        public List<JsonObject> Sent { get; } = [];
        public string? Refusal { get; set; }
        public bool Interrupt { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath == "/v1/channels")
                return new(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new { channels = new[] { new { id = "showcase-id", name = "showcase", kind = "forum" } } }),
                };
            Assert.Equal("/v1/posts", request.RequestUri!.AbsolutePath);
            Sent.Add(JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!.AsObject());
            if (Interrupt) throw new HttpRequestException("Synthetic response was lost.");
            var response = Refusal is null
                ? (object)new { decision = "posted", messageId = $"released-{Sent.Count}" }
                : new { decision = "rejected", reason = Refusal };
            return new(Refusal is null ? HttpStatusCode.OK : HttpStatusCode.Forbidden)
            {
                Content = JsonContent.Create(response),
            };
        }
    }
}
