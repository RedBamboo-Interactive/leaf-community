using System.Security.Claims;
using System.Text.Json.Nodes;
using Leaf.Sdk;
using Leaf.Sdk.Services;
using Microsoft.AspNetCore.DataProtection;
using Xunit;

namespace Leaf.Plugins.LeafCommons.Tests;

public sealed class PrivateDraftTests
{
    [Theory]
    [InlineData("owner-1", "Bearer", null, "owner-1", true, true)]
    [InlineData("another-user", "Bearer", null, "another-user", true, false)]
    [InlineData("owner-1", "Bearer", "execution", "owner-1", true, false)]
    [InlineData("owner-1", "LocalDefault", null, "owner-1", true, false)]
    [InlineData("owner-1", "Bearer", null, "another-user", true, false)]
    [InlineData("owner-1", "Bearer", null, "owner-1", false, false)]
    public void Reading_requires_the_owners_human_session(
        string subject, string scheme, string? tokenUse, string authUser, bool hasSession, bool expected)
    {
        var claims = new List<Claim> { new("sub", subject), new(ClaimTypes.Role, "admin") };
        if (hasSession) claims.Add(new("sid", "session-1"));
        if (tokenUse is not null) claims.Add(new("token_use", tokenUse));
        var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, scheme));
        Assert.Equal(expected, CommonsDraftEndpoints.CanRead(principal, authUser, "owner-1"));
    }

    [Fact]
    public async Task First_capture_is_protected_and_repeat_does_not_replace_it()
    {
        var entities = new MemoryEntityStore();
        var protection = new EphemeralDataProtectionProvider();
        const string owner = "owner-1";
        var store = new CommonsDraftStore(entities, protection);
        var draft = new CommonsDraft(owner, "agent-1", "reply", "thread-1", null,
            "Synthetic exact content", [], "wait_for_human", "uid-1", "envoy-1",
            [new("first", [], "receipt-1"), new("second", [new("asset-1", "caption")])]);

        await store.SaveAsync(draft, default);
        await store.SaveAsync(draft with { Content = "Changed version with the same UID" }, default);

        var entity = Assert.Single(await entities.QueryAsync(new EntityQuery { TypeSlug = CommonsDraftStore.EntityType }));
        Assert.DoesNotContain("Synthetic exact content", entity.Data.ToJsonString(), StringComparison.Ordinal);
        Assert.DoesNotContain("asset-1", entity.Data.ToJsonString(), StringComparison.Ordinal);
        Assert.DoesNotContain("receipt-1", entity.Data.ToJsonString(), StringComparison.Ordinal);
        var reopened = new CommonsDraftStore(entities, protection);
        Assert.Null(await reopened.FindAsync(entity.Id, "other", default));
        Assert.Empty(await reopened.ListAsync("other", default));
        var stored = Assert.Single(await reopened.ListAsync(owner, default)).Draft;
        Assert.Equal(draft.Content, stored.Content);
        Assert.Equal("receipt-1", stored.Parts[0].MessageId);
        Assert.Equal("asset-1", Assert.Single(stored.Parts[1].Assets).AssetId);
    }
}

