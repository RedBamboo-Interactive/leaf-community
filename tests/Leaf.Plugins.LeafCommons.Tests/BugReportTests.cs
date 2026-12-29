using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Leaf.Sdk;
using Leaf.Sdk.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SkiaSharp;
using Xunit;

namespace Leaf.Plugins.LeafCommons.Tests;

/// <summary>Bug reports over real HTTP, because who may send one is decided there.</summary>
public sealed class BugReportTests
{
    private const string AgentId = "a7b059ac-f678-8b58-819b-1bcf3acb22db";
    private const string Discussion = "disc-1";
    private const string Path = "/api/apps/leaf-commons/bug-reports";

    [Fact]
    public async Task An_Agent_writes_a_report_and_only_its_person_can_send_it()
    {
        await using var host = await Host.StartAsync();
        var picture = host.AddPicture();
        var created = await host.AsAgent().PostAsJsonAsync(Path, new
        {
            title = "Database: the type filter loses focus",
            whatHappens = "Typing drops focus after each letter. Focus should stay in the box.",
            steps = new[] { "Open Database", "Type two letters in the filter" },
            since = "Yesterday's update",
            page = "http://127.0.0.1:18804/database/entities?q=private+search",
            browser = "Chrome 143",
            images = new[] { new { asset = $"/api/assets/{picture}", description = "The filter box" } },
        });
        Assert.Equal(HttpStatusCode.Accepted, created.StatusCode);
        var id = (string)(await Json(created))["id"]!;
        Assert.Empty(host.Relay.Posts);

        // The Agent may read what became of it. Every way to send is closed to it.
        var own = await host.AsAgent().GetFromJsonAsync<JsonObject>($"{Path}?discussionId={Discussion}");
        Assert.Equal("waiting", (string?)Assert.Single(own!["items"]!.AsArray())!["state"]);
        var shown = await host.ShownAsync();
        foreach (var action in new[] { "send", "discard" })
        foreach (var client in new[] { host.AsAgent(), host.AsLoopback(), host.AsPerson("someone-else"), host.AsNobody() })
        {
            var refused = await client.PostAsJsonAsync($"{Path}/{id}/{action}", new { version = (string)shown["version"]! });
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        }
        Assert.Empty(host.Relay.Posts);

        Assert.Equal("The filter box", (string?)shown["images"]![0]!["description"]);
        var preview = await host.AsPerson().GetAsync((string)shown["images"]![0]!["url"]!);
        var previewBytes = await preview.Content.ReadAsByteArrayAsync();

        var sent = await host.DecideAsync(shown, "send");
        Assert.Equal("sent", (string?)sent["state"]);
        Assert.Equal("https://discord.com/channels/1539243753775042630/post-1", (string?)sent["url"]);
        var post = Assert.Single(host.Relay.Posts);
        Assert.Equal("workstreams-id", (string?)post.Body["channelId"]);
        Assert.Equal("Database: the type filter loses focus", (string?)post.Body["title"]);
        var content = (string)post.Body["content"]!;
        Assert.StartsWith("Typing drops focus after each letter.", content);
        Assert.Contains("**Steps**\n1. Open Database\n2. Type two letters in the filter", content);
        Assert.Contains("**Since** Yesterday's update", content);
        Assert.Contains(" · /database/entities · ", content);
        Assert.Contains("Chrome 143", content);
        Assert.DoesNotContain("private+search", content);
        // What the card showed is what went out, byte for byte.
        Assert.Equal(previewBytes, Assert.Single(post.Files));
        Assert.Equal("The filter box", (string?)post.Body["images"]![0]!["description"]);

        Assert.Equal("sent", (string?)(await host.DecideAsync(shown, "send"))["state"]);
        Assert.Single(host.Relay.Posts);
    }

