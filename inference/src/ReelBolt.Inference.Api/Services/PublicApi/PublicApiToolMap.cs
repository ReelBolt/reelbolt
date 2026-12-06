using System;
using System.Collections.Generic;
using System.Linq;

namespace ReelBolt.Inference.Api.Services.PublicApi;

/// <summary>
/// Whether one published MCP tool reaches a REST entity operation, is deliberately absent, or (ApiOnly) is a REST
/// operation that has no assistant tool and is named by its own entity operation.
/// </summary>
public enum PublicApiMappingKind { EntityOperation, Excluded, ApiOnly }

/// <summary>
/// One row of the public-API parity map: a published MCP tool name, the REST entity operation that
/// reaches the same capability, and the route that serves it today (null while the operation is still
/// missing), or the reason the tool is not exposed. The table is checked against the live MCP catalog
/// by <c>PublicApiToolMapTests</c>; a tool that is neither mapped nor excluded fails the build.
/// </summary>
public sealed record PublicApiToolMapping(
    string Tool,
    PublicApiMappingKind Kind,
    string? Entity = null,
    string? Operation = null,
    string? Route = null,
    string? ExclusionReason = null)
{
    /// <summary>A row for a route that has no assistant tool; the row is keyed by its operation id.</summary>
    public static PublicApiToolMapping ApiOnly(string entity, string operation, string route) =>
        new($"{entity}.{operation}", PublicApiMappingKind.ApiOnly, entity, operation, route);

    /// <summary>The operationId this row gives its route in the public document, or null for an exclusion.</summary>
    public string? OperationId => Kind == PublicApiMappingKind.Excluded ? null : $"{Entity}.{Operation}";
}

