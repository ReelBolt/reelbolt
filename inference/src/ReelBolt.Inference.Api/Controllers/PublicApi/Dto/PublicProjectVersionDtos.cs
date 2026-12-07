namespace ReelBolt.Inference.Api.Controllers.PublicApi.Dto;

public sealed record PublicProjectVersionView(
    int Number, string? Name, string Cause, DateTime CreatedAt, DateTime? ExpiresAt, string? CreatedBy,
    int ItemCount, long TotalBytes);

public sealed record PublicProjectVersionsView(
    IReadOnlyList<PublicProjectVersionView> Versions, int RetentionDays, long HistoryBytes);

public sealed record PublicSaveVersionRequest(string? Name);

public sealed record PublicProjectChangeView(string Kind, string Name, string? PreviousName, string Change);

public sealed record PublicProjectChangesView(
    PublicProjectVersionView From, string To, IReadOnlyList<PublicProjectChangeView> Changes,
    int UnchangedCount, bool Truncated);

public sealed record PublicRestoreVersionRequest(string? Scope, IReadOnlyList<string>? Items);

public sealed record PublicRestoredItemView(string Kind, string Name);

public sealed record PublicSkippedItemView(string Kind, string Name, string Reason);

public sealed record PublicRestoreNoticeView(string Kind, string Name, string Code);

public sealed record PublicRestoreVersionView(
    int VersionNumber, string? VersionName, int? SafetyVersionNumber,
    IReadOnlyList<PublicRestoredItemView> Restored, IReadOnlyList<PublicRestoredItemView> Removed,
    IReadOnlyList<PublicSkippedItemView> Skipped, IReadOnlyList<PublicRestoreNoticeView> Notices);
