using System.Diagnostics;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Leaf.Sdk;
using Leaf.Sdk.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Leaf.Plugins.LeafCommons;

/// <summary>The outbound Sentinel's answer for one Leaf Community post.</summary>
/// <param name="Allowed">The post may go out.</param>
/// <param name="Unavailable">No usable verdict: the Sentinel is missing, failed, or did not
/// prove it applied the outbound rubric. Never allowed (fail closed).</param>
/// <param name="Review">What happened, for the audit, the owner and the writing session.</param>
public sealed record CommonsOutboundVerdict(bool Allowed, bool Unavailable, JsonObject Review);

/// <summary>
/// The outbound Sentinel pass for text a Public Agent posts to Discord through the Leaf
/// Community relay. Fail closed (Laurent, 2026-10-23): a post goes out only with an available
/// verdict that proves the outbound direction and does not hold it. The fixed fallback notices
/// are the only text that leaves without a review.
/// </summary>
public sealed class CommonsOutboundReview(
    IUntrustedContentReview? sentinel = null,
    ILogger<CommonsOutboundReview>? logger = null,
    IEntityStore? entities = null,
    IHttpContextAccessor? requests = null)
{
    public const string Audience =
        "a public Discord channel or thread in a Leaf Community server, readable by every member who can see it";
    /// <summary>Used where no Sentinel is wired: every post is unavailable, so nothing leaves.</summary>
    public static CommonsOutboundReview Unavailable { get; } = new(null);

    /// <summary>
    /// Reviews <paramref name="content"/> and, when given, the images that go out with it (as Leaf
    /// Discord does): the Sentinel reads the Asset bytes and reviews them on a vision model with the
    /// same rubric. A verdict counts only when it echoes the outbound direction and reviewed every
    /// image sent; a reviewer that ignored the images, or could not see them, is unavailable.
    /// Inside an Agent's own request the review inherits that execution identity; with no request
    /// to inherit it states its own provenance for <paramref name="ownerUserId"/>
    /// (<see cref="CommonsComputeProvenance.ForCallerAsync"/>). <paramref name="audience"/> describes
    /// other readers than the usual channel; it is fixed text of this plugin, never the Agent's.
    /// </summary>
    public async Task<CommonsOutboundVerdict> ReviewAsync(
        string agentEntityId, string threadRef, string content, string key, CancellationToken ct = default,
        IReadOnlyList<ExternalConversationOutputAsset>? images = null, string? ownerUserId = null,
        string audience = Audience)
    {
        images ??= [];
        var watch = Stopwatch.StartNew();
        UntrustedContentReviewResult? result = null;
        if (sentinel is not null)
        {
            try
            {
                // No compute: the Sentinel always runs on its configured tier (fast by default) on
                // the installation's default provider.
                var reviewKey = key.Length <= 200 ? key : key[..200];
                var provenance = await CommonsComputeProvenance.ForCallerAsync(requests?.HttpContext?.User,
                    entities, agentEntityId, ownerUserId,
                    [new ComputeContextReference("external-conversation", threadRef),
                     new ComputeContextReference("outbound-review", reviewKey)],
                    reviewKey, ct);
                result = await sentinel.ReviewAsync(new UntrustedContentReviewRequest
                {
                    Content = content,
                    Origin = new UntrustedContentOrigin(
                        UntrustedContentSources.LeafCommons, threadRef, null, LeafCommonsPlugin.PluginId),
                    AgentRef = agentEntityId,
                    ComputeProvenance = provenance,
                    Direction = UntrustedContentDirection.Outbound,
                    Audience = audience,
                    IdempotencyKey = reviewKey,
                    JobName = "Leaf Community outbound review",
                    Images = images.Count == 0 ? null : images.Select(CommonsImages.ReviewImage).ToArray(),
                }, ct);
            }
            catch (Exception error) when (!ct.IsCancellationRequested)
            {
                logger?.LogWarning(error, "Leaf Community outbound review {Key} failed", key);
            }
        }
        watch.Stop();
        var verdict = result is { Direction: UntrustedContentDirection.Outbound }
                      && result.ImagesReviewed == images.Count
            ? result.Verdict
            : UntrustedContentVerdict.Unavailable();
        var held = verdict.Available
                   && (verdict.Risk == "high" || verdict.Handling == "require_private_approval");
        var allowed = verdict.Available && !held;
        var review = new JsonObject
        {
            ["direction"] = "outbound",
            ["outcome"] = allowed ? "delivered" : "withheld",
            ["risk"] = verdict.Risk,
            ["signals"] = new JsonArray(verdict.Signals.Select(signal => (JsonNode?)signal).ToArray()),
            ["handling"] = verdict.Handling,
            ["available"] = verdict.Available,
            ["isolation"] = verdict.Isolation,
            ["job_id"] = result?.JobId,
            ["images"] = images.Count,
            ["images_reviewed"] = verdict.Available ? result?.ImagesReviewed ?? 0 : 0,
            ["elapsed_ms"] = watch.ElapsedMilliseconds,
            ["reviewed_at"] = DateTimeOffset.UtcNow.ToString("O"),
        };
        return new(allowed, !verdict.Available, review);
    }

    /// <summary>
    /// A fixed notice that needs no review: exactly one of the notices. Any prefix or suffix could
    /// be model-written and is reviewed. The relay adds a chain reply's "Replying to" line itself.
    /// </summary>
    public static bool IsFixedNotice(string content)
        => FixedNotices.Contains(content) || UndeliveredNoticePattern.IsMatch(content);

    /// <summary>
    /// The notice for an addressed reply that was written but not posted, with a code the
    /// participant can report and the Agent can read back in thread history. The code is always
    /// <see cref="PublicErrorCode"/> output, never model text.
    /// </summary>
    public static string UndeliveredNotice(string? reason)
        => $"I wrote a reply but couldn't post it here (error code: {PublicErrorCode(reason)}).";

    /// <summary>
    /// The public form of a delivery failure. The owner's private words, canaries and detected
    /// secrets all read as <c>private_content</c>, so the thread never learns which one tripped
    /// (a canary's alarm stays the owner's); the exact rule goes in the owner notice. Relay and
    /// local failure codes pass through reduced to lowercase letters, digits and underscores.
    /// </summary>
    public static string PublicErrorCode(string? reason)
    {
        if (reason is "canary" or "personal-word" || reason?.StartsWith("secret:", StringComparison.Ordinal) == true)
            return "private_content";
        var code = reason switch
        {
            "user-profile-path" or "absolute-path" => "local_path",
            "content-too-long" => "reply_too_long",
            "empty" => "empty_reply",
            _ => Regex.Replace((reason ?? "").ToLowerInvariant(), "[^a-z0-9_]", "_").Trim('_'),
        };
        return code.Length == 0 ? "unknown" : code.Length <= MaxErrorCodeLength ? code : code[..MaxErrorCodeLength];
    }

    internal const int MaxErrorCodeLength = 40;

    internal const int MaxHeldTextChars = 400;
    private const int MaxSignalChars = 60;
    private const int MaxSignals = 8;

    /// <summary>
    /// The owner-only notice for text the outbound Sentinel held: what held it (risk, signals,
    /// handling, job), where it was headed, and the held text itself. The signals come from the
    /// review JSON; they are never shown to the Agent or the thread (a rewrite-until-it-passes
    /// oracle). The held text is untrusted: flattened to one line, bounded, and quoted; the digest
    /// formatter quotes the whole notice again and strips links.
    /// </summary>
    public static string HeldOwnerNotice(string subject, JsonObject review, string heldText, string where)
    {
        var signals = review["signals"] is JsonArray array
            ? array.Select(item => Flatten(item?.GetValue<string>(), MaxSignalChars))
                .Where(item => item.Length > 0).Take(MaxSignals).ToArray()
            : [];
        var held = Flatten(heldText, MaxHeldTextChars);
        return $"{subject} was held by the outbound safety check. Nothing was sent.\n"
               + $"Risk: {Flatten(review["risk"]?.GetValue<string>(), 20)}; handling: "
               + $"{Flatten(review["handling"]?.GetValue<string>(), 40)}; signals: "
               + $"{(signals.Length == 0 ? "none" : string.Join(", ", signals))}.\n"
               + $"Where: {Flatten(where, 80)}; job: {Flatten(review["job_id"]?.GetValue<string>(), 60)}.\n"
               + $"Held text (untrusted, quoted): \"{held}\"";
    }

    private static string Flatten(string? text, int max)
    {
        var flat = Regex.Replace(text ?? "", @"\s+", " ").Trim().Replace('"', '\'');
        return flat.Length <= max ? flat : flat[..(max - 1)] + "…";
    }

    private static readonly Regex UndeliveredNoticePattern = new(
        @"\AI wrote a reply but couldn't post it here \(error code: [a-z0-9_]{1,40}\)\.\z",
        RegexOptions.CultureInvariant);

    public const string WithheldNotice =
        "I wrote a reply here but withheld it because it could have shared private information.";

    public const string UnavailableNotice =
        "I wrote a reply but couldn't send it, my safety check is unavailable. Try again in a bit.";

    private static readonly string[] FixedNotices =
    [
        EnvoyRunner.CoverageFallback,
        PublicAgentConversationCoordinator.SentinelUnavailableNotice,
        WithheldNotice,
        UnavailableNotice,
    ];
}

