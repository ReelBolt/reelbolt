using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using ReelBolt.Inference.Api.Controllers.Dto;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.Auth;
using ReelBolt.Inference.Api.Services.ChangeRequests;
using ReelBolt.Inference.Api.Services.Editing;
using ReelBolt.Inference.Api.Services.Moderation;
using ReelBolt.Inference.Api.Services.Outputs;
using ReelBolt.Shared.Auth;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Moderation;
using ReelBolt.Shared.Workflows.RunTimeline;

namespace ReelBolt.Inference.Api.Controllers;

/// <summary>
/// "Open in editor" from a finished run: copies the run's run-timeline document into a new
/// <c>edit_timelines</c> row with <c>SeedStepResultId</c> set. The document is the revision the run's render
/// actually rendered when that pin is recorded, else the newest; the response names which was taken. The run
/// timeline is read through <see cref="IRunTimelineStore"/> (engine-owned table, read only here). From the copy
/// on, the document is the person's own. Gates: the flag, Edit on the project, the output hold, a run first
/// started after the project's quarantine marker, every asset under <c>projects/{projectId}/</c>, and moderation
/// of the shown text. An existing timeline is left untouched; a name already in the project gets " (2)", " (3)".
/// </summary>
[ApiController]
[Route("api/v1/projects/{projectId:guid}/edit-timelines/from-run/{executionId:guid}")]
[Authorize]
public class RunEditorCopyController : ControllerBase
{
    private const int MaxNameLength = 200;

    private readonly InferenceApiDbContext _db;
    private readonly ICurrentUser _currentUser;
    private readonly IProjectAccessService _projectAccess;
    private readonly IOptionsMonitor<OpenRunInEditorOptions> _options;
    private readonly IRunTimelineStore? _store;
    private readonly PublishModeration? _moderation;
    private readonly TimeProvider _clock;

    public RunEditorCopyController(
        InferenceApiDbContext db,
        ICurrentUser currentUser,
        IProjectAccessService projectAccess,
        IOptionsMonitor<OpenRunInEditorOptions> options,
        IRunTimelineStore? store = null,
        PublishModeration? moderation = null,
        TimeProvider? clock = null)
    {
        _db = db;
        _currentUser = currentUser;
        _projectAccess = projectAccess;
        _options = options;
        _store = store;
        _moderation = moderation;
        _clock = clock ?? TimeProvider.System;
    }

    /// <summary>Whether this run can be opened in the editor. 200, or 404 (flag off, other tenant, no timeline).</summary>
    [HttpGet]
    public async Task<ActionResult> Available(Guid projectId, Guid executionId, CancellationToken ct)
    {
        if (!_options.CurrentValue.OpenRunInEditor) return NotFound();
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.Edit, ct);
        if (access.Failure is { } denied) return denied;

