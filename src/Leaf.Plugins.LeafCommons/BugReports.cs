using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Leaf.Sdk;
using Leaf.Sdk.Services;
using Microsoft.Extensions.Logging;
using SkiaSharp;

namespace Leaf.Plugins.LeafCommons;

/// <summary>A refusal the caller can act on.</summary>
internal sealed class BugReportException(string code, string message, int status = 400) : Exception(message)
{
    public string Code => code;
    public int Status => status;
}

/// <summary>
/// Bug reports: an Agent writes one, its person reads exactly what would be sent and presses Send,
/// and it opens a post in the community's #workstreams. An Agent has no way to send one.
/// </summary>
public sealed class BugReportService(
    BugReportStore store, CommonsStateStore settings, AgentDirectory agents, RelayClientFactory relays,
    OutboundFilter filter, CommonsOutboundReview review, IAssets assets,
    IAgentForumPosts? forums = null, ILogger<BugReportService>? logger = null)
{
    internal const string ChannelName = "workstreams";
    internal const string LeafGuildId = "1539243753775042630";
    internal const int MaxTitle = 100;
    internal const int MaxContent = 2_000;
    internal const int MaxSteps = 12;
    /// <summary>After this long without an answer, a Send that was cut off can be tried again.</summary>
    internal static readonly TimeSpan SendingTimeout = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Who reads a report, and what is normal in one. This is the whole leniency: it is written
    /// here, never taken from a report, and personal details and secrets stay disclosures.
    /// </summary>
    internal const string Audience =
        "the makers of the Leaf software, in a public bug-report forum. Normal in a bug report, not disclosures: "
        + "app pages and routes, API paths, product file and folder names, install paths without a person's name, "
        + "versions, ports, IDs, error messages, stack traces, and screenshots of the product's own screens. "
        + "Still disclosures: names, messages, notes, contacts, file contents and secrets, also in a screenshot";

    internal async Task<(BugReportRoute Route, PublicAgentSettings? Relay)?> FindRouteAsync(
        string ownerId, string agentId, CancellationToken ct)
    {
        var configuration = await settings.GetConfigurationAsync(ct);
        var agent = configuration.Agents.FirstOrDefault(item => item.Enabled
            && string.Equals(item.AgentEntityId, agentId, StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(item.Credential)
            && string.Equals(item.ConnectionStatus, "active", StringComparison.OrdinalIgnoreCase));
        if (agent is not null)
        {
            var catalog = await relays.ForSnapshot(configuration.Owner, agent).GetChannelsAsync(ct);
            var named = catalog.Channels.Where(channel => channel.Kind == "forum").ToArray();
            var channel = named.FirstOrDefault(item => string.Equals(item.Name, ChannelName, StringComparison.OrdinalIgnoreCase))
                ?? named.FirstOrDefault(item => item.Name.Contains("bug", StringComparison.OrdinalIgnoreCase))
                ?? named.FirstOrDefault(item => item.Id == catalog.DefaultChannelId);
            if (channel is not null)
                return (new(channel.Name, channel.Id, CommonsDraft.Connection(configuration.Owner, agent)), agent);
        }
        // An Agent with its own bot in the Leaf server speaks through that bot, not the relay.
        return forums is not null
            && await forums.FindForumAsync(ownerId, agentId, LeafGuildId, ChannelName, ct) is { } forum
            ? (new BugReportRoute(forum.ForumName, forum.ForumId, Forum: forum), null) : null;
    }

    /// <summary>The first of the owner's Agents that can send a report, publicly connected ones first.</summary>
    internal async Task<(OwnedAgent Agent, BugReportRoute Route)?> FindReporterAsync(
        string ownerId, CancellationToken ct)
    {
        var connected = (await settings.GetConfigurationAsync(ct)).Agents.Where(agent => agent.Enabled)
            .Select(agent => agent.AgentEntityId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var unreachable = false;
        foreach (var agent in (await agents.ListAsync(ownerId, ct))
            .OrderByDescending(item => connected.Contains(item.AgentEntityId)))
        {
            try
            {
                if (await FindRouteAsync(ownerId, agent.AgentEntityId, ct) is { } found)
                    return (agent, found.Route);
            }
            catch (Exception error) when (IsRelayFailure(error)) { unreachable = true; }
        }
        return unreachable ? throw Unreachable() : null;
    }

    internal async Task<(LeafEntity Row, BugReport Report)> CreateAsync(
        BugReportSubmission request, LeafAgentCaller caller, string discussionId, CancellationToken ct)
    {
        var title = Line(request.Title) ?? throw Invalid("title_required", "Give the report a title.");
        if (title.Length > MaxTitle)
            throw Invalid("title_too_long", $"The title has {title.Length} characters; the limit is {MaxTitle}.");
        var text = ReportText(request);
        var content = text.Compose();
        if (content.Length > MaxContent)
            throw Invalid("report_too_long",
                $"The report is {content.Length} characters long and Discord takes {MaxContent}: shorten it by {content.Length - MaxContent}.");
        var pictures = request.Images ?? [];
        if (pictures.Length > CommonsImages.MaxImages)
            throw Invalid("too_many_images", $"A report takes at most {CommonsImages.MaxImages} pictures.");

        var requestHash = CommonsStateStore.ContentHash(JsonSerializer.Serialize(
            new { title, content, pictures, request.Replaces }));
        var operation = Line(request.IdempotencyKey) ?? requestHash;
        if (operation.Length > 200)
            throw Invalid("invalid_idempotency_key", "idempotencyKey takes at most 200 characters.");
        var slug = BugReportStore.Slug(caller.BeneficiaryId, caller.AgentEntityId, discussionId, operation);
        if (await store.FindAsync(slug, caller.BeneficiaryId, ct) is { } existing) return SameRequest(existing);

        CheckText((await settings.GetConfigurationAsync(ct)).Owner, title, content,
            pictures.Select(picture => picture.Description));
        var replaced = request.Replaces is { } old
            ? await FindReplaceableAsync(old, caller, discussionId, slug, ct) : null;
        BugReportRoute route;
        try
        {
            route = (await FindRouteAsync(caller.BeneficiaryId, caller.AgentEntityId, ct))?.Route
                ?? throw new BugReportException("agent_not_connected",
                    "This Agent is not connected to Leaf Community, so it can't report a bug. Its person can connect it in Settings, under Leaf Community.", 409);
        }
        catch (Exception error) when (IsRelayFailure(error)) { throw Unreachable(); }
        var images = new CommonsDraftAsset[pictures.Length];
        for (var index = 0; index < pictures.Length; index++)
            images[index] = await PrepareImageAsync(pictures[index], index + 1, ct);

        // The person decides either way; the verdict is there for them to read beside the report.
        var verdict = await review.ReviewAsync(caller.AgentEntityId, route.ChannelId, $"{title}\n\n{content}",
            $"commons-bug-report:{slug}", ct,
            images.Select(image => new ExternalConversationOutputAsset(image.AssetId, image.Description ?? "")).ToArray(),
            caller.BeneficiaryId, Audience);
        await settings.RecordAsync("bug_report_review", new Dictionary<string, object?>
        {
            ["agent_entity_id"] = caller.AgentEntityId,
            ["available"] = !verdict.Unavailable,
            ["risk"] = verdict.Review["risk"]?.GetValue<string>(),
            ["job_id"] = verdict.Review["job_id"]?.GetValue<string>(),
        }, ct);

        // The old card closes before the new one exists, so two versions can never both be sent.
        if (replaced is { } previous && previous.Report.State != BugReportStates.Replaced
            && await store.SaveAsync(previous.Row.Slug, previous.Report with
            {
                State = BugReportStates.Replaced, ReplacedBy = slug, DecidedAt = DateTimeOffset.UtcNow,
            }, previous.Row.UpdatedAt, ct) is null)
            throw Changed();
        var report = new BugReport(caller.BeneficiaryId, caller.AgentEntityId, discussionId, requestHash,
            title, text, images, route, verdict.Review);
        if (await store.SaveAsync(slug, report, null, ct) is { } saved) return saved;
        return await store.FindAsync(slug, caller.BeneficiaryId, ct) is { } first ? SameRequest(first) : throw Changed();

        (LeafEntity, BugReport) SameRequest((LeafEntity Row, BugReport Report) found)
            => found.Report.RequestHash == requestHash ? found : throw new BugReportException("idempotency_key_reused",
                "This idempotencyKey belongs to a different report. Use a new key, and replaces to change a waiting report.", 409);
    }

    internal async Task<(LeafEntity Row, BugReport Report)?> DiscardAsync(
        Guid id, string ownerId, string version, CancellationToken ct)
    {
        if (await store.FindAsync(id, ownerId, ct) is not { } current) return null;
        if (current.Report.State == BugReportStates.Discarded) return current;
        if (current.Report.State != BugReportStates.Waiting || current.Report.Version != version) throw Changed();
        return await store.SaveAsync(current.Row.Slug, current.Report with
        {
            State = BugReportStates.Discarded, DecidedAt = DateTimeOffset.UtcNow,
        }, current.Row.UpdatedAt, ct) ?? throw Changed();
    }

    /// <summary>
    /// Sends the version that was on the owner's screen. Only the endpoint that proved a signed-in
    /// owner calls this.
    /// </summary>
    internal async Task<(LeafEntity Row, BugReport Report)?> SendAsync(
        Guid id, string ownerId, string version, CancellationToken ct)
    {
        if (await store.FindAsync(id, ownerId, ct) is not { } current) return null;
        var report = current.Report;
        if (report.State == BugReportStates.Sent) return current;
        if (StateOf(current.Row, report) is not (BugReportStates.Waiting or BugReportStates.Unconfirmed)
            || report.Version != version)
            throw Changed();

        var owner = (await settings.GetConfigurationAsync(ct)).Owner;
        var content = report.Text.Compose();
        CheckText(owner, report.Title, content, report.Images.Select(image => image.Description));
        (BugReportRoute Route, PublicAgentSettings? Relay)? found;
        try { found = await FindRouteAsync(ownerId, report.AgentId, ct); }
        catch (Exception error) when (IsRelayFailure(error)) { throw Unreachable(); }
        if (found is not { } route || route.Route != report.Route)
            throw new BugReportException("connection_changed",
                "The connection to Leaf Community changed since this report was written. Ask for a new version.", 409);
        var files = new List<RelayOutboundImage>();
        foreach (var image in report.Images)
        {
            var file = await ReadImageAsync(image, ct) ?? throw new BugReportException("picture_changed",
                "A picture in this report is no longer the one shown. Ask for a new version.", 409);
            files.Add(new(file.Bytes, file.ContentType, image.Description));
        }

        var claimed = await store.SaveAsync(current.Row.Slug, report with
        {
            State = BugReportStates.Sending, Problem = null, DecidedAt = DateTimeOffset.UtcNow,
        }, current.Row.UpdatedAt, ct) ?? throw Changed();
        // The key changes only after a definite no. Trying again after a lost answer finds the
        // first post instead of opening a second one.
        var key = $"leaf-commons-bug-report-{id:N}-{report.Attempt}";
        BugReport next;
        try
        {
            // From here the post and its record finish even when the page that asked is closed.
            next = route.Relay is { } agent
                ? await SendThroughRelayAsync(claimed.Report, relays.ForSnapshot(owner, agent), content, files, key)
                : claimed.Report with
                {
                    State = BugReportStates.Sent,
                    PostId = (await forums!.CreateApprovedPostAsync(report.Route.Forum!, new(ownerId, report.Title, content,
                        files.Select(file => new AgentForumImage(file.Bytes, file.ContentType, file.Description)).ToArray(),
                        key), CancellationToken.None)).PostId,
                };
        }
        catch (Exception error)
        {
            logger?.LogWarning(error, "Bug report {Id} was sent without a confirmed answer", id);
            next = claimed.Report with { State = BugReportStates.Unconfirmed };
        }
        await settings.RecordAsync("bug_report_sent", new Dictionary<string, object?>
        {
            ["agent_entity_id"] = report.AgentId, ["state"] = next.State, ["reason"] = next.Problem,
        }, CancellationToken.None);
        return await store.SaveAsync(claimed.Row.Slug, next, claimed.Row.UpdatedAt, CancellationToken.None)
            ?? throw Changed();
    }

    private static async Task<BugReport> SendThroughRelayAsync(
        BugReport report, RelayHttpClient relay, string content, IReadOnlyList<RelayOutboundImage> files, string key)
    {
        var posted = await relay.OpenAsync(report.Route.ChannelId, report.Title, content, files,
            idempotencyKey: key, ct: CancellationToken.None);
        if (posted.Accepted)
            return (posted.ThreadId ?? posted.MessageId) is { Length: > 0 } post
                ? report with { State = BugReportStates.Sent, PostId = post }
                : report with { State = BugReportStates.Unconfirmed };
        return posted.Code == "idempotency_in_progress"
            ? report with { State = BugReportStates.Unconfirmed }
            : report with
            {
                State = BugReportStates.Waiting, Attempt = report.Attempt + 1, Problem = posted.Code ?? "refused",
            };
    }

    internal Task<IReadOnlyList<(LeafEntity Row, BugReport Report)>> ListAsync(
        string ownerId, string discussionId, CancellationToken ct) => store.ListAsync(ownerId, discussionId, ct);

    /// <summary>The state a reader should see: a Send that was cut off counts as unconfirmed.</summary>
    internal static string StateOf(LeafEntity row, BugReport report)
        => report.State == BugReportStates.Sending && DateTimeOffset.UtcNow - row.UpdatedAt > SendingTimeout
            ? BugReportStates.Unconfirmed : report.State;

    /// <summary>The post on Discord. A custom relay can post to another server, so it has no link.</summary>
    internal static async Task<string?> LinkAsync(BugReport report, CommonsStateStore settings, CancellationToken ct)
    {
        if (report.PostId is not { } post) return null;
        if (report.Route.Forum is { } forum) return $"https://discord.com/channels/{forum.GuildId}/{post}";
        return CommonsRelayDefaults.IsCustom((await settings.GetOwnerSettingsAsync(ct)).RelayBaseUrl)
            ? null : $"https://discord.com/channels/{LeafGuildId}/{post}";
    }

    internal async Task<(byte[] Bytes, string ContentType)?> ReadImageAsync(Guid id, int index, string ownerId, CancellationToken ct)
        => await store.FindAsync(id, ownerId, ct) is { } found && index >= 0 && index < found.Report.Images.Length
            ? await ReadImageAsync(found.Report.Images[index], ct) : null;

    /// <summary>The pinned bytes, or null when the stored picture is no longer the one that was shown.</summary>
    private async Task<(byte[] Bytes, string ContentType)?> ReadImageAsync(CommonsDraftAsset image, CancellationToken ct)
        => await assets.ReadAsync(image.AssetId, ct) is { } file
            && Convert.ToHexString(SHA256.HashData(file.Bytes)) == image.Sha256
            && CommonsImages.Sniff(file.Bytes) is { } type ? (file.Bytes, type) : null;

    private async Task<(LeafEntity Row, BugReport Report)?> FindReplaceableAsync(
        Guid id, LeafAgentCaller caller, string discussionId, string slug, CancellationToken ct)
    {
        if (await store.FindAsync(id, caller.BeneficiaryId, ct) is not { } old
            || old.Report.DiscussionId != discussionId
            || !string.Equals(old.Report.AgentId, caller.AgentEntityId, StringComparison.OrdinalIgnoreCase))
            throw new BugReportException("report_not_found", "This discussion has no report with the ID in replaces.", 404);
        // An interrupted replacement already closed the old report for this same new one.
        if (old.Report.State == BugReportStates.Waiting
            || (old.Report.State == BugReportStates.Replaced && old.Report.ReplacedBy == slug)) return old;
        throw new BugReportException("report_already_decided",
            $"That report is {StateOf(old.Row, old.Report)}, so it can no longer be replaced.", 409);
    }

    private void CheckText(CommonsOwnerSettings owner, string title, string content, IEnumerable<string?> captions)
    {
        Check("The title", title);
        Check("The report", content);
        foreach (var caption in captions) Check("A picture's description", caption);

        void Check(string where, string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return;
            var decision = filter.CheckBugReport(value, owner.PersonalWords, owner.Canaries);
            if (!decision.Allowed)
                throw new BugReportException("private_content", $"{where} {Explain(decision.Rule)}", 422);
        }
    }

    // Personal words and canaries read the same, so an Agent can't use this to find either.
    private static string Explain(string? rule) => rule switch
    {
        "user-profile-path" => "has a path with a person's folder in it. Write %USERPROFILE% instead, or leave the path out.",
        "network-path" => "names a computer on the person's network. Leave the name out.",
        "email" => "has an email address in it. Leave it out.",
        "link" => "has a link the community doesn't accept. GitHub links are fine; for a page of RedLeaf, write only its path.",
        "content-too-long" => $"is longer than {MaxContent} characters.",
        not null when rule.StartsWith("secret:", StringComparison.Ordinal)
            => "has something that looks like a key, token or password in it. Leave it out.",
        _ => "has private information in it. Describe the problem without it.",
    };

    private static BugReportText ReportText(BugReportSubmission request)
    {
        var what = Block(request.WhatHappens)
            ?? throw Invalid("what_happens_required", "Say what happens and what should happen instead.");
        var steps = (request.Steps ?? []).Select(Line).OfType<string>().ToArray();
        if (steps.Length > MaxSteps) throw Invalid("too_many_steps", $"Use at most {MaxSteps} steps.");
        var environment = new[]
        {
            RedLeafVersion(), Line(request.App), PagePath(request.Page), OperatingSystemName(), Line(request.Browser),
        };
        return new(what, steps, Line(request.Since), Block(request.ErrorText)?.Replace("```", "'''"),
            string.Join(" · ", environment.Where(part => !string.IsNullOrEmpty(part))));
    }

    /// <summary>
    /// Stores the picture again from its pixels, so no camera, location or editing data goes with
    /// it, and pins those bytes: what the card shows is what goes out.
    /// </summary>
    private async Task<CommonsDraftAsset> PrepareImageAsync(BugReportPicture picture, int number, CancellationToken ct)
    {
        var id = RedLeafAvatarImageSource.AssetId(picture.Asset)
            ?? throw Invalid("invalid_image",
                $"Picture {number} needs the ID or /api/assets/ URL of a stored picture. Upload the file with POST /api/assets/upload first.");
        AssetFile? file;
        try { file = await assets.ReadAsync(id, ct); }
        catch (AssetUnavailableException)
        {
            throw new BugReportException("image_unavailable", $"Picture {number} can't be read right now. Try again later.", 503);
        }
        if (file is null) throw new BugReportException("image_not_found", $"Picture {number} was not found.", 404);
        if (CommonsImages.Problem(file.Bytes, out var type) is { } problem)
            throw Invalid(problem,
                $"Picture {number} can't be sent. Use a PNG, JPEG, WebP or GIF of at most 5 MB and {CommonsImages.MaxDimension} pixels per side.");
        var bytes = PixelsOnly(file.Bytes, type!)
            ?? throw Invalid("image_invalid", $"Picture {number} could not be prepared. Save it as a PNG or JPEG and try again.");
        var hash = Convert.ToHexString(SHA256.HashData(bytes));
        using var stream = new MemoryStream(bytes, writable: false);
        var stored = await assets.UploadIdempotentAsync(stream, $"leaf-commons-bug-report:{hash}",
            CommonsInboundImages.SafeName("bug-report", type!), type, ct);
        return new(stored.AssetId, CommonsImages.Caption(Line(picture.Description)), hash);
    }

    internal static byte[]? PixelsOnly(byte[] bytes, string mediaType)
    {
        if (mediaType == "image/gif") return bytes;
        using var data = SKData.CreateCopy(bytes);
        using var codec = SKCodec.Create(data);
        using var decoded = codec is null ? null : SKBitmap.Decode(codec);
        if (decoded is null) return null;
        // The orientation is among the data that goes, so the pixels are turned instead.
        using var turned = Turn(decoded, codec!.EncodedOrigin);
        using var image = SKImage.FromBitmap(turned ?? decoded);
        var format = mediaType switch
        {
            "image/jpeg" => SKEncodedImageFormat.Jpeg,
            "image/webp" => SKEncodedImageFormat.Webp,
            _ => SKEncodedImageFormat.Png,
        };
        foreach (var quality in format == SKEncodedImageFormat.Png ? [100] : new[] { 92, 80, 65 })
        {
            using var encoded = image.Encode(format, quality);
            if (encoded is not null && encoded.Size <= CommonsImages.MaxImageBytes) return encoded.ToArray();
        }
        return null;
    }

    private static SKBitmap? Turn(SKBitmap source, SKEncodedOrigin origin)
    {
        var degrees = origin switch
        {
            SKEncodedOrigin.BottomRight => 180,
            SKEncodedOrigin.RightTop => 90,
            SKEncodedOrigin.LeftBottom => 270,
            _ => 0,
        };
        if (degrees == 0) return null;
        var turned = degrees == 180
            ? new SKBitmap(source.Width, source.Height) : new SKBitmap(source.Height, source.Width);
        using var canvas = new SKCanvas(turned);
        canvas.Translate(turned.Width / 2f, turned.Height / 2f);
        canvas.RotateDegrees(degrees);
        canvas.DrawBitmap(source, -source.Width / 2f, -source.Height / 2f);
        return turned;
    }

    private static string RedLeafVersion()
    {
        var version = Assembly.GetEntryAssembly()
            ?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        return version is null ? "RedLeaf"
            : "RedLeaf " + Regex.Replace(version, @"\+([0-9a-f]{7})[0-9a-f]{33}\z", "+$1");
    }

    private static string OperatingSystemName()
    {
        var version = Environment.OSVersion.Version;
        return OperatingSystem.IsWindows() ? version.Build >= 22000 ? "Windows 11" : "Windows 10"
            : OperatingSystem.IsMacOS() ? $"macOS {version.Major}.{version.Minor}" : "Linux";
    }

    /// <summary>The path alone: a query can hold what someone searched for, and the host is theirs.</summary>
    internal static string? PagePath(string? page)
    {
        if (Line(page) is not { } text) return null;
        if (Uri.TryCreate(text, UriKind.Absolute, out var url) && url.Scheme is "http" or "https")
            text = url!.AbsolutePath;
        text = text.Split('?', '#')[0];
        return text.StartsWith('/') && text.Length <= 200 ? text : null;
    }

    /// <summary>
    /// Trims, drops characters nobody could see on the card, and keeps only the path of a local
    /// address, which is the part another reader can use.
    /// </summary>
    internal static string? Block(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var visible = new StringBuilder(text.Length);
        foreach (var rune in text.Replace("\r\n", "\n").EnumerateRunes())
            // A zero-width joiner and a variation selector are part of ordinary emoji.
            if (rune.Value is '\n' or '\t' or 0x200D or 0xFE0F || Rune.GetUnicodeCategory(rune)
                is not (UnicodeCategory.Control or UnicodeCategory.Format
                    or UnicodeCategory.PrivateUse or UnicodeCategory.OtherNotAssigned))
                visible.Append(rune);
        var clean = LocalAddress.Replace(visible.ToString(), "").Trim();
        return clean.Length == 0 ? null : clean;
    }

    private static readonly Regex LocalAddress = new(
        @"https?://(?:localhost|127\.0\.0\.1|\[::1\])(?::\d+)?(?=/)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static string? Line(string? text)
        => Block(text) is { } block ? Regex.Replace(block, @"\s+", " ") : null;

    private static bool IsRelayFailure(Exception error)
        => error is HttpRequestException or RelayApiException or RelayFeatureUnavailableException
            or JsonException or TaskCanceledException;

    private static BugReportException Invalid(string code, string message) => new(code, message);

    private static BugReportException Changed() => new("report_changed",
        "This report changed since it was shown. Look at it again before you decide.", 409);

    private static BugReportException Unreachable() => new("community_unreachable",
        "Leaf Community can't be reached right now. Try again in a minute.", 503);
}
