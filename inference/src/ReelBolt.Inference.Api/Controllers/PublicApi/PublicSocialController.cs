using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using ReelBolt.Inference.Api.Agents.Tools;
using ReelBolt.Inference.Api.Controllers.Dto;
using ReelBolt.Inference.Api.Controllers.PublicApi.Dto;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.ApiKeys;
using ReelBolt.Inference.Api.Services.Auth;
using ReelBolt.Inference.Api.Services.PublicApi;
using ReelBolt.Inference.Api.Services.SocialPublishing;
using ReelBolt.Shared.Auth;
using ReelBolt.Shared.Billing;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Tenancy;

namespace ReelBolt.Inference.Api.Controllers.PublicApi;

/// <summary>
/// The workspace's social publishing, read only: connected accounts, the post queue and how published posts did.
/// The answers come from the dashboard's own controllers, so the workspace scoping and the Billing-role refusal are
/// the app's. Scheduling and cancelling a post speak in a person's name and stay in the app; they are not published here.
/// </summary>
[Route("api/public/v1")]
public sealed class PublicSocialController(
    InferenceApiDbContext db,
    ICurrentUser currentUser,
    IProjectAccessService projectAccess,
    ISocialOutputResolver outputs,
    IOrganizationEntitlements entitlements,
    IServiceProvider services,
    IApiKeyContext keyContext,
    TimeProvider? clock = null) : PublicResourceControllerBase
{
    public const int MaxListed = 50;
    public const int MaxRestrictedProjectScopes = 20;

    [PublicOperationId("socialAccounts.list")]
    [PublicApiExample(200, """[{"id":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","platform":"example","name":"Example","status":"ok","problem":"example"}]""")]
    [RequireScope(ApiScopes.SocialRead)]
    [HttpGet("social-accounts")]
    [ProducesResponseType(typeof(IReadOnlyList<PublicSocialAccountView>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult> Accounts(CancellationToken ct)
    {
        SocialController controller = Wire(Microsoft.Extensions.DependencyInjection.ActivatorUtilities.CreateInstance<SocialController>(services));
        (int status, object? value) = AssistantSocialTools.Unwrap(await controller.Accounts(ct));
        if (status != StatusCodes.Status200OK || value is not IReadOnlyList<SocialAccountResponse> rows) return Refused(status);
        if (keyContext.AllowedProjectIds is { } keyProjects)
        {
            HashSet<Guid> used = [.. await db.SocialPosts.AsNoTracking()
                .Where(p => p.OrganizationId == currentUser.OrganizationId && keyProjects.Contains(p.ProjectId))
                .Select(p => p.SocialAccountId).Distinct().ToListAsync(ct)];
            rows = [.. rows.Where(a => used.Contains(a.Id))];
        }

        return Ok(rows.Select(a => new PublicSocialAccountView(
            Id(a.Id), a.Provider, a.DisplayName, a.Status, a.LastError)).ToList());
    }

    [PublicOperationId("socialPosts.list")]
    [PublicApiExample(200, """{"total":1,"posts":[{"id":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","projectId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","accountId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","status":"ok","platform":"example","title":"Example","text":"example","hashtags":["example"],"scheduledLocal":"example","timeZone":"example","scheduledAt":"2026-12-06T10:00:00Z","publishedAt":"2026-12-06T10:00:00Z","link":"https://example.com/file","failure":"example"}]}""")]
    [RequireScope(ApiScopes.SocialRead)]
    [HttpGet("social-posts")]
    [ProducesResponseType(typeof(PublicSocialPostListView), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult> Posts(
        [FromQuery] string? status, [FromQuery] Guid? projectId, [FromQuery] Guid? accountId,
        [FromQuery] int? take, CancellationToken ct)
    {
        SocialPostsController controller = Wire(new SocialPostsController(db, currentUser, projectAccess, outputs, entitlements, clock));
        int size = Math.Clamp(take ?? 20, 1, MaxListed);
        IReadOnlyList<Guid?> scopes = keyContext.AllowedProjectIds is { } allowed
            ? [.. allowed.Where(p => projectId is null || p == projectId).Select(p => (Guid?)p)]
            : [projectId];
        if (scopes.Count > MaxRestrictedProjectScopes)
            return InvalidRequest($"A key limited to more than {MaxRestrictedProjectScopes} projects must name projectId.");
        int total = 0;
        List<SocialPostResponse> items = [];
        foreach (Guid? scope in scopes)
        {
            (int code, object? value) = AssistantSocialTools.Unwrap(await controller.List(status, scope, accountId, 0, size, ct));
            if (code != StatusCodes.Status200OK || value is not SocialPostListResponse list) return Refused(code);
            total += list.Total;
            items.AddRange(list.Items);
        }

        return Ok(new PublicSocialPostListView(total, [.. items
            .OrderByDescending(p => p.ScheduledAt ?? p.CreatedAt).Take(size).Select(p => new PublicSocialPostView(
            Id(p.Id), Id(p.ProjectId), Id(p.AccountId), p.Status, p.Platform, p.Title, p.Body, p.Hashtags,
            p.ScheduledLocal, p.TimeZone, p.ScheduledAt is { } s ? Utc(s) : null, p.PublishedAt is { } d ? Utc(d) : null,
            p.RemotePostUrl, p.FailureMessage))]));
    }

    [PublicOperationId("socialPosts.performance")]
    [PublicApiExample(200, """{"days":1,"publishedPosts":1,"totals":{"views":1,"likes":1,"comments":1,"shares":1,"saves":1},"platforms":[{"platform":"example","posts":1,"totals":{"views":1,"likes":1,"comments":1,"shares":1,"saves":1}}],"posts":[{"postId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","projectId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","platform":"example","title":"Example","publishedAt":"2026-12-06T10:00:00Z","link":"https://example.com/file","latest":{"capturedAt":"2026-12-06T10:00:00Z","views":1,"likes":1,"comments":1,"shares":1,"saves":1,"source":"example"}}],"post":{"postId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","platform":"example","status":"ok","readings":[{"capturedAt":"2026-12-06T10:00:00Z","views":1,"likes":1,"comments":1,"shares":1,"saves":1,"source":"example"}],"latest":{"capturedAt":"2026-12-06T10:00:00Z","views":1,"likes":1,"comments":1,"shares":1,"saves":1,"source":"example"},"nextReadingAt":"2026-12-06T10:00:00Z"}}""")]
    [RequireScope(ApiScopes.SocialRead)]
    [HttpGet("social-posts/performance")]
    [ProducesResponseType(typeof(PublicPostPerformanceView), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> Performance([FromQuery] int? days, [FromQuery] Guid? postId, CancellationToken ct)
    {
        SocialMetricsController controller = Wire(new SocialMetricsController(db, currentUser, clock));
        if (postId is { } id)
        {
            Guid? owner = await db.SocialPosts.AsNoTracking()
                .Where(p => p.Id == id && p.OrganizationId == currentUser.OrganizationId)
                .Select(p => (Guid?)p.ProjectId).FirstOrDefaultAsync(ct);
            if (owner is { } ownerProject
                && (await projectAccess.GetAsync(ownerProject, ProjectPermission.View, ct)).Failure is not null)
                return NotFoundError("The post was not found.");
            (int code, object? value) = AssistantSocialTools.Unwrap(await controller.PostMetrics(id, ct));
            if (code != StatusCodes.Status200OK || value is not SocialPostMetricsResponse m)
                return code == StatusCodes.Status404NotFound ? NotFoundError("The post was not found.") : Refused(code);
            return Ok(new PublicPostPerformanceView(null, null, null, null, null, new PublicPostReadingsView(
                Id(m.PostId), m.Platform, m.Status, [.. m.Readings.Select(Reading)!], Reading(m.Latest),
                m.NextReadingAt is { } n ? Utc(n) : null)));
        }

        int window = Math.Clamp(days ?? 30, 1, 30);
        if (keyContext.AllowedProjectIds is { } keyProjects)
            return await RestrictedSummaryAsync(window, keyProjects, ct);

        (int summaryCode, object? summaryValue) = AssistantSocialTools.Unwrap(await controller.Summary(window, ct));
        if (summaryCode != StatusCodes.Status200OK || summaryValue is not SocialMetricsSummaryResponse s) return Refused(summaryCode);
        return Ok(new PublicPostPerformanceView(
            s.Days, s.PublishedPosts, Totals(s.Totals),
            [.. s.Platforms.Select(p => new PublicPlatformMetricsView(p.Platform, p.Posts, Totals(p.Totals)!))],
            [.. s.Posts.Select(p => new PublicPublishedPostMetricsView(
                Id(p.PostId), Id(p.ProjectId), p.Platform, p.Title, p.PublishedAt is { } at ? Utc(at) : null, p.RemotePostUrl, Reading(p.Latest)))],
            null));
    }

    private async Task<ActionResult> RestrictedSummaryAsync(int window, IReadOnlyList<Guid> keyProjects, CancellationToken ct)
    {
        if (currentUser.OrganizationId is not { } organizationId || currentUser.OrgRole is null)
            return Ok(new PublicPostPerformanceView(window, 0, SumOf([]), [], [], null));
        if (currentUser.OrgRole is OrganizationRole.Billing) return Refused(StatusCodes.Status403Forbidden);

        DateTime since = (clock ?? TimeProvider.System).GetUtcNow().UtcDateTime.AddDays(-window);
        List<SocialPost> posts = await db.SocialPosts.AsNoTracking()
            .Where(p => p.OrganizationId == organizationId && keyProjects.Contains(p.ProjectId)
                && p.Status == SocialPostStatus.Published && p.PublishedAt != null && p.PublishedAt >= since)
            .OrderByDescending(p => p.PublishedAt).Take(500).ToListAsync(ct);
        List<Guid> ids = [.. posts.Select(p => p.Id)];
        List<SocialPostMetric> metrics = await db.SocialPostMetrics.AsNoTracking().Where(m => ids.Contains(m.PostId)).ToListAsync(ct);
        Dictionary<Guid, PublicMetricReadingView> latest = metrics.GroupBy(m => m.PostId).ToDictionary(
            g => g.Key,
            g => g.OrderByDescending(m => m.CapturedAt).Select(m => new PublicMetricReadingView(
                Utc(m.CapturedAt), m.Views, m.Likes, m.Comments, m.Shares, m.Saves, m.Source)).First());
        PublicMetricReadingView? LatestOf(SocialPost p) => latest.GetValueOrDefault(p.Id);

        return Ok(new PublicPostPerformanceView(
            window, posts.Count, SumOf(posts.Select(LatestOf)),
            [.. posts.GroupBy(p => SocialPlatforms.Slug(p.Platform)).OrderBy(g => g.Key)
                .Select(g => new PublicPlatformMetricsView(g.Key, g.Count(), SumOf(g.Select(LatestOf))))],
            [.. posts.Select(p => new PublicPublishedPostMetricsView(
                Id(p.Id), Id(p.ProjectId), SocialPlatforms.Slug(p.Platform), p.Title,
                p.PublishedAt is { } at ? Utc(at) : null, p.RemotePostUrl, LatestOf(p)))],
            null));
    }

    private T Wire<T>(T controller) where T : ControllerBase
    {
        controller.ControllerContext = new ControllerContext(new Microsoft.AspNetCore.Mvc.ActionContext(
            new DefaultHttpContext { RequestServices = services }, new Microsoft.AspNetCore.Routing.RouteData(),
            new Microsoft.AspNetCore.Mvc.Controllers.ControllerActionDescriptor()));
        return controller;
    }

    private ObjectResult Refused(int status) => status == StatusCodes.Status403Forbidden
        ? PublicError(status, PublicApiErrorCodes.Forbidden, "Your role in this workspace cannot read social publishing.")
        : PublicError(StatusCodes.Status404NotFound, PublicApiErrorCodes.NotFound, "The resource was not found.");

    private static PublicMetricTotalsView SumOf(IEnumerable<PublicMetricReadingView?> readings)
    {
        List<PublicMetricReadingView> rows = [.. readings.Where(r => r is not null).Select(r => r!)];
        static long? Sum(IEnumerable<long?> v) => v.Any(x => x is not null) ? v.Sum(x => x ?? 0) : null;
        return new(Sum(rows.Select(r => r.Views)), Sum(rows.Select(r => r.Likes)), Sum(rows.Select(r => r.Comments)),
            Sum(rows.Select(r => r.Shares)), Sum(rows.Select(r => r.Saves)));
    }

    private static PublicMetricTotalsView? Totals(SocialMetricTotalsResponse t) =>
        new(t.Views, t.Likes, t.Comments, t.Shares, t.Saves);

    private static PublicMetricReadingView? Reading(SocialMetricReadingResponse? r) =>
        r is null ? null : new(Utc(r.CapturedAt), r.Views, r.Likes, r.Comments, r.Shares, r.Saves, r.Source);
}
