using System.Text.Json.Serialization;

namespace ReelBolt.Inference.Api.Controllers.PublicApi.Dto;

// The public v1 resource shapes. Their OWN types, never the dashboard DTOs, so the dashboard can change
// freely. Ids are strings, timestamps ISO UTC, enums camelCase strings; never a storage key or bucket.

public sealed record PublicProjectView(string Id, string Name, string? Description, DateTime CreatedAt, DateTime UpdatedAt);

public sealed record PublicCreateProjectRequest(string? Name, string? Description);

public sealed record PublicFileView(
    string Id, string Name, string Path, string MimeType, long SizeBytes, DateTime CreatedAt, string Status);

public sealed record PublicCreateUploadRequest(string? FileName, string? DirectoryPath, long? SizeBytes, string? MimeType);

public sealed record PublicUploadPartView(int PartNumber, string Url, DateTime ExpiresAt);

/// <summary>
/// <c>mode</c> is <c>single</c> (one PUT of the whole file to <c>parts[0].url</c>, sending
/// <c>headers</c>) or <c>multipart</c> (PUT each <c>partSizeBytes</c> slice to its part url and keep the ETag).
/// </summary>
public sealed record PublicUploadView(
    string UploadId, string Mode, IReadOnlyList<PublicUploadPartView> Parts, long PartSizeBytes,
    IReadOnlyDictionary<string, string> Headers);

public sealed record PublicCompletedPart(int PartNumber, string? Etag);

public sealed record PublicCompleteUploadRequest(IReadOnlyList<PublicCompletedPart>? Parts);

public sealed record PublicImportFileRequest(string? Url, string? FileName, string? DirectoryPath);

public sealed record PublicDownloadLinkView(string Url, DateTimeOffset ExpiresAt);

public sealed record PublicTemplateView(string Key, string Name, string Description, string CostClass, bool RequiresUserInput);

public sealed record PublicWorkflowStepView(int Order, string Type, string Name);

/// <summary>One option of a choice input: the value to send in <c>brief.inputs</c> and its label.</summary>
public sealed record PublicAppInputOptionView(System.Text.Json.JsonElement Value, string? Label);

/// <summary>
/// One field of the workflow's page. A typed app input (<c>kind</c> "input") has <c>id</c> and <c>type</c>: send its value as
/// <c>brief.inputs[id]</c> when starting a run.
/// </summary>
public sealed record PublicAppInputView(
    string Kind, string? Field, string? Role, string? Label, double? Min, double? Max,
    string? Id = null, string? Type = null, bool? Required = null,
    IReadOnlyList<PublicAppInputOptionView>? Options = null, string? Unit = null,
    System.Text.Json.JsonElement? Default = null, string? Help = null, string? Example = null,
    int? MaxLength = null, double? Step = null);

public sealed record PublicWorkflowView(
    string Id, string Name, string? Description, string? TemplateKey,
    IReadOnlyList<PublicWorkflowStepView> Steps, IReadOnlyList<PublicAppInputView> AppInputs,
    string CostClass, DateTime CreatedAt, DateTime UpdatedAt,
    System.Text.Json.JsonElement? InputSchema = null);

public sealed record PublicCreateWorkflowRequest(string? TemplateKey, string? Name);

public sealed record PublicUpdateProjectRequest(string? Name, string? Description, bool? AnalyzeOnUpload = null);

public sealed record PublicProjectOrganizationRequest(IReadOnlyList<Guid>? TagIds, Guid? FolderId);

public sealed record PublicProjectTagRequest(string? Name, string? Color);

public sealed record PublicProjectTagView(string Id, string Name, string Color, int ProjectCount, DateTime CreatedAt);

public sealed record PublicProjectFolderRequest(string? Name);

public sealed record PublicProjectFolderView(string Id, string Name, int ProjectCount, DateTime CreatedAt);

public sealed record PublicProjectReadinessView(
    string ProjectId, string ProjectName, int VideoFiles, int AudioFiles, int ImageFiles, int CodeFiles,
    int ArchiveFiles, int UnpackingArchives, bool HasDesignProfile, bool HasSelectableVoice,
    IReadOnlyList<string> ProviderCapabilities);

public sealed record PublicFileContentView(
    string Id, string Name, string? Path, string MimeType, long SizeBytes, string Content, bool Truncated);

public sealed record PublicWriteFileContentRequest(
    string? Content, string? FileName = null, string? DirectoryPath = null, string? MimeType = null);

public sealed record PublicFileEdit(string? OldText, string? NewText, bool ReplaceAll = false);

public sealed record PublicEditFileContentRequest(IReadOnlyList<PublicFileEdit>? Edits);

public sealed record PublicInsertFileLinesRequest(int AfterLine, string? Text);

public sealed record PublicFileLinesView(
    string Id, string Name, string? Path, int StartLine, int EndLine, int TotalLines, int TotalChars,
    bool Truncated, string Content, string? TruncatedBy = null);

public sealed record PublicFileWriteView(
    string Id, string Name, string? Path, string MimeType, long SizeBytes, bool Overwritten);

