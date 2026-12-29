using System.Security.Claims;
using System.Text.Json;
using Leaf.Sdk;
using Leaf.Sdk.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

namespace Leaf.Plugins.LeafCommons;

public sealed record BugReportDecision(string Version);

internal static class BugReportEndpoints
{
    /// <summary>How to write a report. The dialog in RedLeaf points here too, so there is one text.</summary>
    internal const string Guide = """
        You write the report; your person reads it on a card and presses Send. You can't send it, so don't ask for permission first: write it, post it, and say in one short sentence that it is ready.

        1. Look before you write. Reproduce the problem or read the log when you can, and check that it is a bug in Leaf and not a setting. Never guess a cause; leave out what you don't know. If something only the person knows is missing, such as what they did just before, ask one short question first.
        2. Title: what is broken, in plain words, at most 100 characters. "Database: the type filter loses focus after every letter".
        3. whatHappens: what happens, then what should happen instead. Two or three short sentences.
        4. steps: what to do to see it, one action per step, starting from the page. Leave it out if you don't know them.
        5. since, errorText, app, page, browser: only what you know. app is the extension with its version from GET /api/plugins, page is the path without its query. RedLeaf's version and the operating system are added for you.
        6. images: a picture says more than a paragraph, so add one whenever the problem can be seen. Upload files with POST /api/assets/upload. Crop a screenshot to the part that shows the problem: it is easier to read and shows less of the person's own things.
        7. The post is public. Leave out names, messages, notes, contacts, file contents, keys and folders with a person's name, in the text and in the pictures. App pages, product paths, versions, IDs and error messages are fine.

        To change a report that still waits, post the whole new version with replaces set to its ID: the old card closes and can no longer be sent.
        """;

    internal static void Map(RouteGroupBuilder group)
    {
        group.MapPost("/bug-reports", async (BugReportSubmission request, HttpContext http, CommonsStateStore settings,
            [FromServices] BugReportService reports, CancellationToken ct) =>
        {
            var owner = await settings.GetOwnerSettingsAsync(ct);
            if (OwnerGuard.ReadPrivateAgent(http.User, owner) is not { } caller
                || OwnerGuard.ReadDiscussionId(http.User) is not { } discussionId)
                return Results.Json(new
                {
                    error = "private_discussion_required",
                    message = "Only an Agent in a private discussion with its person can report a bug, because the report is shown there for them to send.",
                }, statusCode: 403);
            return await AnswerAsync(async () =>
            {
                var (row, report) = await reports.CreateAsync(request, caller, discussionId, ct);
                return Results.Json(await ViewAsync(row, report, settings, forAgent: true, ct),
                    statusCode: StatusCodes.Status202Accepted);
            });
        }).WithSummary("Report a bug in Leaf: writes a bug report from an Agent's private discussion and shows it there on a card. It is sent to the Leaf Community's #workstreams only when the person presses Send; an Agent can't send it. Body: title and whatHappens (required), steps[], since, errorText, app, page, browser, images[{asset, description}] (screenshots, up to 4 asset IDs), replaces (ID of a waiting report this one changes), idempotencyKey. Read GET bug-reports/guide first. Answers 202 with the ID, and says how to fix a report that holds private information.");

        group.MapGet("/bug-reports/guide", async (HttpContext http, CommonsStateStore settings,
            [FromServices] BugReportService reports, CancellationToken ct) =>
        {
            var owner = await settings.GetOwnerSettingsAsync(ct);
            if (OwnerGuard.ReadPrivateAgent(http.User, owner) is not { } caller)
                return Results.Ok(new { guide = Guide });
            return await AnswerAsync(async () =>
            {
                var found = await reports.FindRouteAsync(caller.BeneficiaryId, caller.AgentEntityId, ct);
                return Results.Ok(new
                {
                    guide = Guide, canReport = found is not null, channel = found?.Route.Channel,
                    maxCharacters = BugReportService.MaxContent, maxImages = CommonsImages.MaxImages,
                });
            });
        }).WithSummary("How to report a bug in Leaf well: what an Agent should write, which screenshots help, and what to leave out because the report is public. Also says whether the calling Agent is connected.");

        group.MapGet("/bug-reports/setup", async (HttpContext http, IAuthContext auth, CommonsStateStore settings,
            [FromServices] BugReportService reports, CancellationToken ct) =>
        {
            var owner = (await settings.GetOwnerSettingsAsync(ct)).OwnerUserId;
            if (string.IsNullOrWhiteSpace(owner)) return Results.Ok(new { ready = false, reason = "not_connected" });
            if (!CommonsDraftEndpoints.CanRead(http.User, auth.UserId, owner))
                return Results.Ok(new { ready = false, reason = "owner_only" });
            return await AnswerAsync(async () => await reports.FindReporterAsync(owner, ct) is { } found
                ? Results.Ok(new { ready = true, agentId = found.Agent.AgentEntityId, agentName = found.Agent.Name, channel = found.Route.Channel })
                : Results.Ok(new { ready = false, reason = "not_connected" }));
        }).WithSummary("Says whether the signed-in owner can report a bug, and which of their Agents would write it.");

        group.MapGet("/bug-reports", async (string discussionId, HttpContext http, IAuthContext auth,
            CommonsStateStore settings, [FromServices] BugReportService reports, CancellationToken ct) =>
        {
            var owner = await settings.GetOwnerSettingsAsync(ct);
            var agent = OwnerGuard.ReadPrivateAgent(http.User, owner);
            if (agent is not null ? OwnerGuard.ReadDiscussionId(http.User) != discussionId
                : !CommonsDraftEndpoints.CanRead(http.User, auth.UserId, owner.OwnerUserId))
                return Results.StatusCode(403);
            var items = new List<object>();
            foreach (var (row, report) in await reports.ListAsync(owner.OwnerUserId!, discussionId, ct))
                items.Add(await ViewAsync(row, report, settings, agent is not null, ct));
            return Results.Ok(new { items });
        }).WithSummary("Lists the bug reports written in one discussion and what became of each. For the signed-in owner, or an Agent in that discussion. Query: discussionId.");

        group.MapGet("/bug-reports/{id:guid}/images/{index:int}", async (Guid id, int index, HttpContext http,
            IAuthContext auth, CommonsStateStore settings, [FromServices] BugReportService reports, CancellationToken ct) =>
        {
            var owner = (await settings.GetOwnerSettingsAsync(ct)).OwnerUserId;
            if (!CommonsDraftEndpoints.CanRead(http.User, auth.UserId, owner)) return Results.StatusCode(403);
            if (await reports.ReadImageAsync(id, index, owner!, ct) is not { } image) return Results.NotFound();
            http.Response.Headers.XContentTypeOptions = "nosniff";
            return Results.File(image.Bytes, image.ContentType);
        }).WithSummary("Returns one picture of a bug report exactly as it would be sent. Signed-in owner only.");

        group.MapPost("/bug-reports/{id:guid}/send", (Guid id, BugReportDecision decision, HttpContext http,
            IAuthContext auth, CommonsStateStore settings, [FromServices] BugReportService reports, CancellationToken ct) =>
            DecideAsync(http, auth, settings, owner => reports.SendAsync(id, owner, decision.Version, ct), ct))
            .WithSummary("Sends the version of a bug report that its signed-in owner has on screen. Body: version. An Agent gets 403.");

        group.MapPost("/bug-reports/{id:guid}/discard", (Guid id, BugReportDecision decision, HttpContext http,
            IAuthContext auth, CommonsStateStore settings, [FromServices] BugReportService reports, CancellationToken ct) =>
            DecideAsync(http, auth, settings, owner => reports.DiscardAsync(id, owner, decision.Version, ct), ct))
            .WithSummary("Discards a waiting bug report. Body: version. Signed-in owner only.");
    }

