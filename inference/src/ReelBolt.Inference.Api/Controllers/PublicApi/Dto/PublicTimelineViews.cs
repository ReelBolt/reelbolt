namespace ReelBolt.Inference.Api.Controllers.PublicApi.Dto;

public sealed record PublicUnplacedItemView(string? Track, string? ItemId, string? Label, string? Reason);

public sealed record PublicTimelineCreatedView(string EditTimelineId, int Revision, IReadOnlyList<PublicUnplacedItemView>? UnplacedItems);

public sealed record PublicUndoView(bool Stored, string? ChangeSetId, int Ops, string? Note);

public sealed record PublicSilenceGapView(double StartSec, double EndSec, string? Reason);

public sealed record PublicSilenceReportView(
    string? Source, int GapsConsidered, int GapsTouched, double SecondsRemoved, double SecondsMuted,
    IReadOnlyList<PublicSilenceGapView>? LeftAlone);

public sealed record PublicTimelineEditView(
    string? EditTimelineId, string? ChangeSetId, int? Revision, int? Staged, int? LandsAtRevision, bool? Applied,
    int? AppliedCount, IReadOnlyList<string>? AppliedIds, IReadOnlyList<string>? Dropped, PublicUndoView? Inverse,
    PublicSilenceReportView? Report);

public sealed record PublicChangeSetDecisionView(string ChangeSetId, string State, bool Already);

public sealed record PublicTimelineItemView(
    string Item, string? Kind, string? Lane, IReadOnlyList<string>? Ids, IReadOnlyDictionary<string, string?>? Words,
    string? Text, string? Author, string? Reason, string? Source, string? Track, string? Name,
    IReadOnlyList<PublicPendingChangeView>? Pending);

public sealed record PublicPendingChangeView(string? Change, IReadOnlyList<string>? Items);

public sealed record PublicTimelineCheckView(
    int Revision, int Items, IReadOnlyDictionary<string, int>? Lanes, IReadOnlyList<string>? Writable,
    int? StagedItems, IReadOnlyList<PublicPendingChangeView>? Pending, IReadOnlyList<string>? PendingOverlaps);

public sealed record PublicChangeEntryView(int Revision, string? Author, IReadOnlyList<string>? Actions);

public sealed record PublicDiffEntryView(string? Id, string? Track, string? Item, string? Kind, IReadOnlyList<string>? Fields);

public sealed record PublicRevisionDiffView(
    int FromRevision, int ToRevision, IReadOnlyList<PublicDiffEntryView>? Added,
    IReadOnlyList<PublicDiffEntryView>? Removed, IReadOnlyList<PublicDiffEntryView>? Changed);

public sealed record PublicUnplacedAnchorView(string? ItemId, string? AnchorId, string? Reason);

public sealed record PublicTimelineChangesView(
    int Revision, IReadOnlyList<PublicChangeEntryView>? Changes, PublicRevisionDiffView? Diff,
    IReadOnlyList<PublicUnplacedAnchorView>? UnplacedAnchors, IReadOnlyList<PublicPendingChangeView>? Pending);

public sealed record PublicProposalView(
    string Status, string? Message, double? EstimatedCredits, double? CreditsUsed, string? Summary, int? Staged,
    string? Quote, IReadOnlyList<string>? Reasons);

public sealed record PublicBeatsView(
    string? Status, string? FileName, double? Bpm, string? TempoWord, double? Confidence, bool? Steady,
    int? BeatsPerBar, double? DurationSec, double? AnalysedSec, double? DropSec, double? OutroSec, int? BarCount,
    IReadOnlyList<double>? BarTimesSec, bool? Truncated, string? Message);

public sealed record PublicVideoEventView(
    string Id, string? Type, string? Strength, string? Region, string? What, string? Seen, string? Kind,
    string? Speech, string? Shot);

public sealed record PublicVideoEventsView(
    int Total, int Shown, bool Truncated, IReadOnlyList<PublicVideoEventView>? Events);

public sealed record PublicVideoWindowView(
    string? From, string? To, int EventCount, IReadOnlyList<string>? Motion,
    IReadOnlyList<PublicVideoEventView>? Events, int? Suppressed, IReadOnlyList<PublicVideoSpeechView>? Speech);

public sealed record PublicVideoSpeechView(string? Id, string? Text);
