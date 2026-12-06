namespace ReelBolt.Inference.Api.Controllers.PublicApi.Dto;

public sealed record PublicSocialAccountView(string Id, string Platform, string? Name, string Status, string? Problem);

public sealed record PublicSocialPostView(
    string Id, string ProjectId, string AccountId, string Status, string Platform, string? Title, string? Text,
    IReadOnlyList<string> Hashtags, string? ScheduledLocal, string? TimeZone, DateTime? ScheduledAt,
    DateTime? PublishedAt, string? Link, string? Failure);

public sealed record PublicSocialPostListView(int Total, IReadOnlyList<PublicSocialPostView> Posts);

public sealed record PublicMetricReadingView(
    DateTime CapturedAt, long? Views, long? Likes, long? Comments, long? Shares, long? Saves, string Source);

public sealed record PublicMetricTotalsView(long? Views, long? Likes, long? Comments, long? Shares, long? Saves);

public sealed record PublicPlatformMetricsView(string Platform, int Posts, PublicMetricTotalsView Totals);

public sealed record PublicPublishedPostMetricsView(
    string PostId, string ProjectId, string Platform, string? Title, DateTime? PublishedAt, string? Link,
    PublicMetricReadingView? Latest);

public sealed record PublicPostReadingsView(
    string PostId, string Platform, string Status, IReadOnlyList<PublicMetricReadingView> Readings,
    PublicMetricReadingView? Latest, DateTime? NextReadingAt);

public sealed record PublicPostPerformanceView(
    int? Days, int? PublishedPosts, PublicMetricTotalsView? Totals, IReadOnlyList<PublicPlatformMetricsView>? Platforms,
    IReadOnlyList<PublicPublishedPostMetricsView>? Posts, PublicPostReadingsView? Post);