        WorkflowExecution? execution = await FindExecutionAsync(projectId, executionId, ct);
        if (execution is null || _store is null) return NotFound();
        if (await RunChangeGate.IsClosedAsync(_db, projectId, execution, ct)) return NotFound();
        return await _store.GetHeadAsync(executionId, ct) is null ? NotFound() : Ok(new { available = true });
    }

    [HttpPost]
    public async Task<ActionResult<EditTimelineResponse>> Open(
        Guid projectId, Guid executionId, [FromBody] OpenRunInEditorRequest? request, CancellationToken ct)
    {
        if (!_options.CurrentValue.OpenRunInEditor) return NotFound();
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.Edit, ct);
        if (access.Failure is { } denied) return denied;

        WorkflowExecution? execution = await FindExecutionAsync(projectId, executionId, ct);
        if (execution is null || _store is null) return NotFound();

        if (await RunChangeGate.IsClosedAsync(_db, projectId, execution, ct))
        {
            return StatusCode(RunChangeGate.StatusCode, new { message = RunChangeGate.Message, code = RunChangeGate.Code });
        }

        WorkflowStepResult? seed = await _db.WorkflowStepResults
            .Where(r => r.WorkflowExecutionId == executionId && (r.TimelineStorageKey != null || r.OutputStorageKey != null))
            .OrderByDescending(r => r.ExecutedAt)
            .FirstOrDefaultAsync(ct);
        if (seed is null) return NotFound();
        if (await OutputGate.IsResultHeldAsync(_db, seed.Id, ct)) return OutputGate.Unavailable();

        int? renderedRevision = await FindRenderedRevisionAsync(executionId, ct);
        RunTimelineHead? head = renderedRevision is { } pinned
            ? await _store.GetSnapshotAsync(executionId, pinned, ct)
            : null;
        bool fromRendered = head is not null;
        if (head is null)
        {
            head = await _store.GetHeadAsync(executionId, ct);
            if (head is null || head.ProjectId != projectId) return NotFound();
        }
        else if (head.ProjectId != projectId)
        {
            return NotFound();
        }

        int sourceRevision = (int)head.Revision;
        string sourceVersion = fromRendered ? "rendered" : "latest";

        EditTimeline? parsed;
        try { parsed = JsonSerializer.Deserialize<EditTimeline>(head.DocumentJson, EditTimelineJson.Options); }
        catch (JsonException) { parsed = null; }
        if (parsed is null)
        {
            return StatusCode(StatusCodes.Status500InternalServerError, new { message = "This run could not be opened in the editor." });
        }

        string requested = string.IsNullOrWhiteSpace(request?.Name) ? "Edited video" : request!.Name!.Trim();
        if (requested.Length > MaxNameLength || requested.Any(char.IsControl))
        {
            return BadRequest(new { message = "name is not valid" });
        }
        string name = await UniqueNameAsync(projectId, requested, ct);

        Guid timelineId = Guid.NewGuid();
        EditTimeline document = parsed with { Id = timelineId, ProjectId = projectId, Name = name };

        if (!await AssetsStayInProjectAsync(projectId, document, ct))
        {
            return UnprocessableEntity(new { message = "This run cannot be opened in the editor.", code = "RUN_ASSET_OUTSIDE_PROJECT" });
        }

        if (_moderation is not null)
        {
            string shown = string.Join('\n', ShownText(document));
            if (shown.Length > 0)
            {
                PublishModerationOutcome outcome = await _moderation.EvaluateTextAsync(
                    shown,
                    new ModerationAttribution(
                        access.Project!.OrganizationId, projectId, _currentUser.UserId, null, null,
                        ModerationSurface.Publish, ModerationContentKind.Text),
                    ct);
                if (!outcome.Allowed)
                {
                    return outcome.Code == "CONTENT_BLOCKED"
                        ? StatusCode(StatusCodes.Status422UnprocessableEntity, new { message = outcome.Message, code = outcome.Code, @final = outcome.Final })
                        : StatusCode(StatusCodes.Status409Conflict, new { message = outcome.Message, code = outcome.Code, @final = outcome.Final });
                }
            }
        }

        DateTime now = _clock.GetUtcNow().UtcDateTime;
        string json = JsonSerializer.Serialize(document, EditTimelineJson.Options);
        EditTimelineEntity entity = new()
        {
            Id = timelineId,
            ProjectId = projectId,
            Name = name,
            DocumentJson = json,
            Revision = 1,
            SeedStepResultId = seed.Id,
            CreatedAt = now,
            UpdatedAt = now,
            DeletedAt = null
        };
        _db.EditTimelines.Add(entity);
        _db.EditTimelineSnapshots.Add(new EditTimelineSnapshot
        {
            Id = Guid.NewGuid(),
            TimelineId = timelineId,
            Revision = 1,
            DocumentJson = json,
            CreatedAt = now,
            Cause = EditTimelineSnapshotCause.Milestone,
            CreatedByUserId = _currentUser.UserId == Guid.Empty ? null : _currentUser.UserId
        });
        await _db.SaveChangesAsync(ct);

        return StatusCode(StatusCodes.Status201Created, new EditTimelineResponse(
            entity.Id, entity.ProjectId, entity.Name, entity.Revision, document, entity.SeedStepResultId, entity.CreatedAt, entity.UpdatedAt,
            SourceRevision: sourceRevision, SourceVersion: sourceVersion));
    }

    /// <summary>The run-timeline revision the run's render step actually rendered, when a completed live render recorded it for this run.</summary>
    private async Task<int?> FindRenderedRevisionAsync(Guid executionId, CancellationToken ct)
    {
        var rows = await (
                from r in _db.WorkflowStepResults.AsNoTracking()
                join s in _db.WorkflowSteps on r.WorkflowStepId equals s.Id
                where r.WorkflowExecutionId == executionId
                    && s.StepType == StepType.TimelineRender
                    && r.Status == StepStatus.Completed
                    && r.SupersededAt == null
                select new { r.OutputJson, r.Output, r.CompletedAt, r.ExecutedAt })
            .ToListAsync(ct);
        foreach (var row in rows.OrderByDescending(r => r.CompletedAt ?? r.ExecutedAt))
        {
            (Guid? timelineId, int? revision) = ReadRenderPin(row.OutputJson ?? row.Output);
            if (timelineId == executionId && revision is not null) return revision;
        }
        return null;
    }

    /// <summary>The <c>timelineId</c> and <c>revision</c> a render wrote to its output; nulls when the output is unreadable or does not carry them.</summary>
    private static (Guid? TimelineId, int? Revision) ReadRenderPin(string? outputJson)
    {
        if (string.IsNullOrWhiteSpace(outputJson)) return (null, null);
        try
        {
            using JsonDocument doc = JsonDocument.Parse(outputJson);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return (null, null);
            Guid? timelineId = root.TryGetProperty("timelineId", out JsonElement t)
                && t.ValueKind == JsonValueKind.String && Guid.TryParse(t.GetString(), out Guid parsed) ? parsed : null;
            int? revision = root.TryGetProperty("revision", out JsonElement r)
                && r.ValueKind == JsonValueKind.Number && r.TryGetInt32(out int value) ? value : null;
            return (timelineId, revision);
        }
        catch (JsonException)
        {
            return (null, null);
        }
    }

    /// <summary>The new timeline's name: <paramref name="baseName"/> when free, else " (2)", " (3)"… so a copy never repeats a name in the project. Trimmed and case-insensitive, as the timeline hub list compares names.</summary>
    private async Task<string> UniqueNameAsync(Guid projectId, string baseName, CancellationToken ct)
    {
        HashSet<string> taken = (await _db.EditTimelines.AsNoTracking()
            .Where(t => t.ProjectId == projectId)
            .Select(t => t.Name)
            .ToListAsync(ct)).Select(n => n.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!taken.Contains(baseName)) return baseName;
        for (int n = 2; ; n++)
        {
            string suffix = $" ({n})";
            string stem = baseName.Length + suffix.Length <= MaxNameLength ? baseName : baseName[..Math.Max(0, MaxNameLength - suffix.Length)];
            string candidate = stem + suffix;
            if (!taken.Contains(candidate)) return candidate;
        }
    }

    private Task<WorkflowExecution?> FindExecutionAsync(Guid projectId, Guid executionId, CancellationToken ct) =>
        _db.WorkflowExecutions.AsNoTracking().FirstOrDefaultAsync(e => e.Id == executionId && e.ProjectId == projectId, ct);

    /// <summary>True when every file and step result the document names lives in this project, under <c>projects/{projectId}/</c>.</summary>
    internal async Task<bool> AssetsStayInProjectAsync(Guid projectId, EditTimeline document, CancellationToken ct)
    {
        string prefix = $"projects/{projectId}/";
        List<AssetRef> refs = TimelineAssetReferences.MediaSources(document).Concat(TimelineAssetReferences.LutFiles(document)).ToList();

        List<Guid> fileIds = refs.Where(r => r.ProjectFileId is not null).Select(r => r.ProjectFileId!.Value).Distinct().ToList();
        if (fileIds.Count > 0)
        {
            List<string> keys = await _db.ProjectFiles.AsNoTracking()
                .Where(f => fileIds.Contains(f.Id) && f.ProjectId == projectId)
                .Select(f => f.StorageKey)
                .ToListAsync(ct);
            if (keys.Count != fileIds.Count || keys.Any(k => !k.StartsWith(prefix, StringComparison.Ordinal))) return false;
        }

        List<Guid> resultIds = refs.Where(r => r.StepResultId is not null).Select(r => r.StepResultId!.Value).Distinct().ToList();
        if (resultIds.Count > 0)
        {
            var results = await _db.WorkflowStepResults.AsNoTracking()
                .Where(r => resultIds.Contains(r.Id) && r.WorkflowExecution.ProjectId == projectId)
                .Select(r => new { r.OutputStorageKey })
                .ToListAsync(ct);
            if (results.Count != resultIds.Count
                || results.Any(r => r.OutputStorageKey is { } k && !k.StartsWith(prefix, StringComparison.Ordinal))) return false;
        }

        return true;
    }

    /// <summary>The text a viewer sees: the timeline's and each item's name, and every text field of titles and captions.</summary>
    internal static IEnumerable<string> ShownText(EditTimeline document)
    {
        using JsonDocument json = JsonSerializer.SerializeToDocument(document, EditTimelineJson.Options);
        List<string> found = [];
        Walk(json.RootElement, found);
        return found.Where(s => !string.IsNullOrWhiteSpace(s)).Distinct();
    }

    private static void Walk(JsonElement element, List<string> found)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (JsonProperty p in element.EnumerateObject())
                {
                    if (p.Value.ValueKind == JsonValueKind.String && (p.Name == "text" || p.Name == "name"))
                    {
                        found.Add(p.Value.GetString()!);
                    }
                    else
                    {
                        Walk(p.Value, found);
                    }
                }
                break;
            case JsonValueKind.Array:
                foreach (JsonElement e in element.EnumerateArray()) Walk(e, found);
                break;
        }
    }
}

/// <summary>Body of the open-in-editor copy; the name is optional.</summary>
public sealed record OpenRunInEditorRequest(string? Name);
