using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Leaf.Sdk;
using Leaf.Sdk.Services;
using Microsoft.AspNetCore.DataProtection;

namespace Leaf.Plugins.LeafCommons;

/// <summary>What an Agent writes. RedLeaf's version and the operating system are added here.</summary>
/// <param name="Title">What is broken, in one line.</param>
/// <param name="WhatHappens">What happens, and what should happen instead.</param>
/// <param name="Steps">What to do to see it, one action each.</param>
/// <param name="Since">When it started, or after which update.</param>
/// <param name="ErrorText">The exact error message or the few log lines that matter.</param>
/// <param name="App">The app or extension it happens in, with its version.</param>
/// <param name="Page">The page it happens on, such as <c>/database/entities</c>.</param>
/// <param name="Browser">The browser and its version.</param>
/// <param name="Images">Pictures already stored as RedLeaf Assets, at most four.</param>
/// <param name="Replaces">The ID of a waiting report this one replaces.</param>
/// <param name="IdempotencyKey">Optional: the same key returns the same report.</param>
public sealed record BugReportSubmission(
    string? Title, string? WhatHappens, string[]? Steps = null, string? Since = null, string? ErrorText = null,
    string? App = null, string? Page = null, string? Browser = null, BugReportPicture[]? Images = null,
    Guid? Replaces = null, string? IdempotencyKey = null);

/// <param name="Asset">The Asset's ID or its <c>/api/assets/</c> URL.</param>
/// <param name="Description">What the picture shows; readers get it as alt text.</param>
public sealed record BugReportPicture(string? Asset, string? Description = null);

/// <summary>One report as its person sees it: exactly these words and pictures are sent.</summary>
internal sealed record BugReport(
    string OwnerId, string AgentId, string DiscussionId, string RequestHash,
    string Title, BugReportText Text, CommonsDraftAsset[] Images, BugReportRoute Route, JsonObject Review,
    string State = BugReportStates.Waiting, int Attempt = 0, string? Problem = null, string? PostId = null,
    string? ReplacedBy = null, DateTimeOffset? DecidedAt = null)
{
    /// <summary>What a decision is bound to, so nobody can send a version they did not see.</summary>
    internal string Version => CommonsStateStore.ContentHash(JsonSerializer.Serialize(
        new { Title, Content = Text.Compose(), Images, Route }));
}

internal sealed record BugReportText(
    string WhatHappens, string[] Steps, string? Since, string? ErrorText, string Environment)
{
    /// <summary>The Discord message: the parts the card shows, with only their headings added.</summary>
    internal string Compose()
    {
        var text = new StringBuilder(WhatHappens);
        if (Steps.Length > 0)
            text.Append("\n\n**Steps**")
                .Append(string.Concat(Steps.Select((step, index) => $"\n{index + 1}. {step}")));
        if (Since is not null) text.Append("\n\n**Since** ").Append(Since);
        if (ErrorText is not null) text.Append("\n\n**Error**\n```\n").Append(ErrorText).Append("\n```");
        return text.Append(ErrorText is null ? "\n\n-# " : "\n-# ").Append(Environment).ToString();
    }
}

internal static class BugReportStates
{
    /// <summary>Waits for its person. <see cref="BugReport.Problem"/> says why an earlier Send was refused.</summary>
    public const string Waiting = "waiting";
    /// <summary>Send was pressed and no answer is recorded yet.</summary>
    public const string Sending = "sending";
    /// <summary>Send was pressed and nobody can say whether it arrived.</summary>
    public const string Unconfirmed = "unconfirmed";
    public const string Sent = "sent";
    public const string Discarded = "discarded";
    public const string Replaced = "replaced";
}

/// <summary>Where a report goes: a channel of the relay, or a forum the Agent's own bot can post in.</summary>
internal sealed record BugReportRoute(
    string Channel, string ChannelId, string? ConnectionStamp = null, AgentForum? Forum = null);

/// <summary>Reports by discussion. The words are protected like a private draft's.</summary>
public sealed class BugReportStore(IEntityStore entities, IDataProtectionProvider protection)
{
    internal const string EntityType = "leaf-commons-bug-report";
    private readonly IDataProtector protector = protection.CreateProtector("LeafCommons.BugReport.v1");

    internal static string Slug(string ownerId, string agentId, string discussionId, string operationId)
        => CommonsStateStore.ContentHash(JsonSerializer.Serialize(
            new[] { ownerId, agentId, discussionId, operationId }));

    internal async Task<(LeafEntity Row, BugReport Report)?> FindAsync(
        Guid id, string ownerId, CancellationToken ct)
        => await entities.GetAsync(id, ct) is { TypeSlug: EntityType } row && Read(row, ownerId) is { } report
            ? (row, report) : null;

    internal async Task<(LeafEntity Row, BugReport Report)?> FindAsync(
        string slug, string ownerId, CancellationToken ct)
        => await entities.GetBySlugAsync(EntityType, slug, ct) is { } row && Read(row, ownerId) is { } report
            ? (row, report) : null;

    internal async Task<IReadOnlyList<(LeafEntity Row, BugReport Report)>> ListAsync(
        string ownerId, string discussionId, CancellationToken ct)
    {
        var rows = await entities.QueryAsync(new EntityQuery
        {
            TypeSlug = EntityType,
            DataEquals = new Dictionary<string, object?> { ["discussion_key"] = DiscussionKey(ownerId, discussionId) },
            Limit = 100,
        }, ct);
        var reports = new List<(LeafEntity Row, BugReport Report)>();
        foreach (var row in rows)
            if (Read(row, ownerId) is { } report)
                reports.Add((row, report));
        return reports.OrderBy(item => item.Row.CreatedAt).ToArray();
    }

    /// <summary>Writes the report, or returns null when another writer was first.</summary>
    internal async Task<(LeafEntity Row, BugReport Report)?> SaveAsync(
        string slug, BugReport report, DateTimeOffset? expected, CancellationToken ct)
        => await entities.CompareExchangeBySlugAsync(EntityType, slug, "Bug report", new JsonObject
        {
            ["owner_key"] = CommonsStateStore.ContentHash(report.OwnerId),
            ["discussion_key"] = DiscussionKey(report.OwnerId, report.DiscussionId),
            ["state"] = report.State,
            // In the clear, so asset collection can see that these pictures are in use.
            ["images"] = new JsonArray(report.Images
                .Select(image => (JsonNode?)$"/api/assets/{image.AssetId}").ToArray()),
            ["protected_report"] = protector.CreateProtector(slug).Protect(JsonSerializer.Serialize(report)),
        }, expected, ct) is { } row ? (row, report) : null;

    private static string DiscussionKey(string ownerId, string discussionId)
        => CommonsStateStore.ContentHash(JsonSerializer.Serialize(new[] { ownerId, discussionId }));

    private BugReport? Read(LeafEntity row, string ownerId)
    {
        if (row.Data["owner_key"]?.GetValue<string>() != CommonsStateStore.ContentHash(ownerId)
            || row.Data["protected_report"]?.GetValue<string>() is not { } payload)
            return null;
        try
        {
            var report = JsonSerializer.Deserialize<BugReport>(
                protector.CreateProtector(row.Slug).Unprotect(payload));
            return report?.OwnerId == ownerId ? report : null;
        }
        catch (Exception error) when (error is CryptographicException or JsonException)
        {
            return null;
        }
    }
}
