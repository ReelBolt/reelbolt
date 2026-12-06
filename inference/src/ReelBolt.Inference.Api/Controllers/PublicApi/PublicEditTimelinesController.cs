using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using ReelBolt.Inference.Api.Controllers;
using ReelBolt.Inference.Api.Controllers.Dto;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.ApiKeys;
using ReelBolt.Inference.Api.Services.Auth;
using ReelBolt.Inference.Api.Services.Billing;
using ReelBolt.Inference.Api.Services.EditTimelines;
using ReelBolt.Inference.Api.Services.Editing;
using ReelBolt.Inference.Api.Services.Moderation;
using ReelBolt.Inference.Api.Services.Outputs;
using ReelBolt.Inference.Api.Services.PublicApi;
using ReelBolt.Inference.Api.Services.Storage;
using ReelBolt.Inference.Api.Services.Workflows;
using ReelBolt.Shared.Auth;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Moderation;
using ReelBolt.Shared.Storage;
using ReelBolt.Shared.Tenancy;
using ReelBolt.Shared.Workflows;
using ValidationResult = ReelBolt.Shared.Editing.ValidationResult;

namespace ReelBolt.Inference.Api.Controllers.PublicApi;

/// <summary>
/// <c>/api/public/v1/projects/{projectId}/timelines</c>: the timeline lifecycle an <c>rbk_</c> key runs through the
/// same server methods the editor and the MCP tools use. Create/read/edit go through
/// <see cref="EditTimelineCreationService"/>, <see cref="EditTimelineValidator"/> and <see cref="EditTimelineCommit"/>;
/// render goes through the one <see cref="TimelineRenderQueue"/>. No answer carries a storage key, bucket or URL.
/// </summary>
[Route("api/public/v1/projects/{projectId:guid}/timelines")]
public sealed class PublicEditTimelinesController : PublicResourceControllerBase
{
    private readonly InferenceApiDbContext _db;
    private readonly ICurrentUser _currentUser;
    private readonly IProjectAccessService _projectAccess;
    private readonly IFileStorageService _storage;
    private readonly IWorkflowExecutionService _executions;
    private readonly IOutputLinkService _links;
    private readonly IApiKeyContext? _keyContext;
    private readonly IConfiguration _configuration;
    private readonly EditingRetentionOptions _retention;
    private readonly TimelinePreviewOptions _preview;
    private readonly IOrganizationEntitlements? _entitlements;
    private readonly INonWorkflowChargeService? _charges;
    private readonly IWorkflowCostEstimator? _costEstimator;
    private readonly PublishModeration? _publishModeration;
    private readonly ILogger<PublicEditTimelinesController> _logger;
    private readonly TimeProvider _clock;

    public PublicEditTimelinesController(
        InferenceApiDbContext db,
        ICurrentUser currentUser,
        IProjectAccessService projectAccess,
        IFileStorageService storage,
        IWorkflowExecutionService executions,
        IOutputLinkService links,
        IConfiguration configuration,
        Microsoft.Extensions.Options.IOptions<EditingRetentionOptions>? retention = null,
        Microsoft.Extensions.Options.IOptions<TimelinePreviewOptions>? previewOptions = null,
        IOrganizationEntitlements? entitlements = null,
        INonWorkflowChargeService? charges = null,
        IWorkflowCostEstimator? costEstimator = null,
        PublishModeration? publishModeration = null,
        ILogger<PublicEditTimelinesController>? logger = null,
        TimeProvider? clock = null,
        IApiKeyContext? keyContext = null)
    {
        _db = db;
        _currentUser = currentUser;
        _projectAccess = projectAccess;
        _storage = storage;
        _executions = executions;
        _links = links;
        _keyContext = keyContext;
        _configuration = configuration;
        _retention = retention?.Value ?? new EditingRetentionOptions();
        _preview = previewOptions?.Value ?? new TimelinePreviewOptions();
        _entitlements = entitlements;
        _charges = charges;
        _costEstimator = costEstimator;
        _publishModeration = publishModeration;
        _logger = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<PublicEditTimelinesController>.Instance;
        _clock = clock ?? TimeProvider.System;
    }