/// <summary>
/// Puts the outbound pass in front of a Public Agent's relay for the restricted-mode Envoy runner.
/// A refused post returns <c>Accepted = false</c> with code <c>sentinel_held</c> or
/// <c>sentinel_unavailable</c>, which the runner already answers with its fixed fallback.
/// </summary>
public sealed class ReviewedEnvoyRelay(
    IEnvoyRelay inner, CommonsOutboundReview review, string agentEntityId, ICommonsAudit audit,
    string? ownerUserId = null) : IEnvoyRelay
{
    public Task<IReadOnlyList<RelayMessage>> ReadHistoryAsync(string threadRef, CancellationToken ct = default)
        => inner.ReadHistoryAsync(threadRef, ct);

    public async Task<RelayPostResult> PostAsync(string threadRef, string content,
        IReadOnlyList<string>? addresses = null, string? idempotencyKey = null, CancellationToken ct = default)
        => await RefusalAsync(threadRef, content, addresses, idempotencyKey, ct)
           ?? await inner.PostAsync(threadRef, content, addresses, idempotencyKey, ct);

    public async Task<RelayPostResult> OpenAsync(string channelId, string? title, string content,
        IReadOnlyList<string>? addresses = null, string? idempotencyKey = null, CancellationToken ct = default)
        => await RefusalAsync(channelId, $"{title}\n\n{content}", addresses, idempotencyKey, ct)
           ?? await inner.OpenAsync(channelId, title, content, addresses, idempotencyKey, ct);

    private async Task<RelayPostResult?> RefusalAsync(string threadRef, string content,
        IReadOnlyList<string>? addresses, string? idempotencyKey, CancellationToken ct)
    {
        // Addresses are model-chosen, so a notice that carries any is reviewed too.
        if (addresses is not { Count: > 0 } && CommonsOutboundReview.IsFixedNotice(content))
            return null;
        var text = addresses is { Count: > 0 } ? $"{content}\n\n[addresses] {string.Join(", ", addresses)}" : content;
        var verdict = await review.ReviewAsync(agentEntityId, threadRef, text,
            $"commons-envoy:{agentEntityId}:{idempotencyKey ?? threadRef}", ct, ownerUserId: ownerUserId);
        await audit.RecordAsync("outbound_review", new Dictionary<string, object?>
        {
            ["thread"] = threadRef,
            ["outcome"] = verdict.Review["outcome"]?.GetValue<string>(),
            ["available"] = !verdict.Unavailable,
            ["risk"] = verdict.Review["risk"]?.GetValue<string>(),
        }, ct);
        return verdict.Allowed
            ? null
            : new RelayPostResult(false, verdict.Unavailable ? "sentinel_unavailable" : "sentinel_held");
    }
}
