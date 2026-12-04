using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.Analysis;
using ReelBolt.Inference.Api.Services.Auth;
using ReelBolt.Inference.Api.Services.Editing;
using ReelBolt.Inference.Api.Services.Outputs;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;

namespace ReelBolt.Inference.Api.Controllers;

/// <summary>
/// The published snapping catalogue: every point a thing can attach to, on a timeline (mapped through the cut) or on
/// one media file (source only). One controller for both routes, no storage key in any answer, and a kind nobody
/// analysed is reported as not analysed with the call that would produce it rather than as an empty list.
/// </summary>
[ApiController]
[Authorize]
[Route("api/v1/projects/{projectId:guid}")]
public class EditTimelineAnchorsController : ControllerBase
{
    private readonly InferenceApiDbContext _db;
    private readonly IProjectAccessService _projectAccess;

    public EditTimelineAnchorsController(InferenceApiDbContext db, IProjectAccessService projectAccess)
    {
        _db = db;
        _projectAccess = projectAccess;
    }

    /// <summary>Every anchor of one timeline, each with its placement through the enabled clips and its unplaced state.</summary>
    [HttpGet("edit-timelines/{id:guid}/anchors")]
    public async Task<IActionResult> Timeline(
        Guid projectId,
        Guid id,
        [FromQuery(Name = "kind")] string[]? kind,
        [FromQuery] double? fromSec,
        [FromQuery] double? toSec,
        [FromQuery] string? clock,
        [FromQuery] double? minConfidence,
        [FromQuery] string? q,
        [FromQuery] string? cursor,
        [FromQuery] int? limit,
        CancellationToken ct)
    {
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.View, ct);
        if (access.Failure is { } denied) return denied;

        if (!TryReadQuery(kind, fromSec, toSec, clock, minConfidence, q, cursor, limit,
                TimelineAnchorQuery.OutputClock, out TimelineAnchorQuery query, out IActionResult? bad))
            return bad!;

        EditTimelineEntity? timeline = await _db.EditTimelines.AsNoTracking()
            .FirstOrDefaultAsync(t => t.Id == id && t.ProjectId == projectId, ct);
        if (timeline is null) return NotFound();

        EditTimeline? document;
        try
        {
            document = JsonSerializer.Deserialize<EditTimeline>(timeline.DocumentJson, EditTimelineJson.Options);
        }
        catch (JsonException)
        {
            document = null;
        }

        if (document is null)
            return StatusCode(StatusCodes.Status500InternalServerError, new { message = $"timeline {id} stores a document that cannot be parsed" });

        return Ok(await TimelineAnchorCatalogue.ForTimelineAsync(_db, projectId, document, query, ct));
    }

    /// <summary>
    /// The phrase ends of one media file: the speech units the cut planner derives, as opaque ids and end seconds, with
    /// the transcript's honesty state. Free and read-only; no storage key and no word text.
    /// </summary>
    [HttpGet("edit-timelines/units")]
    public async Task<IActionResult> Units(
        Guid projectId,
        [FromQuery] string? mediaRef,
        CancellationToken ct)
    {
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.View, ct);
        if (access.Failure is { } denied) return denied;

        if (string.IsNullOrWhiteSpace(mediaRef))
            return new BadRequestObjectResult(new { message = "mediaRef is required." });

        SpeechUnitRead read = await SpeechUnitReader.ReadAsync(_db, projectId, mediaRef, ct);
        return read.Lookup switch
        {
            SpeechUnitLookup.Ok => Ok(read.Answer),
            SpeechUnitLookup.NotFound => NotFound(),
            SpeechUnitLookup.Unavailable => OutputGate.Unavailable(),
            _ => new BadRequestObjectResult(new { message = MediaAnalysisAccess.NotAnalysableMessage })
        };
    }

    /// <summary>One media file's anchors in source time only: the same kinds and honesty states, no output placement.</summary>
    [HttpGet("media/{mediaRef}/anchors")]
    public async Task<IActionResult> Media(
        Guid projectId,
        string mediaRef,
        [FromQuery(Name = "kind")] string[]? kind,
        [FromQuery] double? fromSec,
        [FromQuery] double? toSec,
        [FromQuery] string? clock,
        [FromQuery] double? minConfidence,
        [FromQuery] string? q,
        [FromQuery] string? cursor,
        [FromQuery] int? limit,
        CancellationToken ct)
    {
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.View, ct);
        if (access.Failure is { } denied) return denied;

        if (!TryReadQuery(kind, fromSec, toSec, clock, minConfidence, q, cursor, limit,
                TimelineAnchorQuery.SourceClock, out TimelineAnchorQuery query, out IActionResult? bad))
            return bad!;

        TimelineAnchorCatalogue.MediaAnchorsResult result =
            await TimelineAnchorCatalogue.ForMediaAsync(_db, projectId, mediaRef, query, ct);
        return result.Status switch
        {
            TimelineAnchorCatalogue.MediaStatus.Ok => Ok(result.Response),
            TimelineAnchorCatalogue.MediaStatus.Unavailable => OutputGate.Unavailable(),
            _ => NotFound()
        };
    }

    private static bool TryReadQuery(
        string[]? kind,
        double? fromSec,
        double? toSec,
        string? clock,
        double? minConfidence,
        string? q,
        string? cursor,
        int? limit,
        string defaultClock,
        out TimelineAnchorQuery query,
        out IActionResult? bad)
    {
        query = new TimelineAnchorQuery();
        bad = null;

        List<string>? kinds = null;
        if (kind is { Length: > 0 })
        {
            kinds = [];
            foreach (string raw in kind)
            {
                string? match = TimelineAnchorKinds.All.FirstOrDefault(k => string.Equals(k, raw?.Trim(), StringComparison.OrdinalIgnoreCase));
                if (match is null)
                {
                    bad = new BadRequestObjectResult(new
                    {
                        message = $"'{raw}' is not an anchor kind. Use {string.Join(", ", TimelineAnchorKinds.All)}."
                    });
                    return false;
                }

                if (!kinds.Contains(match)) kinds.Add(match);
            }
        }

        string resolvedClock = string.IsNullOrWhiteSpace(clock) ? defaultClock : clock.Trim().ToLowerInvariant();
        if (resolvedClock is not (TimelineAnchorQuery.SourceClock or TimelineAnchorQuery.OutputClock))
        {
            bad = new BadRequestObjectResult(new { message = "clock must be 'source' or 'output'." });
            return false;
        }

        if (limit is <= 0)
        {
            bad = new BadRequestObjectResult(new { message = "limit must be a positive number." });
            return false;
        }

        if (!TimelineAnchorCatalogue.TryDecodeCursor(cursor, out _))
        {
            bad = new BadRequestObjectResult(new { message = "cursor is not a page token this route issued." });
            return false;
        }

        query = new TimelineAnchorQuery(kinds, fromSec, toSec, resolvedClock, minConfidence, q, cursor, limit);
        return true;
    }
}