    [PublicOperationId("timelines.create")]
    [PublicApiExample(201, """{"id":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","projectId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","name":"Example","revision":1,"document":{"schemaVersion":1,"id":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","projectId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","name":"Example","settings":{"width":1,"height":1,"rate":{"num":1,"den":1},"sampleRate":1,"pixelAspect":{"num":1,"den":1},"aspectPolicy":"fit","startTimecodeFrames":1,"program":{"audioLayout":"example","fades":{"videoInMs":1.5,"videoOutMs":1.5,"audioInMs":1.5,"audioOutMs":1.5,"color":"example"},"grade":{"look":"example","strength":"example","shadowTone":"example","highlightTone":"example"},"voiceOverMode":"example","duckDepth":"example","duckRamp":"example","transitionFrames":1,"seamAudio":"example","loudness":"example","transition":"example"}},"tracks":[{"id":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","kind":"video","name":"Example","color":"example","height":1.5,"locked":true,"enabled":true,"mute":true,"solo":true,"busId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","items":[{"id":null,"name":null,"recordIn":null,"recordOut":null,"provenance":null,"intent":null}],"gainDb":{"value":1.5,"keys":[]},"pan":1.5,"eq":{"lowCutHz":1.5,"highCutHz":1.5,"bands":[]},"dynamics":{"compressor":{"thresholdDb":null,"ratio":null,"attackMs":null,"releaseMs":null,"makeupDb":null},"limiter":{"ceilingDb":null},"gate":{"thresholdDb":null,"ratio":null,"attackMs":null,"releaseMs":null},"deesser":{"intensity":null}},"denoise":{"kind":"example","strength":1.5},"leveler":{"kind":"example","targetDb":1.5},"duck":{"value":1.5,"keys":[]},"mutedSpans":[{"startFrame":null,"endFrame":null}]}],"markers":[{"id":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","frame":1,"name":"Example","color":"example","note":"Example text","durationFrames":1}],"inOut":{"inFrame":1,"outFrame":1},"seed":{"executionId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","version":1,"warning":"example"},"colorGroups":[{"id":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","name":"Example","clipIds":["3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23"],"grade":{"enabled":true,"nodes":[]},"lookGroupId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23"}],"sequences":[{"id":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","name":"Example","tracks":[{"id":null,"kind":null,"name":null,"color":null,"height":null,"locked":null,"enabled":null,"mute":null,"solo":null,"busId":null,"items":null,"gainDb":null,"pan":null,"eq":null,"dynamics":null,"denoise":null,"leveler":null,"duck":null,"mutedSpans":null}]}],"buses":[{"id":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","name":"Example","gainDb":{"value":1.5,"keys":[]},"pan":1.5,"eq":{"lowCutHz":1.5,"highCutHz":1.5,"bands":[]},"dynamics":{"compressor":{"thresholdDb":null,"ratio":null,"attackMs":null,"releaseMs":null,"makeupDb":null},"limiter":{"ceilingDb":null},"gate":{"thresholdDb":null,"ratio":null,"attackMs":null,"releaseMs":null},"deesser":{"intensity":null}},"denoise":{"kind":"example","strength":1.5},"leveler":{"kind":"example","targetDb":1.5},"outputBusId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23"}],"annotations":[{"id":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","kind":"example","anchor":{"offeredId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","sourceIndex":1,"sourceInFrame":1,"sourceOutFrame":1},"text":"example","byRole":"example"}]},"seedStepResultId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","createdAt":"2026-12-06T10:00:00Z","updatedAt":"2026-12-06T10:00:00Z","unplacedItems":[{"track":"example","itemId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","label":"example","reason":"example"}],"canEdit":true,"unplacedAnchors":[{"itemId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","anchorId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","reason":"example"}],"offline":[{"itemId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","name":"Example","reason":"example","message":"Example text"}],"matched":[{"name":"Example","fileId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","how":"example","stepResultId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23"}],"ambiguous":[{"name":"Example","candidates":[{"fileId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","name":"Example","durationSec":1.5,"sizeBytes":1}]}],"sourceRevision":1,"sourceVersion":"example","seedWarning":"example"}""", Request = """{"name":"Example","stepResultId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","settings":{"width":1,"height":1,"rate":{"num":1,"den":1},"sampleRate":1,"pixelAspect":{"num":1,"den":1},"aspectPolicy":"fit","startTimecodeFrames":1,"program":{"audioLayout":"example","fades":{"videoInMs":1.5,"videoOutMs":1.5,"audioInMs":1.5,"audioOutMs":1.5,"color":"example"},"grade":{"look":"example","strength":"example","shadowTone":"example","highlightTone":"example"},"voiceOverMode":"example","duckDepth":"example","duckRamp":"example","transitionFrames":1,"seamAudio":"example","loudness":"example","transition":"example"}}}""")]
    [RequireScope(ApiScopes.TimelinesWrite)]
    [Idempotent]
    [HttpPost]
    [ProducesResponseType(typeof(EditTimelineResponse), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> Create(
        Guid projectId, [FromBody] PublicCreateTimelineRequest? request, CancellationToken ct)
    {
        EditTimelineCreateResult result = await EditTimelineCreationService.CreateAsync(
            _db, _storage, _logger, _projectAccess, projectId, request?.Name, request?.Settings, request?.StepResultId,
            _currentUser.UserId == Guid.Empty ? null : _currentUser.UserId, _clock, ct);

        return result.Status switch
        {
            EditTimelineCreateStatus.Created => StatusCode(StatusCodes.Status201Created,
                ToResponse(result.Entity!, result.Document!) with
                {
                    UnplacedItems = (result.Unplaced ?? [])
                        .Select(u => new UnplacedTimelineItemResponse(u.Track, u.ItemId, u.Label, u.Reason)).ToList(),
                    SeedWarning = result.SeedWarning
                }),
            EditTimelineCreateStatus.AccessDenied => PublicRefusal(result.Access!.Failure!),
            EditTimelineCreateStatus.InvalidName => InvalidRequest(result.Message!),
            EditTimelineCreateStatus.InvalidSettings => InvalidRequest("The chosen format is not supported: " + result.Message),
            EditTimelineCreateStatus.NotFound => NotFoundError("The step result was not found."),
            EditTimelineCreateStatus.OutputUnavailable => PublicRefusal(OutputGate.Unavailable()),
            EditTimelineCreateStatus.MissingManifest => InvalidRequest(result.Message!),
            EditTimelineCreateStatus.StoredVersionNotFound => NotFoundError(result.Message!),
            EditTimelineCreateStatus.ManifestUnreadable => PublicError(
                StatusCodes.Status424FailedDependency, "manifest_unreadable", result.Message!),
            EditTimelineCreateStatus.CensoredSeed => PublicError(
                StatusCodes.Status409Conflict, result.Code ?? "censored_seed", result.Message!),
            EditTimelineCreateStatus.SeedInvalid => PublicError(
                StatusCodes.Status500InternalServerError, "seed_invalid", result.Message!,
                new { violations = result.Violations }),
            _ => PublicError(StatusCodes.Status500InternalServerError, PublicApiErrorCodes.Internal,
                PublicApiErrorCodes.MessageForStatus(StatusCodes.Status500InternalServerError))
        };
    }

    [PublicOperationId("timelines.get")]
    [PublicApiExample(200, """{"id":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","projectId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","name":"Example","revision":1,"document":{"schemaVersion":1,"id":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","projectId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","name":"Example","settings":{"width":1,"height":1,"rate":{"num":1,"den":1},"sampleRate":1,"pixelAspect":{"num":1,"den":1},"aspectPolicy":"fit","startTimecodeFrames":1,"program":{"audioLayout":"example","fades":{"videoInMs":1.5,"videoOutMs":1.5,"audioInMs":1.5,"audioOutMs":1.5,"color":"example"},"grade":{"look":"example","strength":"example","shadowTone":"example","highlightTone":"example"},"voiceOverMode":"example","duckDepth":"example","duckRamp":"example","transitionFrames":1,"seamAudio":"example","loudness":"example","transition":"example"}},"tracks":[{"id":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","kind":"video","name":"Example","color":"example","height":1.5,"locked":true,"enabled":true,"mute":true,"solo":true,"busId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","items":[{"id":null,"name":null,"recordIn":null,"recordOut":null,"provenance":null,"intent":null}],"gainDb":{"value":1.5,"keys":[]},"pan":1.5,"eq":{"lowCutHz":1.5,"highCutHz":1.5,"bands":[]},"dynamics":{"compressor":{"thresholdDb":null,"ratio":null,"attackMs":null,"releaseMs":null,"makeupDb":null},"limiter":{"ceilingDb":null},"gate":{"thresholdDb":null,"ratio":null,"attackMs":null,"releaseMs":null},"deesser":{"intensity":null}},"denoise":{"kind":"example","strength":1.5},"leveler":{"kind":"example","targetDb":1.5},"duck":{"value":1.5,"keys":[]},"mutedSpans":[{"startFrame":null,"endFrame":null}]}],"markers":[{"id":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","frame":1,"name":"Example","color":"example","note":"Example text","durationFrames":1}],"inOut":{"inFrame":1,"outFrame":1},"seed":{"executionId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","version":1,"warning":"example"},"colorGroups":[{"id":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","name":"Example","clipIds":["3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23"],"grade":{"enabled":true,"nodes":[]},"lookGroupId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23"}],"sequences":[{"id":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","name":"Example","tracks":[{"id":null,"kind":null,"name":null,"color":null,"height":null,"locked":null,"enabled":null,"mute":null,"solo":null,"busId":null,"items":null,"gainDb":null,"pan":null,"eq":null,"dynamics":null,"denoise":null,"leveler":null,"duck":null,"mutedSpans":null}]}],"buses":[{"id":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","name":"Example","gainDb":{"value":1.5,"keys":[]},"pan":1.5,"eq":{"lowCutHz":1.5,"highCutHz":1.5,"bands":[]},"dynamics":{"compressor":{"thresholdDb":null,"ratio":null,"attackMs":null,"releaseMs":null,"makeupDb":null},"limiter":{"ceilingDb":null},"gate":{"thresholdDb":null,"ratio":null,"attackMs":null,"releaseMs":null},"deesser":{"intensity":null}},"denoise":{"kind":"example","strength":1.5},"leveler":{"kind":"example","targetDb":1.5},"outputBusId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23"}],"annotations":[{"id":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","kind":"example","anchor":{"offeredId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","sourceIndex":1,"sourceInFrame":1,"sourceOutFrame":1},"text":"example","byRole":"example"}]},"seedStepResultId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","createdAt":"2026-12-06T10:00:00Z","updatedAt":"2026-12-06T10:00:00Z","unplacedItems":[{"track":"example","itemId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","label":"example","reason":"example"}],"canEdit":true,"unplacedAnchors":[{"itemId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","anchorId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","reason":"example"}],"offline":[{"itemId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","name":"Example","reason":"example","message":"Example text"}],"matched":[{"name":"Example","fileId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","how":"example","stepResultId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23"}],"ambiguous":[{"name":"Example","candidates":[{"fileId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","name":"Example","durationSec":1.5,"sizeBytes":1}]}],"sourceRevision":1,"sourceVersion":"example","seedWarning":"example"}""")]
    [RequireScope(ApiScopes.TimelinesRead)]
    [HttpGet("{timelineId:guid}")]
    [ProducesResponseType(typeof(EditTimelineResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> Get(Guid projectId, Guid timelineId, CancellationToken ct)
    {
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.View, ct);
        if (access.Failure is { } denied) return PublicRefusal(denied);

        EditTimelineEntity? timeline = await FindTimelineAsync(projectId, timelineId, ct);
        if (timeline is null) return NotFoundError("The timeline was not found.");
        if (!TryDeserialize(timeline, out EditTimeline document))
            return PublicError(StatusCodes.Status500InternalServerError, PublicApiErrorCodes.Internal,
                $"Timeline {timelineId} stores a document that cannot be parsed.");

        bool canEdit = (await _projectAccess.GetAsync(projectId, ProjectPermission.Edit, ct)).Failure is null;
        return Ok(ToResponse(timeline, document) with
        {
            CanEdit = canEdit,
            UnplacedAnchors = await UnplacedAnchorResponsesAsync(projectId, document, ct)
        });
    }

    [PublicOperationId("timelines.update")]
    [PublicApiExample(200, """{"id":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","projectId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","name":"Example","revision":1,"document":{"schemaVersion":1,"id":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","projectId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","name":"Example","settings":{"width":1,"height":1,"rate":{"num":1,"den":1},"sampleRate":1,"pixelAspect":{"num":1,"den":1},"aspectPolicy":"fit","startTimecodeFrames":1,"program":{"audioLayout":"example","fades":{"videoInMs":1.5,"videoOutMs":1.5,"audioInMs":1.5,"audioOutMs":1.5,"color":"example"},"grade":{"look":"example","strength":"example","shadowTone":"example","highlightTone":"example"},"voiceOverMode":"example","duckDepth":"example","duckRamp":"example","transitionFrames":1,"seamAudio":"example","loudness":"example","transition":"example"}},"tracks":[{"id":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","kind":"video","name":"Example","color":"example","height":1.5,"locked":true,"enabled":true,"mute":true,"solo":true,"busId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","items":[{"id":null,"name":null,"recordIn":null,"recordOut":null,"provenance":null,"intent":null}],"gainDb":{"value":1.5,"keys":[]},"pan":1.5,"eq":{"lowCutHz":1.5,"highCutHz":1.5,"bands":[]},"dynamics":{"compressor":{"thresholdDb":null,"ratio":null,"attackMs":null,"releaseMs":null,"makeupDb":null},"limiter":{"ceilingDb":null},"gate":{"thresholdDb":null,"ratio":null,"attackMs":null,"releaseMs":null},"deesser":{"intensity":null}},"denoise":{"kind":"example","strength":1.5},"leveler":{"kind":"example","targetDb":1.5},"duck":{"value":1.5,"keys":[]},"mutedSpans":[{"startFrame":null,"endFrame":null}]}],"markers":[{"id":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","frame":1,"name":"Example","color":"example","note":"Example text","durationFrames":1}],"inOut":{"inFrame":1,"outFrame":1},"seed":{"executionId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","version":1,"warning":"example"},"colorGroups":[{"id":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","name":"Example","clipIds":["3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23"],"grade":{"enabled":true,"nodes":[]},"lookGroupId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23"}],"sequences":[{"id":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","name":"Example","tracks":[{"id":null,"kind":null,"name":null,"color":null,"height":null,"locked":null,"enabled":null,"mute":null,"solo":null,"busId":null,"items":null,"gainDb":null,"pan":null,"eq":null,"dynamics":null,"denoise":null,"leveler":null,"duck":null,"mutedSpans":null}]}],"buses":[{"id":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","name":"Example","gainDb":{"value":1.5,"keys":[]},"pan":1.5,"eq":{"lowCutHz":1.5,"highCutHz":1.5,"bands":[]},"dynamics":{"compressor":{"thresholdDb":null,"ratio":null,"attackMs":null,"releaseMs":null,"makeupDb":null},"limiter":{"ceilingDb":null},"gate":{"thresholdDb":null,"ratio":null,"attackMs":null,"releaseMs":null},"deesser":{"intensity":null}},"denoise":{"kind":"example","strength":1.5},"leveler":{"kind":"example","targetDb":1.5},"outputBusId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23"}],"annotations":[{"id":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","kind":"example","anchor":{"offeredId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","sourceIndex":1,"sourceInFrame":1,"sourceOutFrame":1},"text":"example","byRole":"example"}]},"seedStepResultId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","createdAt":"2026-12-06T10:00:00Z","updatedAt":"2026-12-06T10:00:00Z","unplacedItems":[{"track":"example","itemId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","label":"example","reason":"example"}],"canEdit":true,"unplacedAnchors":[{"itemId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","anchorId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","reason":"example"}],"offline":[{"itemId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","name":"Example","reason":"example","message":"Example text"}],"matched":[{"name":"Example","fileId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","how":"example","stepResultId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23"}],"ambiguous":[{"name":"Example","candidates":[{"fileId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","name":"Example","durationSec":1.5,"sizeBytes":1}]}],"sourceRevision":1,"sourceVersion":"example","seedWarning":"example"}""", Request = """{"baseRevision":1,"ops":{},"document":{"schemaVersion":1,"id":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","projectId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","name":"Example","settings":{"width":1,"height":1,"rate":{"num":1,"den":1},"sampleRate":1,"pixelAspect":{"num":1,"den":1},"aspectPolicy":"fit","startTimecodeFrames":1,"program":{"audioLayout":"example","fades":{"videoInMs":1.5,"videoOutMs":1.5,"audioInMs":1.5,"audioOutMs":1.5,"color":"example"},"grade":{"look":"example","strength":"example","shadowTone":"example","highlightTone":"example"},"voiceOverMode":"example","duckDepth":"example","duckRamp":"example","transitionFrames":1,"seamAudio":"example","loudness":"example","transition":"example"}},"tracks":[{"id":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","kind":"video","name":"Example","color":"example","height":1.5,"locked":true,"enabled":true,"mute":true,"solo":true,"busId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","items":[{"id":null,"name":null,"recordIn":null,"recordOut":null,"provenance":null,"intent":null}],"gainDb":{"value":1.5,"keys":[]},"pan":1.5,"eq":{"lowCutHz":1.5,"highCutHz":1.5,"bands":[]},"dynamics":{"compressor":{"thresholdDb":null,"ratio":null,"attackMs":null,"releaseMs":null,"makeupDb":null},"limiter":{"ceilingDb":null},"gate":{"thresholdDb":null,"ratio":null,"attackMs":null,"releaseMs":null},"deesser":{"intensity":null}},"denoise":{"kind":"example","strength":1.5},"leveler":{"kind":"example","targetDb":1.5},"duck":{"value":1.5,"keys":[]},"mutedSpans":[{"startFrame":null,"endFrame":null}]}],"markers":[{"id":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","frame":1,"name":"Example","color":"example","note":"Example text","durationFrames":1}],"inOut":{"inFrame":1,"outFrame":1},"seed":{"executionId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","version":1,"warning":"example"},"colorGroups":[{"id":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","name":"Example","clipIds":["3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23"],"grade":{"enabled":true,"nodes":[]},"lookGroupId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23"}],"sequences":[{"id":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","name":"Example","tracks":[{"id":null,"kind":null,"name":null,"color":null,"height":null,"locked":null,"enabled":null,"mute":null,"solo":null,"busId":null,"items":null,"gainDb":null,"pan":null,"eq":null,"dynamics":null,"denoise":null,"leveler":null,"duck":null,"mutedSpans":null}]}],"buses":[{"id":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","name":"Example","gainDb":{"value":1.5,"keys":[]},"pan":1.5,"eq":{"lowCutHz":1.5,"highCutHz":1.5,"bands":[]},"dynamics":{"compressor":{"thresholdDb":null,"ratio":null,"attackMs":null,"releaseMs":null,"makeupDb":null},"limiter":{"ceilingDb":null},"gate":{"thresholdDb":null,"ratio":null,"attackMs":null,"releaseMs":null},"deesser":{"intensity":null}},"denoise":{"kind":"example","strength":1.5},"leveler":{"kind":"example","targetDb":1.5},"outputBusId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23"}],"annotations":[{"id":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","kind":"example","anchor":{"offeredId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","sourceIndex":1,"sourceInFrame":1,"sourceOutFrame":1},"text":"example","byRole":"example"}]},"changeSetId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","changeSetSeen":1}""")]
    [RequireScope(ApiScopes.TimelinesWrite)]
    [HttpPatch("{timelineId:guid}")]
    [RequestSizeLimit(EditTimelinesController.MaxRequestBodyBytes)]
    [ProducesResponseType(typeof(EditTimelineResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult> Patch(
        Guid projectId, Guid timelineId, [FromBody] PatchEditTimelineRequest? request, CancellationToken ct)
    {
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.Edit, ct);
        if (access.Failure is { } denied) return PublicRefusal(denied);

        EditTimelineEntity? timeline = await FindTimelineAsync(projectId, timelineId, ct);
        if (timeline is null) return NotFoundError("The timeline was not found.");

        if (request is null) return InvalidRequest("The request body is required.");
        if (request.ChangeSetId is not null)
            return InvalidRequest("changeSetId is not available on the public API; send the full document and its ops.");

        string? documentJson = request.Document is null
            ? null
            : JsonSerializer.Serialize(request.Document, EditTimelineJson.Options);
        string opsJson = SerializeOps(request.Ops);

        if (documentJson is not null
            && Encoding.UTF8.GetByteCount(documentJson) > EditTimelinesController.MaxDocumentBytes)
        {
            return PublicError(StatusCodes.Status413PayloadTooLarge, PublicApiErrorCodes.ForStatus(413),
                $"The serialized document exceeds the {EditTimelinesController.MaxDocumentBytes}-byte limit.",
                new { maxDocumentBytes = EditTimelinesController.MaxDocumentBytes });
        }

        if (Encoding.UTF8.GetByteCount(opsJson) > EditTimelinesController.MaxOpsBytes)
        {
            return PublicError(StatusCodes.Status413PayloadTooLarge, PublicApiErrorCodes.ForStatus(413),
                $"The serialized ops exceed the {EditTimelinesController.MaxOpsBytes}-byte limit.",
                new { maxOpsBytes = EditTimelinesController.MaxOpsBytes });
        }

        if (request.BaseRevision < 1)
            return InvalidDocument([new EditTimelineViolation("baseRevision",
                "baseRevision is required: the revision this edit was made from (1 or more)")]);

        if (timeline.Revision != request.BaseRevision)
        {
            return PublicError(StatusCodes.Status409Conflict, "conflict",
                $"This timeline is at revision {timeline.Revision}; rebase onto it and retry.",
                new { currentRevision = timeline.Revision });
        }

        if (request.Document is not { } document)
            return InvalidDocument([new EditTimelineViolation("document", "document must not be null")]);

        document = EditTimelinesController.PreserveSeedWarning(timeline, document);
        TimelineAudioCompanion.Result companions = await TimelineAnchorAttachment.ReconcileWithAudioAsync(
            _db, projectId, document, TimelineAudioCompanion.PlacedClipIds(request.Ops),
            ReelBolt.Shared.Editing.TimelineEditOrigin.Agent, ct);
        document = companions.Document;
        if (companions.Ops.Count > 0) opsJson = EditTimelinesController.AppendOps(opsJson, companions.Ops);
        documentJson = JsonSerializer.Serialize(document, EditTimelineJson.Options);

        if (Encoding.UTF8.GetByteCount(documentJson) > EditTimelinesController.MaxDocumentBytes)
        {
            return PublicError(StatusCodes.Status413PayloadTooLarge, PublicApiErrorCodes.ForStatus(413),
                $"The serialized document exceeds the {EditTimelinesController.MaxDocumentBytes}-byte limit after the server's reconciliation.",
                new { maxDocumentBytes = EditTimelinesController.MaxDocumentBytes });
        }

        if (Encoding.UTF8.GetByteCount(opsJson) > EditTimelinesController.MaxOpsBytes)
        {
            return PublicError(StatusCodes.Status413PayloadTooLarge, PublicApiErrorCodes.ForStatus(413),
                $"The serialized ops exceed the {EditTimelinesController.MaxOpsBytes}-byte limit after the server's reconciliation.",
                new { maxOpsBytes = EditTimelinesController.MaxOpsBytes });
        }

        EditTimelineValidationContext context = await new EditTimelineValidationContextBuilder(_db, _storage, _logger)
            .BuildAsync(projectId, document, ct);
        ValidationResult validation = EditTimelineValidator.Validate(document, context);

        List<EditTimelineViolation> violations = [];
        if (document.Id != timeline.Id)
            violations.Add(new EditTimelineViolation("id", $"id must be this timeline's id {timeline.Id}, found {document.Id}"));
        if (document.ProjectId != projectId)
            violations.Add(new EditTimelineViolation("projectId",
                $"projectId must be this timeline's project {projectId}, found {document.ProjectId}"));
        violations.AddRange(validation.Violations.Select(v => new EditTimelineViolation(v.Path, v.Message)));
        if (violations.Count > 0) return InvalidDocument(violations);

        EditCommitResult commit = await EditTimelineCommit.CommitAsync(
            _db, timeline, request.BaseRevision, documentJson!, opsJson, HasRestoreMarker(request.Ops),
            _clock.GetUtcNow().UtcDateTime, _currentUser.UserId == Guid.Empty ? null : _currentUser.UserId,
            _retention.AutoCheckpointWindow, ct);

        if (commit.Status == EditCommitStatus.Gone) return NotFoundError("The timeline was not found.");
        if (commit.Status == EditCommitStatus.Conflict)
        {
            return PublicError(StatusCodes.Status409Conflict, "conflict",
                $"This timeline is at revision {commit.Revision}; rebase onto it and retry.",
                new { currentRevision = commit.Revision });
        }

        return Ok(ToResponse(timeline, document) with
        {
            UnplacedAnchors = await UnplacedAnchorResponsesAsync(projectId, document, ct)
        });
    }

    [PublicOperationId("timelines.render")]
    [PublicApiExample(202, """{"executionId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","workflowId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","timelineId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","revision":1,"preset":"example","outputFileName":"example"}""", Request = """{"revision":1,"range":{"inFrame":1,"outFrame":1},"preset":"Hd1080p16x9","encode":{"width":1,"height":1,"codec":"H264","crf":1,"speed":"Fast","audioBitrateKbps":1,"rateControl":"Quality","videoBitrateKbps":1,"audioCodec":"Aac","stage":"Final"},"outputFileName":"example","registerProjectFile":true,"loudness":{"targetLufs":1.5,"truePeakDbtp":1.5,"loudnessRange":1.5},"captions":"None","preview":{"atFrame":1,"seconds":1.5}}""")]
    [RequireScope(ApiScopes.TimelinesWrite)]
    [Idempotent]
    [HttpPost("{timelineId:guid}/render")]
    [ProducesResponseType(typeof(RenderEditTimelineResponse), StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status402PaymentRequired)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult> Render(
        Guid projectId, Guid timelineId, [FromBody] RenderEditTimelineRequest? request, CancellationToken ct)
    {
        if (request?.OutputFileName is { } name && IsReservedRenderFileName(name))
            return InvalidRequest("That file name is reserved for loudness, audition and preview jobs; please choose another.");

        if (request?.Preset == TimelineRenderPreset.Preview || request?.Preview is not null)
            return InvalidRequest("Previews are not available on the public API; start a delivery render instead.");

        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.Edit, ct);
        if (access.Failure is { } denied) return PublicRefusal(denied);

        EditTimelineEntity? timeline = await FindTimelineAsync(projectId, timelineId, ct);
        if (timeline is null) return NotFoundError("The timeline was not found.");

        TimelineRenderQueue.StartResult result = await TimelineRenderQueue.QueueAsync(
            _db, _executions, _entitlements, _charges, _costEstimator, _clock, _logger, _retention, _preview.Limit,
            projectId, timeline, access.Project!, _currentUser.UserId, ExecutionInitiator.Api, request, null, ct,
            new ExecutionOrigin(_keyContext?.KeyId));

        if (result.Status == StatusCodes.Status202Accepted)
        {
            PublicIdempotency.MarkCommitted(HttpContext);
            return StatusCode(result.Status, result.Body);
        }

        return PublicRefusal(new ObjectResult(result.Body) { StatusCode = result.Status });
    }

    [PublicOperationId("timelines.renders.get")]
    [PublicApiExample(200, """{"executionId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","workflowId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","timelineId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","status":"ok","revision":1,"preset":"example","outputFileName":"example","errorMessage":"Example text","stepResultId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","hasOutput":true,"outputFileId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","sizeBytes":1,"durationSec":1.5,"startedAt":"2026-12-06T10:00:00Z","completedAt":"2026-12-06T10:00:00Z"}""")]
    [RequireScope(ApiScopes.TimelinesRead)]
    [HttpGet("{timelineId:guid}/renders/{executionId:guid}")]
    [ProducesResponseType(typeof(PublicTimelineRenderView), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> GetRender(Guid projectId, Guid timelineId, Guid executionId, CancellationToken ct)
    {
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.View, ct);
        if (access.Failure is { } denied) return PublicRefusal(denied);

        if (await FindTimelineAsync(projectId, timelineId, ct) is null) return NotFoundError("The timeline was not found.");

        EditTimelineRenderResponse? job = await FindRenderAsync(projectId, timelineId, executionId, ct);
        if (job is null) return NotFoundError("The render was not found.");
        return Ok(ToView(job));
    }

    [PublicOperationId("timelines.renders.outputLink.create")]
    [PublicApiExample(200, """{"url":"https://example.com/file","expiresAt":"2026-12-06T10:00:00Z"}""")]
    [RequireScope(ApiScopes.TimelinesRead)]
    [HttpPost("{timelineId:guid}/renders/{executionId:guid}/output/link")]
    [ProducesResponseType(typeof(PublicOutputLinkView), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(PublicApiErrorEnvelope), StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult> GetRenderOutputLink(
        Guid projectId, Guid timelineId, Guid executionId, CancellationToken ct)
    {
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.View, ct);
        if (access.Failure is { } denied) return PublicRefusal(denied);
        Project project = access.Project!;

        if (await FindTimelineAsync(projectId, timelineId, ct) is null) return NotFoundError("The timeline was not found.");

        EditTimelineRenderResponse? job = await FindRenderAsync(projectId, timelineId, executionId, ct);
        if (job?.StepResultId is not { } stepResultId || !job.HasOutput)
            return NotFoundError("This render has no output.");

        WorkflowStepResult? stepResult = await _db.WorkflowStepResults.AsNoTracking()
            .Include(r => r.WorkflowExecution)
            .FirstOrDefaultAsync(r => r.Id == stepResultId && r.WorkflowExecution.ProjectId == projectId, ct);
        if (stepResult?.OutputStorageKey is null) return NotFoundError("This render has no output.");

        if (await OutputGate.IsResultHeldAsync(_db, stepResult.Id, ct)) return PublicRefusal(OutputGate.Unavailable());
        if (!ProjectOutputKeys.IsAddressableOutput(projectId, stepResult.OutputStorageKey))
        {
            return PublicError(StatusCodes.Status403Forbidden, PublicApiErrorCodes.Forbidden,
                PublicApiErrorCodes.MessageForStatus(StatusCodes.Status403Forbidden));
        }

        if (_publishModeration is not null)
        {
            string fileName = Path.GetFileName(stepResult.OutputStorageKey);
            PublishModerationOutcome outcome = await _publishModeration.EvaluateObjectAsync(
                projectId, stepResult.OutputStorageKey, MimeOf(fileName),
                new ModerationAttribution(
                    project.OrganizationId, projectId, _currentUser.UserId, stepResult.WorkflowExecutionId,
                    stepResult.Id, ModerationSurface.Publish, ModerationContentKind.Text),
                ct);
            if (!outcome.Allowed)
            {
                string code = outcome.Code ?? "CONTENT_MODERATION_UNAVAILABLE";
                if (code == PublishModerationOutcome.PendingCode)
                {
                    string retryAfter = OutputModerationTiming.PendingRetryAfterHeader(_configuration);
                    Response.Headers.RetryAfter = retryAfter;
                    return PublicError(StatusCodes.Status202Accepted, code, outcome.Message,
                        new Dictionary<string, object?>
                        {
                            ["retryAfter"] = int.Parse(retryAfter, CultureInfo.InvariantCulture),
                            ["final"] = outcome.Final
                        });
                }

                return PublicError(
                    code == "CONTENT_BLOCKED" ? StatusCodes.Status422UnprocessableEntity : StatusCodes.Status409Conflict,
                    code, outcome.Message, new Dictionary<string, object?> { ["final"] = outcome.Final });
            }
        }

        OutputLink link = _links.Create(
            new OutputLinkTarget(projectId, OutputLinkKind.StepResult, stepResult.Id, null), _currentUser.UserId, null);
        return Ok(new PublicOutputLinkView(link.Url, link.ExpiresAt));
    }

    private Task<EditTimelineEntity?> FindTimelineAsync(Guid projectId, Guid timelineId, CancellationToken ct) =>
        _db.EditTimelines.FirstOrDefaultAsync(t => t.Id == timelineId && t.ProjectId == projectId, ct);

    private async Task<EditTimelineRenderResponse?> FindRenderAsync(
        Guid projectId, Guid timelineId, Guid executionId, CancellationToken ct)
    {
        List<EditTimelineRenderResponse> jobs = await EditTimelinesController.LoadRendersAsync(
            _db, projectId, timelineId, c => c.AudioJobKind is null, ct);
        return jobs.FirstOrDefault(j => j.ExecutionId == executionId);
    }

    private static PublicTimelineRenderView ToView(EditTimelineRenderResponse r) => new(
        r.ExecutionId, r.WorkflowId, r.TimelineId, r.Status, r.Revision, r.Preset, r.OutputFileName, r.ErrorMessage,
        r.StepResultId, r.HasOutput, r.OutputFileId, r.SizeBytes, r.DurationSec, r.StartedAt, r.CompletedAt);

    private ObjectResult InvalidDocument(IReadOnlyList<EditTimelineViolation> violations) =>
        PublicError(StatusCodes.Status400BadRequest, "invalid_document",
            "The timeline document is not valid.", new { violations });

    private async Task<IReadOnlyList<UnplacedAnchorResponse>> UnplacedAnchorResponsesAsync(
        Guid projectId, EditTimeline document, CancellationToken ct) =>
        [.. (await TimelineAnchorAttachment.UnplacedAsync(_db, projectId, document, ct))
            .Select(u => new UnplacedAnchorResponse(u.ItemId, u.AnchorId, u.Reason))];

    private static EditTimelineResponse ToResponse(EditTimelineEntity timeline, EditTimeline document) => new(
        timeline.Id, timeline.ProjectId, timeline.Name, timeline.Revision, document, timeline.SeedStepResultId,
        Utc(timeline.CreatedAt), Utc(timeline.UpdatedAt));

    private static bool TryDeserialize(EditTimelineEntity timeline, out EditTimeline document)
    {
        document = null!;
        try
        {
            EditTimeline? parsed = JsonSerializer.Deserialize<EditTimeline>(timeline.DocumentJson, EditTimelineJson.Options);
            if (parsed is null) return false;
            document = parsed;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string SerializeOps(JsonElement? ops) =>
        ops is { } element && element.ValueKind is not JsonValueKind.Undefined and not JsonValueKind.Null
            ? element.GetRawText()
            : "[]";

    private static bool HasRestoreMarker(JsonElement? ops)
    {
        if (ops is not { ValueKind: JsonValueKind.Array } array) return false;
        foreach (JsonElement op in array.EnumerateArray())
        {
            if (op.ValueKind == JsonValueKind.Object
                && op.TryGetProperty("type", out JsonElement type)
                && type.ValueKind == JsonValueKind.String
                && type.GetString() == "restore")
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsReservedRenderFileName(string name) =>
        name.StartsWith(EditTimelinesController.LoudnessJobPrefix, StringComparison.Ordinal)
        || name.StartsWith(EditTimelinesController.AuditionJobPrefix, StringComparison.Ordinal)
        || name.StartsWith(EditTimelinesController.PreviewJobPrefix, StringComparison.Ordinal);

    private static string MimeOf(string fileName) => Path.GetExtension(fileName).ToLowerInvariant() switch
    {
        ".mp4" => "video/mp4",
        ".webm" => "video/webm",
        ".gif" => "image/gif",
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".webp" => "image/webp",
        _ => "application/octet-stream"
    };
}

/// <summary>Body of <c>POST …/timelines</c>: a name, and optionally the run step result whose timeline manifest seeds it.</summary>
public sealed record PublicCreateTimelineRequest(
    string? Name, Guid? StepResultId, EditTimelineSettings? Settings = null);

/// <summary>The poll answer of one render: its state and the ids an output is fetched by. Never a storage key.</summary>
public sealed record PublicTimelineRenderView(
    Guid ExecutionId,
    Guid WorkflowId,
    Guid TimelineId,
    string Status,
    int? Revision,
    string Preset,
    string OutputFileName,
    string? ErrorMessage,
    Guid? StepResultId,
    bool HasOutput,
    Guid? OutputFileId,
    long? SizeBytes,
    double? DurationSec,
    DateTime? StartedAt,
    DateTime? CompletedAt);