    [Fact]
    public async Task A_new_version_closes_the_old_card()
    {
        await using var host = await Host.StartAsync();
        var first = await host.WriteAsync("First title");
        var old = await host.ShownAsync();
        var second = await host.WriteAsync("Second title", replaces: first);
        Assert.NotEqual(first, second);

        var items = await host.ListAsync();
        Assert.Equal(["replaced", "waiting"], items.Select(item => (string?)item!["state"]));
        var refused = await host.AsPerson().PostAsJsonAsync($"{Path}/{first}/send", new { version = (string)old["version"]! });
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Empty(host.Relay.Posts);
        Assert.Equal("sent", (string?)(await host.DecideAsync(items[1]!, "send"))["state"]);
        Assert.Equal("Second title", (string?)Assert.Single(host.Relay.Posts).Body["title"]);

        var late = await host.AsAgent().PostAsJsonAsync(Path, new { title = "Third", whatHappens = "Text.", replaces = second });
        Assert.Equal("report_already_decided", (string?)(await Json(late))["error"]);
        Assert.Equal(2, (await host.ListAsync()).Count);
    }

    [Fact]
    public async Task A_decision_needs_the_version_on_screen_and_a_discarded_report_stays_unsent()
    {
        await using var host = await Host.StartAsync();
        var id = await host.WriteAsync("A title");
        var guessed = await host.AsPerson().PostAsJsonAsync($"{Path}/{id}/send", new { version = "another" });
        Assert.Equal(HttpStatusCode.Conflict, guessed.StatusCode);
        var shown = await host.ShownAsync();
        Assert.Equal("discarded", (string?)(await host.DecideAsync(shown, "discard"))["state"]);
        var refused = await host.AsPerson().PostAsJsonAsync($"{Path}/{id}/send", new { version = (string)shown["version"]! });
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Empty(host.Relay.Posts);
    }

    [Fact]
    public async Task The_same_report_twice_is_one_card()
    {
        await using var host = await Host.StartAsync();
        Assert.Equal(await host.WriteAsync("A title"), await host.WriteAsync("A title"));
        Assert.Single(await host.ListAsync());
        Assert.Single(host.Sentinel.Requests);
    }

    [Theory]
    [InlineData("I saw it in C:\\Users\\somebody\\AppData\\log.txt.")]
    [InlineData("Write to someone@example.org about it.")]
    [InlineData("The Zebrafish project shows it.")]
    [InlineData("It says canary-7731 there.")]
    [InlineData("See https://intranet.example.org/page for more.")]
    public async Task Private_text_never_becomes_a_card(string text)
    {
        await using var host = await Host.StartAsync();
        var refused = await host.AsAgent().PostAsJsonAsync(Path, new { title = "A title", whatHappens = text });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, refused.StatusCode);
        var body = await Json(refused);
        Assert.Equal("private_content", (string?)body["error"]);
        Assert.DoesNotContain("Zebrafish", (string)body["message"]!, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(await host.ListAsync());
        Assert.Empty(host.Sentinel.Requests);
    }