    private static async Task<IResult> DecideAsync(HttpContext http, IAuthContext auth, CommonsStateStore settings,
        Func<string, Task<(LeafEntity Row, BugReport Report)?>> decide, CancellationToken ct)
    {
        var owner = (await settings.GetOwnerSettingsAsync(ct)).OwnerUserId;
        if (!CommonsDraftEndpoints.CanRead(http.User, auth.UserId, owner))
            return Results.Json(new
            {
                error = "owner_required", message = "Only the signed-in owner can decide what happens to a bug report.",
            }, statusCode: 403);
        return await AnswerAsync(async () => await decide(owner!) is { } done
            ? Results.Ok(await ViewAsync(done.Row, done.Report, settings, forAgent: false, ct)) : Results.NotFound());
    }

    private static async Task<IResult> AnswerAsync(Func<Task<IResult>> work)
    {
        try { return await work(); }
        catch (BugReportException error)
        {
            return Results.Json(new { error = error.Code, message = error.Message }, statusCode: error.Status);
        }
        catch (Exception error) when (error is HttpRequestException or RelayApiException
            or RelayFeatureUnavailableException or JsonException)
        {
            return Results.Json(new
            {
                error = "community_unreachable", message = "Leaf Community can't be reached right now. Try again in a minute.",
            }, statusCode: 503);
        }
    }

    private static async Task<object> ViewAsync(
        LeafEntity row, BugReport report, CommonsStateStore settings, bool forAgent, CancellationToken ct)
    {
        var state = BugReportService.StateOf(row, report);
        var url = await BugReportService.LinkAsync(report, settings, ct);
        if (forAgent)
            return new
            {
                id = row.Id, state, report.Title, channel = report.Route.Channel, url, problem = report.Problem,
                review = Review(report),
                note = state == BugReportStates.Waiting ? "Shown to your person on a card. Only they can send it." : null,
            };
        return new
        {
            id = row.Id, state, report.Version, createdAt = row.CreatedAt, report.DecidedAt, report.Title,
            report.Text.WhatHappens, report.Text.Steps, report.Text.Since, report.Text.ErrorText, report.Text.Environment,
            images = report.Images.Select((image, index) => new
            {
                url = $"/api/apps/{LeafCommonsPlugin.PluginId}/bug-reports/{row.Id}/images/{index}", image.Description,
            }).ToArray(),
            channel = report.Route.Channel, url, problem = report.Problem, review = Review(report),
        };
    }

    private static object Review(BugReport report) => new
    {
        available = report.Review["available"]?.GetValue<bool>() == true,
        held = report.Review["available"]?.GetValue<bool>() == true
            && report.Review["outcome"]?.GetValue<string>() != "delivered",
        signals = report.Review["signals"]?.AsArray().Select(signal => signal?.GetValue<string>()).ToArray() ?? [],
    };
}