public sealed record PublicPatchWorkflowRequest(IReadOnlyList<ReelBolt.Inference.Api.Agents.Tools.WorkflowPatchOperation>? Operations);

public sealed record PublicCloneWorkflowRequest(string? Name, Guid? TargetProjectId);

public sealed record PublicValidateWorkflowRequest(
    IReadOnlyList<ReelBolt.Inference.Api.Controllers.Dto.CreateWorkflowStepRequest>? Steps);

public sealed record PublicWorkflowValidationView(bool Valid, IReadOnlyList<string> Errors);

public sealed record PublicAgentView(
    string Id, string Name, string Description, string AgentType, bool IsBuiltIn, string? Color,
    bool GeneratesOutput, string? OutputSchemaName);

public sealed record PublicUsageView(
    bool BillingEnabled,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? Balance = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? Reserved = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? Available = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Plan = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTime? RenewsAt = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? AllowanceIncludedCredits = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? AllowanceUsedCredits = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTime? AllowancePeriodStart = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTime? AllowancePeriodEnd = null);

public sealed record PublicValidateWorkflowDraftRequest(
    IReadOnlyList<ReelBolt.Inference.Api.Controllers.Dto.CreateWorkflowStepRequest>? Steps,
    System.Text.Json.JsonElement? Brief = null,
    System.Text.Json.JsonElement? AppManifest = null);

public sealed record PublicPronunciationRequest(string? Term, string? Spelling, bool? CaseSensitive);

public sealed record PublicPronunciationEntryView(
    string Id, string Term, string Spelling, bool CaseSensitive, DateTime UpdatedAt);

public sealed record PublicSfxItemView(
    string Id, string Slug, string Title, string Category, IReadOnlyList<string> Tags, int DurationMs,
    long SizeBytes, string MimeType, string Licence, string? Author, string? SourceUrl);

public sealed record PublicSfxSearchView(
    IReadOnlyList<PublicSfxItemView> Items, int Total, int Page, int PageSize,
    IReadOnlyList<PublicSfxCategoryCount> Categories);

public sealed record PublicSfxCategoryCount(string Category, int Count);

public sealed record PublicSfxAddRequest(Guid? SoundId);

public sealed record PublicSfxAddView(string MediaRef, string FileId, string Name);

public sealed record PublicTimelineRunSource(Guid? RunId, Guid? StepResultId);

public sealed record PublicTimelineFromRunRequest(PublicTimelineRunSource? Source, string? Name);

public sealed record PublicTimelineOpsRequest(
    int? BaseRevision, IReadOnlyList<System.Text.Json.JsonElement>? Ops, bool? Undo = null, Guid? ChangeSetId = null);

public sealed record PublicTimelineChangesApplyRequest(Guid? ChangeSetId, int? BaseRevision, int? ChangeSetSeen);

public sealed record PublicTimelineChangesRejectRequest(Guid? ChangeSetId);

public sealed record PublicTimelineSilenceTrimRequest(
    int? BaseRevision, System.Text.Json.JsonElement? Policy = null, System.Text.Json.JsonElement? Scope = null);

public sealed record PublicTimelineFollowRequest(string? Subject, string? Anchor, string? Reason = null);

public sealed record PublicTimelineRegionEffectRequest(string? Region, string? Anchor, string? Effect, string? Reason = null);

public sealed record PublicTimelinePinRequest(
    string? Region, string? Anchor, string? Content, string? Surface = null, string? Matte = null,
    string? Reflections = null, string? Fit = null, double? Overscan = null, int? SourceIndex = null,
    double? MinConfidence = null, int? MaxMeshCells = null, double? MeshTolerancePx = null,
    double? MinCurvature = null, string? Reason = null);

public sealed record PublicTimelineProposalRequest(
    string? Craft, string? Instruction, IReadOnlyList<string>? Scope = null, string? Quote = null);

public sealed record PublicVideoEventsWindowRequest(string? FromEventId, string? ToEventId, Guid? ExecutionId = null);



public sealed record PublicStepCatalogView(IReadOnlyList<ReelBolt.Shared.Workflows.StepCard> Steps);

public sealed record PublicStepSchemaView(string StepType, bool HasConfig, System.Text.Json.Nodes.JsonNode? Schema);

public sealed record PublicTemplateListView(IReadOnlyList<PublicTemplateView> Data);

public sealed record PublicFileOutlineHeading(int Line, int Level, string Text);

public sealed record PublicFileOutlineView(
    string Kind, int TotalLines, int TotalChars, string? Note,
    IReadOnlyList<PublicFileOutlineHeading>? Headings, bool? Truncated);

public sealed record PublicWorkflowPatchResultView(
    Guid WorkflowId, string WorkflowName, Guid ProjectId, string ProjectName, int StepCount, int ChangedSteps);

public sealed record PublicWorkflowCloneResultView(
    Guid WorkflowId, string WorkflowName, Guid ProjectId, string ProjectName, int StepCount,
    Guid ClonedFromWorkflowId, bool FootageSharingPermissionTurnedOff);