    [Fact]
    public async Task A_personal_word_added_later_still_stops_the_send()
    {
        await using var host = await Host.StartAsync();
        await host.WriteAsync("A title", "The Heron panel is empty.");
        var shown = await host.ShownAsync();
        await host.SetPersonalWordsAsync("Heron");
        var refused = await host.AsPerson().PostAsJsonAsync($"{Path}/{shown["id"]}/send", new { version = (string)shown["version"]! });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, refused.StatusCode);
        Assert.Empty(host.Relay.Posts);
    }

    [Theory]
    [InlineData("Open /database/entities, then /apps/nova/chat.", null)]
    [InlineData("It fails in D:\\RedLeaf\\Logs\\redleaf.log at line 12.", null)]
    [InlineData("POST /api/entities answers 500, see /opt/redleaf/logs.", null)]
    [InlineData("See https://github.com/RedBamboo-Interactive/redleaf-releases/blob/main/docs/Guide2026.md", null)]
    [InlineData("It writes to %USERPROFILE%\\RedLeaf and C:\\Users\\<name>\\RedLeaf.", null)]
    [InlineData("D:\\Users\\somebody\\x", "user-profile-path")]
    [InlineData("\"path\":\"C:\\\\Users\\\\somebody\\\\x\"", "user-profile-path")]
    [InlineData("/home/somebody/.config", "user-profile-path")]
    [InlineData("\\\\office-server\\share\\x", "network-path")]
    [InlineData("https://github.com.example.org/x", "link")]
    [InlineData("sk-proj-abcdefghijklmnopqrstuvwxyz123456", "secret:provider-key")]
    public void The_report_filter_allows_product_paths_and_nothing_personal(string text, string? rule)
        => Assert.Equal(rule, new OutboundFilter(new SecretScanner()).CheckBugReport(text, [], []).Rule);

    [Fact]
    public void Other_posts_keep_the_strict_path_rule()
    {
        var filter = new OutboundFilter(new SecretScanner());
        Assert.Equal("absolute-path", filter.Check("Open /database/entities now", [], []).Rule);
        Assert.Equal("absolute-path", filter.Check("In D:\\RedLeaf\\Logs", [], []).Rule);
    }

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(false, false, false)]
    public async Task The_review_knows_it_is_a_bug_report_and_its_answer_is_shown(bool answers, bool available, bool held)
    {
        await using var host = await Host.StartAsync();
        host.Sentinel.Decide = _ => answers ? TestSentinel.Leak : UntrustedContentVerdict.Unavailable();
        await host.WriteAsync("A title");
        var request = Assert.Single(host.Sentinel.Requests);
        Assert.Equal(BugReportService.Audience, request.Audience);
        Assert.InRange(BugReportService.Audience.Length, 1, UntrustedContentReviewRequest.MaxAudienceLength);
        Assert.Equal(UntrustedContentDirection.Outbound, request.Direction);
        Assert.False(request.AudienceIsOwner);

        var shown = await host.ShownAsync();
        Assert.Equal(available, (bool)shown["review"]!["available"]!);
        Assert.Equal(held, (bool)shown["review"]!["held"]!);
        // The person read it, warning included, so it is theirs to send.
        Assert.Equal("sent", (string?)(await host.DecideAsync(shown, "send"))["state"]);
    }

    [Fact]
    public async Task Trying_again_after_a_lost_answer_does_not_post_twice()
    {
        await using var host = await Host.StartAsync();
        await host.WriteAsync("A title");
        host.Relay.LoseNextAnswer = true;
        var lost = await host.DecideAsync(await host.ShownAsync(), "send");
        Assert.Equal("unconfirmed", (string?)lost["state"]);
        Assert.Equal("sent", (string?)(await host.DecideAsync(lost, "send"))["state"]);
        Assert.Single(host.Relay.Posts);
    }

    [Fact]
    public async Task A_refused_report_waits_again_with_the_reason()
    {
        await using var host = await Host.StartAsync();
        await host.WriteAsync("A title");
        host.Relay.Refusal = "pii_phone";
        var refused = await host.DecideAsync(await host.ShownAsync(), "send");
        Assert.Equal("waiting", (string?)refused["state"]);
        Assert.Equal("pii_phone", (string?)refused["problem"]);
        host.Relay.Refusal = null;
        Assert.Equal("sent", (string?)(await host.DecideAsync(refused, "send"))["state"]);
    }

    [Fact]
    public async Task A_picture_that_changed_since_it_was_shown_is_not_sent()
    {
        await using var host = await Host.StartAsync();
        await host.WriteAsync("A title", picture: host.AddPicture());
        var shown = await host.ShownAsync();
        foreach (var stored in host.Assets.Files.Keys.Where(key => key.StartsWith("stable-", StringComparison.Ordinal)).ToArray())
            host.Assets.Files[stored] = new(Encode(SKEncodedImageFormat.Png, SKColors.Red), "image/png");
        var refused = await host.AsPerson().PostAsJsonAsync($"{Path}/{shown["id"]}/send", new { version = (string)shown["version"]! });
        Assert.Equal("picture_changed", (string?)(await Json(refused))["error"]);
        Assert.Equal(HttpStatusCode.NotFound, (await host.AsPerson().GetAsync((string)shown["images"]![0]!["url"]!)).StatusCode);
        Assert.Empty(host.Relay.Posts);
    }

    [Fact]
    public void A_picture_keeps_its_pixels_and_loses_everything_else()
    {
        var jpeg = Encode(SKEncodedImageFormat.Jpeg, SKColors.Teal);
        var note = Encoding.ASCII.GetBytes("Exif\0\0GPS 46.5 6.6 home");
        byte[] tagged = [.. jpeg[..2], 0xff, 0xe1, 0, (byte)(note.Length + 2), .. note, .. jpeg[2..]];
        Assert.Contains("GPS 46.5", Encoding.ASCII.GetString(tagged));
        var clean = BugReportService.PixelsOnly(tagged, "image/jpeg")!;
        Assert.DoesNotContain("GPS", Encoding.ASCII.GetString(clean));
        Assert.Null(CommonsImages.Problem(clean, out var type));
        Assert.Equal("image/jpeg", type);
    }

    [Fact]
    public async Task An_Agent_with_its_own_bot_reports_through_it()
    {
        await using var host = await Host.StartAsync(connected: false, bot: true);
        await host.WriteAsync("A title", picture: host.AddPicture());
        var shown = await host.ShownAsync();
        var sent = await host.DecideAsync(shown, "send");
        Assert.Equal("sent", (string?)sent["state"]);
        Assert.Equal("https://discord.com/channels/1539243753775042630/bot-post", (string?)sent["url"]);
        var post = Assert.Single(host.Bot.Posts);
        Assert.Equal("owner-1", post.OwnerUserId);
        Assert.Equal("The box", Assert.Single(post.Images).Description);
        Assert.Empty(host.Relay.Posts);
    }

    [Fact]
    public async Task Without_a_connection_nothing_is_written_and_setup_says_so()
    {
        await using var host = await Host.StartAsync(connected: false);
        var refused = await host.AsAgent().PostAsJsonAsync(Path, new { title = "A title", whatHappens = "Text." });
        Assert.Equal("agent_not_connected", (string?)(await Json(refused))["error"]);
        Assert.False((bool)(await host.AsPerson().GetFromJsonAsync<JsonObject>($"{Path}/setup"))!["ready"]!);

        await using var ready = await Host.StartAsync();
        var setup = await ready.AsPerson().GetFromJsonAsync<JsonObject>($"{Path}/setup");
        Assert.Equal(AgentId, (string?)setup!["agentId"]);
        Assert.Equal("owner_only", (string?)(await ready.AsPerson("someone-else")
            .GetFromJsonAsync<JsonObject>($"{Path}/setup"))!["reason"]);
    }

    [Fact]
    public async Task An_Agent_reads_only_the_reports_of_its_own_discussion()
    {
        await using var host = await Host.StartAsync();
        await host.WriteAsync("A title");
        Assert.Equal(HttpStatusCode.Forbidden, (await host.AsAgent("disc-2").GetAsync($"{Path}?discussionId={Discussion}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await host.AsPerson("someone-else").GetAsync($"{Path}?discussionId={Discussion}")).StatusCode);
        // The words are protected at rest; the pictures stay visible to asset collection.
        await host.WriteAsync("With a picture", picture: host.AddPicture());
        var rows = await host.Entities.QueryAsync(new EntityQuery { TypeSlug = BugReportStore.EntityType });
        Assert.All(rows, row => Assert.DoesNotContain("With a picture", row.Data.ToJsonString()));
        Assert.Contains(rows, row => row.Data["images"]!.AsArray().Any(url => ((string)url!).StartsWith("/api/assets/stable-", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task A_public_conversation_cannot_file_a_report()
    {
        await using var host = await Host.StartAsync();
        var refused = await host.AsAgent(external: true).PostAsJsonAsync(Path, new { title = "A title", whatHappens = "Text." });
        Assert.Equal("private_discussion_required", (string?)(await Json(refused))["error"]);
    }

    [Theory]
    [InlineData("https://leaf.example/apps/nova/chat/12?draft=x#y", "/apps/nova/chat/12")]
    [InlineData("/database/entities?q=x", "/database/entities")]
    [InlineData("database", null)]
    public void A_page_is_only_its_path(string page, string? expected)
        => Assert.Equal(expected, BugReportService.PagePath(page));

    [Fact]
    public void Characters_nobody_could_see_are_dropped()
        => Assert.Equal("Visible text 👩‍💻", BugReportService.Block("Vis\u200Bible\u202E text\U000E0041 👩‍💻\0"));

    private static async Task<JsonObject> Json(HttpResponseMessage response)
        => (await response.Content.ReadFromJsonAsync<JsonObject>())!;

    private static byte[] Encode(SKEncodedImageFormat format, SKColor color)
    {
        using var bitmap = new SKBitmap(24, 16);
        bitmap.Erase(color);
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(format, 90);
        return data.ToArray();
    }

    private sealed class Host : IAsyncDisposable
    {
        private readonly WebApplication app;
        public MemoryEntityStore Entities { get; }
        public MemoryAssets Assets { get; } = new();
        public TestSentinel Sentinel { get; } = new();
        public PostRelay Relay { get; } = new();
        public FakeForums Bot { get; } = new();
        private CommonsStateStore State { get; }

        private Host(WebApplication app, MemoryEntityStore entities, CommonsStateStore state)
            => (this.app, Entities, State) = (app, entities, state);

        public static async Task<Host> StartAsync(bool connected = true, bool bot = false)
        {
            var entities = new MemoryEntityStore();
            entities.Seed(Guid.Parse(AgentId), "agent", "Nova", "nova", new JsonObject { ["owner_id"] = "owner-1" });
            var state = new CommonsStateStore(entities);
            await state.SaveOwnerSettingsAsync(Owner("Zebrafish"));
            await state.SavePublicAgentAsync(new(null, AgentId, "Nova", connected, connected ? "credential" : null,
                connected ? "active" : "suspended", null, new ConversationSwitches(), [], EnvoyId: "envoy-1"));

            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            var app = default(WebApplication);
            Host? host = null;
            builder.Services.AddHttpContextAccessor();
            builder.Services.AddSingleton<IAuthContext, HeaderAuth>();
            builder.Services.AddSingleton(state);
            builder.Services.AddSingleton(_ => new BugReportService(
                new BugReportStore(entities, new EphemeralDataProtectionProvider()), state, new AgentDirectory(entities),
                new RelayClientFactory(new FixedHttpClientFactory(host!.Relay), state), new OutboundFilter(new SecretScanner()),
                new CommonsOutboundReview(host.Sentinel), host.Assets, bot ? host.Bot : null));
            app = builder.Build();
            host = new(app, entities, state);
            app.Use((context, next) =>
            {
                if (context.Request.Headers["X-Test-User"].FirstOrDefault() is { } raw)
                {
                    var user = JsonNode.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(raw)))!.AsObject();
                    context.User = new(new ClaimsIdentity(user["claims"]!.AsObject()
                        .Select(claim => new Claim(claim.Key, (string)claim.Value!)), (string)user["scheme"]!));
                }
                return next(context);
            });
            BugReportEndpoints.Map(app.MapGroup("/api/apps/leaf-commons"));
            await app.StartAsync();
            return host;
        }

        private static CommonsOwnerSettings Owner(params string[] words)
            => new(null, CommonsRelayDefaults.ProductionBaseUrl, "Alice", words, ["canary-7731"], [], "owner-1", "Alice");

        public Task SetPersonalWordsAsync(params string[] words) => State.SaveOwnerSettingsAsync(Owner(words));

        public string AddPicture()
        {
            var id = $"{Guid.NewGuid()}.png";
            Assets.Files[id] = new(Encode(SKEncodedImageFormat.Png, SKColors.Teal), "image/png");
            return id;
        }

        public HttpClient AsAgent(string discussion = Discussion, bool external = false)
        {
            JsonArray context = [new JsonObject { ["kind"] = "discussion", ["id"] = discussion }];
            if (external) context.Add(new JsonObject { ["kind"] = "external-conversation", ["id"] = "thread" });
            return Client("Bearer", new()
            {
                ["sub"] = "owner-1", ["sid"] = "session-1", ["token_use"] = "execution",
                ["execution_identity"] = new JsonObject
                {
                    ["actor"] = new JsonObject { ["kind"] = "agent", ["entityId"] = AgentId },
                    ["beneficiary"] = new JsonObject { ["kind"] = "user", ["id"] = "owner-1" },
                    ["context"] = context,
                }.ToJsonString(),
            });
        }

        public HttpClient AsPerson(string id = "owner-1") => Client("Bearer", new() { ["sub"] = id, ["sid"] = "session-1" });
        public HttpClient AsLoopback() => Client("LocalDefault", new() { ["sub"] = "owner-1", ["sid"] = "session-1" });
        public HttpClient AsNobody() => new() { BaseAddress = new(app.Urls.Single()) };

        private HttpClient Client(string scheme, JsonObject claims)
        {
            var client = AsNobody();
            client.DefaultRequestHeaders.Add("X-Test-User", Convert.ToBase64String(Encoding.UTF8.GetBytes(
                new JsonObject { ["scheme"] = scheme, ["claims"] = claims }.ToJsonString())));
            return client;
        }

        public async Task<string> WriteAsync(string title, string text = "It stays empty. It should fill.",
            string? replaces = null, string? picture = null)
        {
            var response = await AsAgent().PostAsJsonAsync(Path, new
            {
                title, whatHappens = text, replaces,
                images = picture is null ? null : new[] { new { asset = picture, description = "The box" } },
            });
            var body = await Json(response);
            Assert.True(response.StatusCode == HttpStatusCode.Accepted, body.ToJsonString());
            return (string)body["id"]!;
        }

        public async Task<JsonArray> ListAsync()
            => (await AsPerson().GetFromJsonAsync<JsonObject>($"{Path}?discussionId={Discussion}"))!["items"]!.AsArray();

        public async Task<JsonNode> ShownAsync() => Assert.Single(await ListAsync())!;

        public async Task<JsonObject> DecideAsync(JsonNode report, string action)
        {
            var response = await AsPerson().PostAsJsonAsync($"{Path}/{report["id"]}/{action}",
                new { version = (string)report["version"]! });
            var body = await Json(response);
            Assert.True(response.IsSuccessStatusCode, body.ToJsonString());
            return body;
        }

        public async ValueTask DisposeAsync()
        {
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }

    private sealed class HeaderAuth(IHttpContextAccessor accessor) : IAuthContext
    {
        public string? UserId => accessor.HttpContext?.User.FindFirstValue("sub");
        public string? Email => null;
        public IReadOnlyList<string> Roles => [];
        public bool IsInRole(string role) => false;
    }

    private sealed class FakeForums : IAgentForumPosts
    {
        public List<AgentForumPostRequest> Posts { get; } = [];

        public Task<AgentForum?> FindForumAsync(string ownerUserId, string agentEntityId, string guildId,
            string forumName, CancellationToken ct = default)
            => Task.FromResult<AgentForum?>(ownerUserId == "owner-1" && agentEntityId == AgentId
                ? new("bot-1", guildId, "Leaf", "forum-1", forumName) : null);

        public Task<AgentForumPost> CreateApprovedPostAsync(
            AgentForum forum, AgentForumPostRequest request, CancellationToken ct = default)
        {
            Posts.Add(request);
            return Task.FromResult(new AgentForumPost("bot-post"));
        }
    }

    /// <summary>The relay's two routes a report uses, with its idempotency.</summary>
    private sealed class PostRelay : HttpMessageHandler
    {
        private readonly Dictionary<string, object> receipts = [];
        public List<(JsonObject Body, List<byte[]> Files)> Posts { get; } = [];
        public bool LoseNextAnswer { get; set; }
        public string? Refusal { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri!.AbsolutePath == "/v1/channels")
                return Answer(new
                {
                    channels = new object[]
                    {
                        new { id = "consult-id", name = "agent-consult", kind = "forum" },
                        new { id = "workstreams-id", name = "workstreams", kind = "forum" },
                    },
                    defaultChannelId = "consult-id",
                });
            var files = new List<byte[]>();
            JsonObject body;
            if (request.Content is MultipartFormDataContent form)
            {
                var parts = form.ToArray();
                body = JsonNode.Parse(await parts[0].ReadAsStringAsync(ct))!.AsObject();
                foreach (var part in parts[1..]) files.Add(await part.ReadAsByteArrayAsync(ct));
            }
            else
            {
                body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!.AsObject();
            }
            var key = (string)body["idempotencyKey"]!;
            if (receipts.TryGetValue(key, out var receipt)) return Answer(receipt);
            if (Refusal is not null)
                return Answer(receipts[key] = new { decision = "rejected", reason = Refusal }, HttpStatusCode.Forbidden);
            Posts.Add((body, files));
            receipts[key] = new { decision = "posted", messageId = $"message-{Posts.Count}", threadId = $"post-{Posts.Count}" };
            if (!LoseNextAnswer) return Answer(receipts[key]);
            LoseNextAnswer = false;
            throw new HttpRequestException("The answer was lost.");
        }

        private static HttpResponseMessage Answer(object payload, HttpStatusCode status = HttpStatusCode.OK)
            => new(status) { Content = JsonContent.Create(payload) };
    }
}