/// <summary>
/// The public API's parity contract with the assistant surface (docs/design/public-api-parity.md).
/// Every published MCP tool maps to one entity operation, or to a named exclusion. A route of null
/// means the operation is a known gap: the entity and operation are agreed, the route is not built yet.
/// </summary>
public static class PublicApiToolMap
{
    /// <summary>Every row, ordinal by tool name.</summary>
    public static readonly IReadOnlyList<PublicApiToolMapping> All =
    [
        new("AddFlash", PublicApiMappingKind.EntityOperation, "timelines", "ops.apply"),
        new("AddGraphicAsset", PublicApiMappingKind.EntityOperation, "timelines", "ops.apply"),
        new("AddLibraryVoice", PublicApiMappingKind.EntityOperation, "projects", "voices.addLibrary", Route: "POST /api/public/v1/projects/{projectId}/voices"),
        new("AddMove", PublicApiMappingKind.EntityOperation, "timelines", "ops.apply"),
        new("AddNote", PublicApiMappingKind.EntityOperation, "timelines", "ops.apply"),
        new("AddPictureLayerFromFile", PublicApiMappingKind.EntityOperation, "pictureDocuments", "layers.addFromFile", Route: "POST /api/public/v1/projects/{projectId}/picture-documents/{documentId}/layers/from-file"),
        new("AddRamp", PublicApiMappingKind.EntityOperation, "timelines", "ops.apply"),
        new("AddSoundEffect", PublicApiMappingKind.EntityOperation, "projects", "soundEffects.add", Route: "POST /api/public/v1/projects/{projectId}/sound-effects"),
        new("AddTextLayer", PublicApiMappingKind.EntityOperation, "pictureDocuments", "layers.addText", Route: "POST /api/public/v1/projects/{projectId}/picture-documents/{documentId}/layers/text"),
        new("AddTitle", PublicApiMappingKind.EntityOperation, "timelines", "ops.apply"),
        new("ApplyRegionEffect", PublicApiMappingKind.EntityOperation, "timelines", "regionEffects.create", Route: "POST /api/public/v1/projects/{projectId}/timelines/{timelineId}/region-effects"),
        new("ApplySilenceTrim", PublicApiMappingKind.EntityOperation, "timelines", "silenceTrim.create", Route: "POST /api/public/v1/projects/{projectId}/timelines/{timelineId}/silence-trim"),
        new("ApplyTimelineChanges", PublicApiMappingKind.EntityOperation, "timelines", "changes.apply", Route: "POST /api/public/v1/projects/{projectId}/timelines/{timelineId}/changes/apply"),
        new("ApplyTimelineOps", PublicApiMappingKind.EntityOperation, "timelines", "ops.apply", Route: "POST /api/public/v1/projects/{projectId}/timelines/{timelineId}/ops"),
        new("AskSpecialist", PublicApiMappingKind.EntityOperation, "timelines", "proposals.create", Route: "POST /api/public/v1/projects/{projectId}/timelines/{timelineId}/proposals"),
        new("ApplyPictureOps", PublicApiMappingKind.EntityOperation, "pictureDocuments", "ops.apply", Route: "POST /api/public/v1/projects/{projectId}/picture-documents/{documentId}/ops"),
        new("BeginUpload", PublicApiMappingKind.EntityOperation, "files", "upload.begin", Route: "POST /api/public/v1/projects/{projectId}/files/uploads"),
        new("ChangePictureCanvas", PublicApiMappingKind.EntityOperation, "pictureDocuments", "canvas.update", Route: "PATCH /api/public/v1/projects/{projectId}/picture-documents/{documentId}"),
        new("CheckTimeline", PublicApiMappingKind.EntityOperation, "timelines", "check", Route: "POST /api/public/v1/projects/{projectId}/timelines/{timelineId}/check"),
        new("CleanAudio", PublicApiMappingKind.EntityOperation, "projects", "media.cleanup", Route: "POST /api/public/v1/projects/{projectId}/media/{mediaRef}/audio-cleanup"),
        new("CloneWorkflow", PublicApiMappingKind.EntityOperation, "workflows", "clone", Route: "POST /api/public/v1/projects/{projectId}/workflows/{workflowId}/clone"),
        new("CompleteUpload", PublicApiMappingKind.EntityOperation, "files", "upload.complete", Route: "POST /api/public/v1/projects/{projectId}/files/uploads/{uploadId}/complete"),
        new("CopyMarketplaceRecipe", PublicApiMappingKind.EntityOperation, "projects", "marketplaceCopies.create", Route: "POST /api/public/v1/projects/{projectId}/marketplace-copies"),
        new("CreateAvatarVariant", PublicApiMappingKind.EntityOperation, "projects", "avatars.variants.create", Route: "POST /api/public/v1/projects/{projectId}/avatars/{avatarId}/variants"),
        new("CreateEditTimeline", PublicApiMappingKind.EntityOperation, "timelines", "create", Route: "POST /api/public/v1/projects/{projectId}/timelines"),
        new("CreateEditTimelineFromRun", PublicApiMappingKind.EntityOperation, "timelines", "createFromRun", Route: "POST /api/public/v1/projects/{projectId}/timelines/from-run"),
        new("CreateFromTemplate", PublicApiMappingKind.EntityOperation, "workflows", "create", Route: "POST /api/public/v1/projects/{projectId}/workflows"),
        new("CreateObjectAvatar", PublicApiMappingKind.EntityOperation, "projects", "avatars.createObject", Route: "POST /api/public/v1/projects/{projectId}/avatars/objects"),
        new("CheckPicture", PublicApiMappingKind.EntityOperation, "pictureDocuments", "check", Route: "GET /api/public/v1/projects/{projectId}/picture-documents/{documentId}/check"),
        new("CreatePictureDocument", PublicApiMappingKind.EntityOperation, "pictureDocuments", "create", Route: "POST /api/public/v1/projects/{projectId}/picture-documents"),
        new("CreateProject", PublicApiMappingKind.EntityOperation, "projects", "create", Route: "POST /api/public/v1/projects"),
        new("CutOutPictureSubject", PublicApiMappingKind.EntityOperation, "pictureDocuments", "subjects.cutOut", Route: "POST /api/public/v1/projects/{projectId}/picture-documents/{documentId}/subjects"),
        new("DecideDesignChange", PublicApiMappingKind.EntityOperation, "projects", "designSystem.changes.decide", Route: "POST /api/public/v1/projects/{projectId}/design-system/changes/{changeId}/decision"),
        new("DeletePictureDocument", PublicApiMappingKind.EntityOperation, "pictureDocuments", "delete", Route: "DELETE /api/public/v1/projects/{projectId}/picture-documents/{documentId}"),
        new("DeletePictureLayers", PublicApiMappingKind.EntityOperation, "pictureDocuments", "layers.delete", Route: "DELETE /api/public/v1/projects/{projectId}/picture-documents/{documentId}/layers/{layerId}"),
        new("DeleteProject", PublicApiMappingKind.EntityOperation, "projects", "delete", Route: "DELETE /api/public/v1/projects/{projectId}"),
        new("DeleteProjectFile", PublicApiMappingKind.EntityOperation, "files", "delete", Route: "DELETE /api/public/v1/projects/{projectId}/files/{fileId}"),
        new("DeleteWorkflow", PublicApiMappingKind.EntityOperation, "workflows", "delete", Route: "DELETE /api/public/v1/projects/{projectId}/workflows/{workflowId}"),
        new("DescribePictureDocument", PublicApiMappingKind.EntityOperation, "pictureDocuments", "get", Route: "GET /api/public/v1/projects/{projectId}/picture-documents/{documentId}"),
        new("DescribeTimelineItem", PublicApiMappingKind.EntityOperation, "timelines", "items.get", Route: "GET /api/public/v1/projects/{projectId}/timelines/{timelineId}/items/{itemId}"),
        new("DescribeVideoWindow", PublicApiMappingKind.EntityOperation, "media", "events.window", Route: "POST /api/public/v1/projects/{projectId}/media/video-events/window"),
        new("DesignGraphic", PublicApiMappingKind.EntityOperation, "pictureDocuments", "graphics.create", Route: "POST /api/public/v1/projects/{projectId}/picture-documents/{documentId}/graphics"),
        new("DuplicatePictureDocument", PublicApiMappingKind.EntityOperation, "pictureDocuments", "duplicate", Route: "POST /api/public/v1/projects/{projectId}/picture-documents/{documentId}/duplicate"),
        new("EditPictureLayers", PublicApiMappingKind.EntityOperation, "pictureDocuments", "layers.edit", Route: "PATCH /api/public/v1/projects/{projectId}/picture-documents/{documentId}/layers/{layerId}"),
        new("EditProjectFile", PublicApiMappingKind.EntityOperation, "files", "edit", Route: "PATCH /api/public/v1/projects/{projectId}/files/{fileId}/content"),
        new("EnhanceVideo", PublicApiMappingKind.EntityOperation, "projects", "media.enhance", Route: "POST /api/public/v1/projects/{projectId}/media/{mediaRef}/video-enhance"),
        new("EstimateWorkflowRun", PublicApiMappingKind.EntityOperation, "workflows", "estimate", Route: "POST /api/public/v1/projects/{projectId}/workflows/{workflowId}/estimate"),
        new("ExecuteWorkflow", PublicApiMappingKind.EntityOperation, "runs", "create", Route: "POST /api/public/v1/projects/{projectId}/workflows/{workflowId}/runs"),
        new("ExportPicture", PublicApiMappingKind.EntityOperation, "pictureDocuments", "exports.create", Route: "POST /api/public/v1/projects/{projectId}/picture-documents/{documentId}/exports"),
        new("ExtractObjectFromVideo", PublicApiMappingKind.EntityOperation, "projects", "avatars.extractObject", Route: "POST /api/public/v1/projects/{projectId}/avatars/extract-object"),
        new("FollowSubject", PublicApiMappingKind.EntityOperation, "timelines", "follow", Route: "POST /api/public/v1/projects/{projectId}/timelines/{timelineId}/follow"),
        new("GenerateSubjectClip", PublicApiMappingKind.EntityOperation, "projects", "subjectClips.create", Route: "POST /api/public/v1/projects/{projectId}/subject-clips"),
        new("GetChangeOptions", PublicApiMappingKind.EntityOperation, "runs", "changeOptions", Route: "GET /api/public/v1/projects/{projectId}/runs/{runId}/change-capabilities"),
        new("GetCreditBalance", PublicApiMappingKind.EntityOperation, "usage", "get", Route: "GET /api/public/v1/usage"),
        new("GetDesignSystem", PublicApiMappingKind.EntityOperation, "projects", "designSystem.get", Route: "GET /api/public/v1/projects/{projectId}/design-system"),
        new("GetExecutionStatus", PublicApiMappingKind.EntityOperation, "runs", "get", Route: "GET /api/public/v1/projects/{projectId}/runs/{runId}"),
        new("GetMarketplaceRecipe", PublicApiMappingKind.EntityOperation, "marketplace", "recipes.get", Route: "GET /api/public/v1/marketplace/recipes/{recipeId}"),
        new("GetMediaAnalysis", PublicApiMappingKind.EntityOperation, "media", "analysis.get", Route: "GET /api/public/v1/projects/{projectId}/media/{mediaRef}/analysis/{kind}"),
        new("GetMusicBeats", PublicApiMappingKind.EntityOperation, "media", "beats", Route: "GET /api/public/v1/projects/{projectId}/media/{mediaRef}/beats"),
        new("GetOutput", PublicApiMappingKind.EntityOperation, "runs", "outputs", Route: "GET /api/public/v1/projects/{projectId}/runs/{runId}/outputs"),
        new("GetPictureUsage", PublicApiMappingKind.EntityOperation, "files", "pictureUsage", Route: "GET /api/public/v1/projects/{projectId}/files/{fileId}/picture-usage"),
        new("GetPostPerformance", PublicApiMappingKind.EntityOperation, "socialPosts", "performance", Route: "GET /api/public/v1/social-posts/performance"),
        new("GetProject", PublicApiMappingKind.EntityOperation, "projects", "get", Route: "GET /api/public/v1/projects/{projectId}"),
        new("GetProjectChanges", PublicApiMappingKind.EntityOperation, "projects", "changes.get", Route: "GET /api/public/v1/projects/{projectId}/versions/{fromVersion}/changes"),
        new("GetProjectFileOutline", PublicApiMappingKind.EntityOperation, "files", "outline", Route: "GET /api/public/v1/projects/{projectId}/files/{fileId}/outline"),
        new("GetProjectReadiness", PublicApiMappingKind.EntityOperation, "projects", "readiness", Route: "GET /api/public/v1/projects/{projectId}/readiness"),
        new("GetStepCatalog", PublicApiMappingKind.EntityOperation, "catalog", "steps", Route: "GET /api/public/v1/step-catalog"),
        new("GetTimelineRender", PublicApiMappingKind.EntityOperation, "timelines", "renders.get", Route: "GET /api/public/v1/projects/{projectId}/timelines/{timelineId}/renders/{executionId}"),
        new("GetWorkflow", PublicApiMappingKind.EntityOperation, "workflows", "get", Route: "GET /api/public/v1/projects/{projectId}/workflows/{workflowId}"),
        new("GetWorkflowExecution", PublicApiMappingKind.EntityOperation, "runs", "get", Route: "GET /api/public/v1/projects/{projectId}/runs/{runId}"),
        new("GetWorkflowTemplate", PublicApiMappingKind.EntityOperation, "templates", "get", Route: "GET /api/public/v1/templates/{templateKey}"),
        new("GreenScreenInsert", PublicApiMappingKind.EntityOperation, "workflows", "create", Route: "POST /api/public/v1/projects/{projectId}/workflows"),
        new("ImportFileFromUrl", PublicApiMappingKind.EntityOperation, "files", "import", Route: "POST /api/public/v1/projects/{projectId}/files/import"),
        new("ImportLibraryAvatar", PublicApiMappingKind.EntityOperation, "projects", "avatars.import", Route: "POST /api/public/v1/projects/{projectId}/avatars/import"),
        new("InsertProjectFileLines", PublicApiMappingKind.EntityOperation, "files", "insert", Route: "POST /api/public/v1/projects/{projectId}/files/{fileId}/lines"),
        new("KeepSpans", PublicApiMappingKind.EntityOperation, "timelines", "ops.apply"),
        new("ListAgents", PublicApiMappingKind.EntityOperation, "agents", "list", Route: "GET /api/public/v1/agents"),
        new("ListAvatarLibrary", PublicApiMappingKind.EntityOperation, "avatarLibrary", "list", Route: "GET /api/public/v1/projects/{projectId}/avatar-library"),
        new("ListDesignChanges", PublicApiMappingKind.EntityOperation, "projects", "designSystem.changes.list", Route: "GET /api/public/v1/projects/{projectId}/design-system/changes"),
        new("ListPictureDocuments", PublicApiMappingKind.EntityOperation, "pictureDocuments", "list", Route: "GET /api/public/v1/projects/{projectId}/picture-documents"),
        new("ListPictureExports", PublicApiMappingKind.EntityOperation, "pictureDocuments", "exports.list", Route: "GET /api/public/v1/projects/{projectId}/picture-documents/{documentId}/exports"),
        new("ListPictureTools", PublicApiMappingKind.EntityOperation, "pictureDocuments", "tools", Route: "GET /api/public/v1/projects/{projectId}/picture-documents/{documentId}/tools"),
        new("ListProjectAvatars", PublicApiMappingKind.EntityOperation, "projects", "avatars.list", Route: "GET /api/public/v1/projects/{projectId}/avatars"),
        new("ListProjectFiles", PublicApiMappingKind.EntityOperation, "files", "list", Route: "GET /api/public/v1/projects/{projectId}/files"),
        new("ListProjectVersions", PublicApiMappingKind.EntityOperation, "projects", "versions.list", Route: "GET /api/public/v1/projects/{projectId}/versions"),
        new("ListProjectVoices", PublicApiMappingKind.EntityOperation, "projects", "voices.list", Route: "GET /api/public/v1/projects/{projectId}/voices"),
        new("ListProjects", PublicApiMappingKind.EntityOperation, "projects", "list", Route: "GET /api/public/v1/projects"),
        new("ListScheduledPosts", PublicApiMappingKind.EntityOperation, "socialPosts", "list", Route: "GET /api/public/v1/social-posts"),
        new("ListSocialAccounts", PublicApiMappingKind.EntityOperation, "socialAccounts", "list", Route: "GET /api/public/v1/social-accounts"),
        new("ListStepSchemas", PublicApiMappingKind.EntityOperation, "catalog", "stepSchemas", Route: "GET /api/public/v1/step-schemas"),
        new("ListStyles", PublicApiMappingKind.EntityOperation, "styles", "list", Route: "GET /api/public/v1/styles"),
        new("ListTimelineChanges", PublicApiMappingKind.EntityOperation, "timelines", "changes.list", Route: "GET /api/public/v1/projects/{projectId}/timelines/{timelineId}/changes"),
        new("ListVideoEvents", PublicApiMappingKind.EntityOperation, "media", "events.list", Route: "GET /api/public/v1/projects/{projectId}/media/video-events"),
        new("ListWorkflowExecutions", PublicApiMappingKind.EntityOperation, "runs", "list", Route: "GET /api/public/v1/projects/{projectId}/runs"),
        new("ListWorkflowTemplates", PublicApiMappingKind.EntityOperation, "templates", "list", Route: "GET /api/public/v1/templates"),
        new("ListWorkflows", PublicApiMappingKind.EntityOperation, "workflows", "list", Route: "GET /api/public/v1/projects/{projectId}/workflows"),
        new("LookAtOutput", PublicApiMappingKind.EntityOperation, "outputs", "look"),
        new("LookAtPicture", PublicApiMappingKind.EntityOperation, "pictureDocuments", "look", Route: "POST /api/public/v1/projects/{projectId}/picture-documents/{documentId}/look"),
        new("ObjectEffect", PublicApiMappingKind.EntityOperation, "timelines", "objectEffects.create", Route: "POST /api/public/v1/projects/{projectId}/timelines/{timelineId}/object-effects"),
        new("PatchWorkflow", PublicApiMappingKind.EntityOperation, "workflows", "patch", Route: "PATCH /api/public/v1/projects/{projectId}/workflows/{workflowId}"),
        new("PinScreen", PublicApiMappingKind.EntityOperation, "timelines", "pins.create", Route: "POST /api/public/v1/projects/{projectId}/timelines/{timelineId}/pins"),
        new("PlaceMusic", PublicApiMappingKind.EntityOperation, "timelines", "ops.apply"),
        new("PlaceSound", PublicApiMappingKind.EntityOperation, "timelines", "ops.apply"),
        new("ReadProjectFile", PublicApiMappingKind.EntityOperation, "files", "content", Route: "GET /api/public/v1/projects/{projectId}/files/{fileId}/content"),
        new("ReadProjectFileLines", PublicApiMappingKind.EntityOperation, "files", "lines", Route: "GET /api/public/v1/projects/{projectId}/files/{fileId}/lines"),
        new("ReadProjectTranscript", PublicApiMappingKind.EntityOperation, "media", "transcript.get", Route: "GET /api/public/v1/projects/{projectId}/media/{mediaRef}/transcript"),
        new("ReadTimeline", PublicApiMappingKind.EntityOperation, "timelines", "get", Route: "GET /api/public/v1/projects/{projectId}/timelines/{timelineId}"),
        new("RejectTimelineChanges", PublicApiMappingKind.EntityOperation, "timelines", "changes.reject", Route: "POST /api/public/v1/projects/{projectId}/timelines/{timelineId}/changes/reject"),
        new("RemoveItem", PublicApiMappingKind.EntityOperation, "timelines", "ops.apply"),
        new("RemovePictureLayerMatte", PublicApiMappingKind.EntityOperation, "pictureDocuments", "layers.matte.delete", Route: "DELETE /api/public/v1/projects/{projectId}/picture-documents/{documentId}/layers/{layerId}/matte"),
        new("RemoveSpan", PublicApiMappingKind.EntityOperation, "timelines", "ops.apply"),
        new("RenderTimeline", PublicApiMappingKind.EntityOperation, "timelines", "render", Route: "POST /api/public/v1/projects/{projectId}/timelines/{timelineId}/render"),
        new("RestoreProjectVersion", PublicApiMappingKind.EntityOperation, "projects", "versions.restore", Route: "POST /api/public/v1/projects/{projectId}/versions/{versionNumber}/restore"),
        new("ReviseComposition", PublicApiMappingKind.EntityOperation, "runs", "revisions.create", Route: "POST /api/public/v1/projects/{projectId}/runs/{runId}/revisions"),
        new("ReviseItem", PublicApiMappingKind.EntityOperation, "timelines", "ops.apply"),
        new("RunPictureTool", PublicApiMappingKind.EntityOperation, "pictureDocuments", "operations.run", Route: "POST /api/public/v1/projects/{projectId}/picture-documents/{documentId}/operations"),
        new("SaveDesignSystem", PublicApiMappingKind.EntityOperation, "projects", "designSystem.save", Route: "POST /api/public/v1/projects/{projectId}/design-system/drafts"),
        new("SaveOutputAsFile", PublicApiMappingKind.EntityOperation, "outputs", "copyToFiles"),
        new("SaveProjectVersion", PublicApiMappingKind.EntityOperation, "projects", "versions.create", Route: "POST /api/public/v1/projects/{projectId}/versions"),
        new("SavePronunciation", PublicApiMappingKind.EntityOperation, "projects", "pronunciations.save", Route: "PUT /api/public/v1/projects/{projectId}/pronunciations/{term}"),
        new("SaveStyle", PublicApiMappingKind.EntityOperation, "styles", "save", Route: "POST /api/public/v1/styles"),
        new("SaveWorkflow", PublicApiMappingKind.EntityOperation, "workflows", "create", Route: "POST /api/public/v1/projects/{projectId}/workflows"),
        new("SearchMarketplaceRecipes", PublicApiMappingKind.EntityOperation, "marketplace", "recipes.list", Route: "GET /api/public/v1/marketplace/recipes"),
        new("SearchSoundEffects", PublicApiMappingKind.EntityOperation, "soundEffects", "search", Route: "GET /api/public/v1/sound-effects"),
        new("SearchVoiceLibrary", PublicApiMappingKind.EntityOperation, "voices", "library.search", Route: "GET /api/public/v1/projects/{projectId}/voices/library"),
        new("SetLook", PublicApiMappingKind.EntityOperation, "timelines", "ops.apply"),
        new("SetMediaOverlay", PublicApiMappingKind.EntityOperation, "workflows", "steps.mediaOverlay.set", Route: "POST /api/public/v1/projects/{projectId}/workflows/{workflowId}/steps/{stepOrder}/media-overlays"),
        new("SetPictureLayerMatte", PublicApiMappingKind.EntityOperation, "pictureDocuments", "layers.matte.set", Route: "PUT /api/public/v1/projects/{projectId}/picture-documents/{documentId}/layers/{layerId}/matte"),
        new("StepChange", PublicApiMappingKind.EntityOperation, "runs", "changeRequests.create", Route: "POST /api/public/v1/projects/{projectId}/runs/{runId}/change-requests"),
        new("StopExecution", PublicApiMappingKind.EntityOperation, "runs", "stop", Route: "POST /api/public/v1/projects/{projectId}/runs/{runId}/stop"),
        new("UpdateProject", PublicApiMappingKind.EntityOperation, "projects", "update", Route: "PATCH /api/public/v1/projects/{projectId}"),
        new("ValidateWorkflow", PublicApiMappingKind.EntityOperation, "workflows", "validate", Route: "POST /api/public/v1/projects/{projectId}/workflows/validate"),
        new("WritePostText", PublicApiMappingKind.EntityOperation, "projects", "postText.write", Route: "POST /api/public/v1/projects/{projectId}/post-text"),
        new("WriteProjectFile", PublicApiMappingKind.EntityOperation, "files", "write", Route: "POST /api/public/v1/projects/{projectId}/files/text"),
        new("AssignAgentSkills", PublicApiMappingKind.Excluded, ExclusionReason: "Workspace Owner or Admin only. An API key acts as a workspace Member."),
        new("CreateInferenceProvider", PublicApiMappingKind.Excluded, ExclusionReason: "Platform administrator only: it adds a platform-managed AI service connection."),
        new("DeleteInferenceProvider", PublicApiMappingKind.Excluded, ExclusionReason: "Platform administrator only: it removes a platform-managed AI service connection."),
        new("GetDecisionCalibration", PublicApiMappingKind.Excluded, ExclusionReason: "Platform administrator only: it reads an internal calibration report."),
        new("ListAgentsAdmin", PublicApiMappingKind.Excluded, ExclusionReason: "Platform administrator only. An API key acts as a workspace Member, never a platform administrator."),
        new("ListInferenceProviders", PublicApiMappingKind.Excluded, ExclusionReason: "Platform administrator only: it lists and tests the platform's own AI service connections."),
        new("ListSkills", PublicApiMappingKind.Excluded, ExclusionReason: "Workspace Owner or Admin only. An API key acts as a workspace Member."),
        new("SearchPlatformDocs", PublicApiMappingKind.Excluded, ExclusionReason: "The assistant's own documentation search. It reads no customer data and has no entity behind it; the API reference is the published form of the same knowledge."),
        new("TestInferenceProvider", PublicApiMappingKind.Excluded, ExclusionReason: "Platform administrator only: it runs a live probe against a platform-managed model."),
        new("UpdateInferenceProvider", PublicApiMappingKind.Excluded, ExclusionReason: "Platform administrator only: it changes a platform-managed AI service connection."),
        PublicApiToolMapping.ApiOnly("files", "downloadLink.get", "GET /api/public/v1/projects/{projectId}/files/{fileId}/download-link"),
        PublicApiToolMapping.ApiOnly("files", "get", "GET /api/public/v1/projects/{projectId}/files/{fileId}"),
        PublicApiToolMapping.ApiOnly("files", "replace", "PUT /api/public/v1/projects/{projectId}/files/{fileId}/content"),
        PublicApiToolMapping.ApiOnly("me", "get", "GET /api/public/v1/me"),
        PublicApiToolMapping.ApiOnly("outputs", "link.create", "POST /api/public/v1/projects/{projectId}/outputs/{stepResultId}/link"),
        PublicApiToolMapping.ApiOnly("pictureDocuments", "graphics.get", "GET /api/public/v1/projects/{projectId}/picture-documents/{documentId}/graphics/{graphicId}"),
        PublicApiToolMapping.ApiOnly("pictureDocuments", "graphics.quote", "POST /api/public/v1/projects/{projectId}/picture-documents/{documentId}/graphics/quote"),
        PublicApiToolMapping.ApiOnly("pictureDocuments", "layers.deleteMany", "POST /api/public/v1/projects/{projectId}/picture-documents/{documentId}/layers/delete"),
        PublicApiToolMapping.ApiOnly("pictureDocuments", "layers.image", "GET /api/public/v1/projects/{projectId}/picture-documents/{documentId}/layers/{layerId}/image"),
        PublicApiToolMapping.ApiOnly("pictureDocuments", "operations.quote", "POST /api/public/v1/projects/{projectId}/picture-documents/{documentId}/operations/quote"),
        PublicApiToolMapping.ApiOnly("projectFolders", "create", "POST /api/public/v1/project-folders"),
        PublicApiToolMapping.ApiOnly("projectFolders", "list", "GET /api/public/v1/project-folders"),
        PublicApiToolMapping.ApiOnly("projectTags", "create", "POST /api/public/v1/project-tags"),
        PublicApiToolMapping.ApiOnly("projectTags", "list", "GET /api/public/v1/project-tags"),
        PublicApiToolMapping.ApiOnly("projects", "avatars.extractObject.estimate", "POST /api/public/v1/projects/{projectId}/avatars/extract-object/estimate"),
        PublicApiToolMapping.ApiOnly("projects", "avatars.variants.estimate", "POST /api/public/v1/projects/{projectId}/avatars/{avatarId}/variants/estimate"),
        PublicApiToolMapping.ApiOnly("projects", "media.cleanup.estimate", "POST /api/public/v1/projects/{projectId}/media/{mediaRef}/audio-cleanup/estimate"),
        PublicApiToolMapping.ApiOnly("projects", "media.enhance.estimate", "POST /api/public/v1/projects/{projectId}/media/{mediaRef}/video-enhance/estimate"),
        PublicApiToolMapping.ApiOnly("projects", "organization.set", "PUT /api/public/v1/projects/{projectId}/organization"),
        PublicApiToolMapping.ApiOnly("projects", "postText.estimate", "POST /api/public/v1/projects/{projectId}/post-text/estimate"),
        PublicApiToolMapping.ApiOnly("projects", "subjectClips.estimate", "POST /api/public/v1/projects/{projectId}/subject-clips/estimate"),
        PublicApiToolMapping.ApiOnly("projects", "subjectClips.get", "GET /api/public/v1/projects/{projectId}/subject-clips/{executionId}"),
        PublicApiToolMapping.ApiOnly("runRequests", "cancel", "POST /api/public/v1/projects/{projectId}/run-requests/{requestId}/cancel"),
        PublicApiToolMapping.ApiOnly("runRequests", "get", "GET /api/public/v1/projects/{projectId}/run-requests/{requestId}"),
        PublicApiToolMapping.ApiOnly("runRequests", "list", "GET /api/public/v1/projects/{projectId}/run-requests"),
        PublicApiToolMapping.ApiOnly("runs", "changeRequests.estimate", "POST /api/public/v1/projects/{projectId}/runs/{runId}/change-requests/estimate"),
        PublicApiToolMapping.ApiOnly("runs", "changeRequests.list", "GET /api/public/v1/projects/{projectId}/runs/{runId}/change-requests"),
        PublicApiToolMapping.ApiOnly("runs", "resume", "POST /api/public/v1/projects/{projectId}/runs/{runId}/resume"),
        PublicApiToolMapping.ApiOnly("runs", "retry", "POST /api/public/v1/projects/{projectId}/runs/{runId}/retry"),
        PublicApiToolMapping.ApiOnly("runs", "revisions.estimate", "POST /api/public/v1/projects/{projectId}/runs/{runId}/revisions/estimate"),
        PublicApiToolMapping.ApiOnly("runs", "revisions.list", "GET /api/public/v1/projects/{projectId}/runs/{runId}/revisions"),
        PublicApiToolMapping.ApiOnly("timelines", "objectEffects.estimate", "POST /api/public/v1/projects/{projectId}/timelines/{timelineId}/object-effects/estimate"),
        PublicApiToolMapping.ApiOnly("timelines", "renders.outputLink.create", "POST /api/public/v1/projects/{projectId}/timelines/{timelineId}/renders/{executionId}/output/link"),
        PublicApiToolMapping.ApiOnly("timelines", "update", "PATCH /api/public/v1/projects/{projectId}/timelines/{timelineId}"),
        PublicApiToolMapping.ApiOnly("webhooks", "create", "POST /api/public/v1/webhooks"),
        PublicApiToolMapping.ApiOnly("webhooks", "delete", "DELETE /api/public/v1/webhooks/{id}"),
        PublicApiToolMapping.ApiOnly("webhooks", "deliveries.list", "GET /api/public/v1/webhooks/{id}/deliveries"),
        PublicApiToolMapping.ApiOnly("webhooks", "deliveries.redeliver", "POST /api/public/v1/webhooks/{id}/deliveries/{deliveryId}/redeliver"),
        PublicApiToolMapping.ApiOnly("webhooks", "get", "GET /api/public/v1/webhooks/{id}"),
        PublicApiToolMapping.ApiOnly("webhooks", "list", "GET /api/public/v1/webhooks"),
        PublicApiToolMapping.ApiOnly("webhooks", "rotateSecret", "POST /api/public/v1/webhooks/{id}/rotate-secret"),
        PublicApiToolMapping.ApiOnly("webhooks", "test", "POST /api/public/v1/webhooks/{id}/test"),
        PublicApiToolMapping.ApiOnly("webhooks", "update", "PATCH /api/public/v1/webhooks/{id}"),
        PublicApiToolMapping.ApiOnly("workflows", "validateStored", "POST /api/public/v1/projects/{projectId}/workflows/{workflowId}/validate"),
        PublicApiToolMapping.ApiOnly("oauth", "deviceCode.create", "POST /api/public/v1/oauth/device/code"),
        PublicApiToolMapping.ApiOnly("oauth", "token.create", "POST /api/public/v1/oauth/token"),
        PublicApiToolMapping.ApiOnly("oauth", "revoke", "POST /api/public/v1/oauth/revoke"),
        PublicApiToolMapping.ApiOnly("pictureDocuments", "subjects.quote", "POST /api/public/v1/projects/{projectId}/picture-documents/{documentId}/subjects/quote"),
    ];

    /// <summary>The map keyed by MCP tool name.</summary>
    public static readonly IReadOnlyDictionary<string, PublicApiToolMapping> ByTool =
        All.ToDictionary(m => m.Tool, StringComparer.Ordinal);

    /// <summary>The row for one MCP tool name, or null when the name is not a published tool.</summary>
    public static PublicApiToolMapping? For(string tool) =>
        ByTool.TryGetValue(tool, out PublicApiToolMapping? mapping) ? mapping : null;

    /// <summary>The operations whose route is not built yet, in table order.</summary>
    public static IReadOnlyList<PublicApiToolMapping> Gaps =>
        [.. All.Where(m => m.Kind == PublicApiMappingKind.EntityOperation && m.Route is null)];
}