public sealed partial class ExternalConversationTests
{
    [Theory]
    [InlineData("wait_for_human", 1)]
    [InlineData("not_addressed", 1)]
    [InlineData("not_addressed", 2)]
    public async Task Refused_output_keeps_exact_delivery_and_confirmed_parts_in_private_storage(string reason, int refusedPart)
    {
        using var relay = new DraftTestRelay(reason, refusedPart);
        var fixture = await CreateAsync(liveRelay: relay, captureDrafts: true);
        using var coordinator = fixture.Coordinator;
        await coordinator.SubmitAsync(fixture.Agent, fixture.Owner, Request("draft-ping", "Synthetic input"));
        var content = string.Join(" ", Enumerable.Repeat("synthetic", 235)) + " synthetic-tail";
        fixture.Provider.Messages = [
            Message(1, "assistant", "text", "different rendered content") with { DeliveryContent = content }
        ];
        await fixture.Provider.NotifyAsync();
        await coordinator.WhenIdleAsync();

        var ownerId = fixture.Owner.OwnerUserId!;
        var stored = Assert.Single(await fixture.Drafts!.ListAsync(ownerId, default)).Draft;
        Assert.Equal(content, stored.Content);
        Assert.Equal("message-1", stored.OperationId);
        Assert.Equal(reason, stored.Reason);
        Assert.Equal(2, stored.Parts.Length);
        Assert.Equal(refusedPart == 2 ? "receipt-1" : null, stored.Parts[0].MessageId);
        Assert.Null(stored.Parts[1].MessageId);
        var audits = await fixture.State.ListAuditsAsync();
        Assert.DoesNotContain(audits, item => item.Metadata.ToJsonString().Contains("synthetic-tail"));
        var digests = await fixture.State.ListDigestsAsync();
        Assert.DoesNotContain(digests, item => item.Content.Contains("synthetic-tail"));

        coordinator.Dispose();
        using var reopened = Restart(fixture);
        reopened.Start();
        await reopened.WhenIdleAsync();
        Assert.Equal(refusedPart, relay.AttemptedChunks);
        Assert.Single(await fixture.Drafts.ListAsync(ownerId, default));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Held_and_unavailable_reviews_keep_separate_recoverable_drafts(bool unavailable)
    {
        var fixture = await CreateAsync(captureDrafts: true);
        using var coordinator = fixture.Coordinator;
        await coordinator.SubmitAsync(fixture.Agent, fixture.Owner, Request("draft-ping", "Synthetic input"));
        fixture.Sentinel.Decide = _ => unavailable ? UntrustedContentVerdict.Unavailable() : TestSentinel.Leak;
        var content = "synthetic-start " + new string('x', 430) + " synthetic-tail";
        fixture.Provider.Messages = [Message(1, "assistant", "text", content)];
        await fixture.Provider.NotifyAsync();
        await coordinator.WhenIdleAsync();

        var stored = Assert.Single(await fixture.Drafts!.ListAsync(fixture.Owner.OwnerUserId!, default)).Draft;
        Assert.Equal(unavailable ? "sentinel_unavailable" : "sentinel_held", stored.Reason);
        Assert.Equal(content, stored.Content);
        Assert.Null(Assert.Single(stored.Parts).MessageId);
        Assert.DoesNotContain(fixture.Relay.Requests, item => item.Body.Contains("synthetic-start"));
        var notice = Assert.Single(await fixture.State.ListDigestsAsync(), item => item.Type == "owner_notice");
        Assert.DoesNotContain("synthetic-tail", notice.Content);
    }

    [Fact]
    public async Task Held_brief_preserves_original_draft_without_adding_text_to_existing_history()
    {
        var fixture = await CreateAsync(captureDrafts: true);
        using var coordinator = fixture.Coordinator;
        fixture.Sentinel.Decide = _ => TestSentinel.Leak;
        var runtime = new PublicAgentRuntime(new CountingModel("unused"), new AgentShareableStores(root),
            new RelayClientFactory(new FixedHttpClientFactory(fixture.Relay), fixture.State),
            new OutboundFilter(new SecretScanner()), fixture.State, new NullDigestSink(), coordinator,
            new CommonsOutboundReview(fixture.Sentinel), fixture.Drafts);
        const string content = "Synthetic brief body";
        var result = await runtime.PostBriefAsync(new("showcase", content, "Synthetic title"), new(AgentId, "test"));

        Assert.Equal("sentinel_held", result.Reason);
        var stored = Assert.Single(await fixture.Drafts!.ListAsync(fixture.Owner.OwnerUserId!, default)).Draft;
        Assert.Equal(content, stored.Content);
        Assert.Equal("Synthetic title", stored.Title);
        Assert.Equal("brief", stored.Kind);
        var history = Assert.Single(await fixture.State.ListBriefsAsync());
        Assert.Equal(CommonsStateStore.ContentHash(content), history.ContentHash);
        Assert.DoesNotContain(content, System.Text.Json.JsonSerializer.Serialize(history));
    }

    private sealed class DraftTestRelay(string reason, int refusedPart) : HttpMessageHandler
    {
        private readonly HttpMessageInvoker fallback = new(new MultiAgentRelayHandler("Alice"));
        public int AttemptedChunks { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath == "/v1/posts")
            {
                var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!;
                if (((string?)body["idempotencyKey"])?.StartsWith("commons-settled-", StringComparison.Ordinal) == true)
                {
                    var part = ++AttemptedChunks;
                    return part == refusedPart
                        ? Reply(System.Net.HttpStatusCode.Forbidden, new { decision = "rejected", reason })
                        : Reply(System.Net.HttpStatusCode.OK, new { decision = "posted", messageId = $"receipt-{part}" });
                }
            }
            return await fallback.SendAsync(request, ct);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) fallback.Dispose();
            base.Dispose(disposing);
        }

        private static HttpResponseMessage Reply(System.Net.HttpStatusCode status, object body)
            => new(status) { Content = System.Net.Http.Json.JsonContent.Create(body) };
    }
}
