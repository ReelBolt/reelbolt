using System.Text.Json;
using System.Text.Json.Nodes;
using ReelBolt.Engine.Local;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using static ReelBolt.Engine.Host.Local.LocalRenderWorker;

namespace ReelBolt.Engine.Host.Local;

public static partial class TimelineRoutes
{
    private const string PublicRenderBase = Base + "/{timelineId:guid}/render";
    private const string EditorRenderBase = EditorBase + "/{timelineId:guid}/render";
    private const string RenderEstimatePath = EditorBase + "/{timelineId:guid}/render/estimate";

    private static async Task<IResult> QueueRender(
        HttpContext context, LocalStore store, TimelineStore timelines, LocalTimelineRender render,
        RenderJobStore jobs, LocalRenderWorker worker, Guid projectId, Guid timelineId)
    {
        using var body = await ReadBodyAsync(context);
        if (body.Failure is not null)
        {
            return body.Failure;
        }

        return await QueueRenderCore(store, timelines, render, jobs, worker, projectId, timelineId, body.Root, flat: false);
    }

    private static async Task<IResult> EditorQueueRender(
        HttpContext context, LocalStore store, TimelineStore timelines, LocalTimelineRender render,
        RenderJobStore jobs, LocalRenderWorker worker, Guid projectId, Guid timelineId)
    {
        using var body = await ReadBodyAsync(context, flat: true);
        if (body.Failure is not null)
        {
            return body.Failure;
        }

        return await QueueRenderCore(store, timelines, render, jobs, worker, projectId, timelineId, body.Root, flat: true);
    }

    private static async Task<IResult> QueueRenderCore(
        LocalStore store, TimelineStore timelines, LocalTimelineRender render, RenderJobStore jobs,
        LocalRenderWorker worker, Guid projectId, Guid timelineId, JsonElement root, bool flat)
    {
        if (!ProjectExists(store, projectId))
        {
            return ProjectNotFound(flat);
        }

        if (timelines.Find(projectId, timelineId) is not { } timeline)
        {
            return TimelineNotFound(flat);
        }

        var prepared = PrepareRenderRequest(root, timeline, flat, out var request, out var requestFailure);
        if (prepared is null)
        {
            return requestFailure!;
        }

        if (request?.Preview is not null)
        {
            return RenderRequestError("Previews are not available on the local engine; start a delivery render instead.", [], flat);
        }

        var config = prepared;
        int revision = config.Revision ?? timeline.Revision;
        if (revision != timeline.Revision && timelines.SnapshotDocument(timelineId, revision) is null)
        {
            return RenderRequestError(
                $"Revision {revision} has no stored document; restorable revisions are the snapshots and the current revision {timeline.Revision}.",
                ["revision: not restorable"],
                flat);
        }

        var errors = config.Validate();
        if (errors.Count > 0)
        {
            return RenderRequestError("The render request is invalid.", errors, flat);
        }

        EditTimeline document;
        try
        {
            document = render.LoadRevision(projectId, timelineId, revision).Document;
        }
        catch (LocalRenderException ex) when (ex.Code == LocalRenderCodes.NotFound)
        {
            return TimelineNotFound(flat);
        }
        catch (LocalRenderException)
        {
            return RenderRequestError(
                $"Revision {revision} has no stored document; restorable revisions are the snapshots and the current revision {timeline.Revision}.",
                ["revision: not restorable"],
                flat);
        }

        var violations = TimelineDocuments.Violations(timelines, projectId, timelineId, document);
        if (violations.Count > 0)
        {
            return RenderInvalidDocument(violations, flat);
        }

        if (jobs.CountActive() >= RenderJobStore.MaxActive)
        {
            return RenderRequestError(
                RenderJobStore.QueueFullMessage, [], flat, StatusCodes.Status429TooManyRequests, RenderJobStore.QueueFullCode);
        }

        var configJson = JsonSerializer.Serialize(config with { Revision = revision }, ConfigJsonOptions);
        var job = jobs.Enqueue(projectId, timelineId, revision, configJson, config.OutputFileName, DateTimeOffset.UtcNow);
        worker.Enqueue(job.ExecutionId);
        return Results.Json(new JsonObject
        {
            ["executionId"] = job.ExecutionId.ToString("D"),
            ["workflowId"] = job.ExecutionId.ToString("D"),
            ["timelineId"] = timelineId.ToString("D"),
            ["revision"] = revision,
            ["preset"] = config.Preset.ToString(),
            ["outputFileName"] = config.OutputFileName,
        }, statusCode: StatusCodes.Status202Accepted);
    }

    private static TimelineRenderStepConfig? PrepareRenderRequest(
        JsonElement root, TimelineRecord timeline, bool flat, out LocalRenderRequest? request, out IResult? failure)
    {
        request = null;
        failure = null;
        if (root.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
        {
            request = new LocalRenderRequest();
        }
        else if (root.ValueKind != JsonValueKind.Object)
        {
            failure = RenderRequestError("The request body must be an object.", [], flat);
            return null;
        }
        else
        {
            try
            {
                request = root.Deserialize<LocalRenderRequest>(EditTimelineJson.BodyOptions) ?? new LocalRenderRequest();
            }
            catch (JsonException)
            {
                failure = RenderRequestError("The render request could not be read.", [], flat);
                return null;
            }
        }

        string outputFileName = string.IsNullOrWhiteSpace(request.OutputFileName)
            ? DefaultRenderFileName(timeline.Name)
            : request.OutputFileName!;
        return new TimelineRenderStepConfig(
            EditTimelineId: timeline.Id,
            Revision: request.Revision,
            Range: request.Range,
            Preset: request.Preset ?? TimelineRenderPreset.Hd1080p16x9,
            Encode: request.Encode,
            OutputFileName: outputFileName,
            RegisterProjectFile: request.RegisterProjectFile ?? true,
            Loudness: request.Loudness,
            Captions: request.Captions);
    }

    private static IResult GetRender(
        LocalStore store, TimelineStore timelines, RenderJobStore jobs, Guid projectId, Guid timelineId, Guid executionId)
    {
        if (!ProjectExists(store, projectId))
        {
            return ProjectNotFound();
        }

        if (timelines.Find(projectId, timelineId) is null)
        {
            return TimelineNotFound();
        }

        if (jobs.Find(projectId, timelineId, executionId) is not { } job)
        {
            return RenderNotFound();
        }

        return Results.Json(RenderView(store, projectId, job));
    }

    private static IResult EditorListRenders(
        LocalStore store, TimelineStore timelines, RenderJobStore jobs, Guid projectId, Guid timelineId)
    {
        if (!ProjectExists(store, projectId))
        {
            return ProjectNotFound(flat: true);
        }

        if (timelines.Find(projectId, timelineId) is null)
        {
            return TimelineNotFound(flat: true);
        }

        return Results.Json(new JsonArray([.. jobs.List(projectId, timelineId).Select(job => (JsonNode)RenderView(store, projectId, job))]));
    }

    private static IResult EditorRenderEstimate(LocalStore store, TimelineStore timelines, Guid projectId, Guid timelineId)
    {
        if (!ProjectExists(store, projectId))
        {
            return ProjectNotFound(flat: true);
        }

        if (timelines.Find(projectId, timelineId) is null)
        {
            return TimelineNotFound(flat: true);
        }

        return Results.Json(new JsonObject { ["billingEnabled"] = false, ["affordable"] = true });
    }

    private static IResult RenderOutputLink(LocalStore store, TimelineStore timelines, RenderJobStore jobs, Guid projectId, Guid timelineId, Guid executionId)
    {
        if (!ProjectExists(store, projectId))
        {
            return ProjectNotFound();
        }

        if (timelines.Find(projectId, timelineId) is null)
        {
            return TimelineNotFound();
        }

        if (jobs.Find(projectId, timelineId, executionId) is null)
        {
            return RenderNotFound();
        }

        return ApiResults.Error(
            StatusCodes.Status404NotFound,
            ApiResults.NotAvailableLocally,
            $"Output links are not available on the local engine; download the render through /api/public/v1/projects/{projectId:D}/files/{{outputFileId}}/content.");
    }

    private static JsonObject RenderView(LocalStore store, Guid projectId, RenderJobRecord job)
    {
        var file = job.OutputFileId is { } fileId
            ? store.ListFiles(projectId).FirstOrDefault(candidate => candidate.Id == fileId)
            : null;
        bool hasOutput = file is not null
            && store.FindProject(projectId) is { } project
            && File.Exists(Path.Combine(project.Path, file.RelPath.Replace('/', Path.DirectorySeparatorChar)));
        return new JsonObject
        {
            ["executionId"] = job.ExecutionId.ToString("D"),
            ["workflowId"] = job.ExecutionId.ToString("D"),
            ["timelineId"] = job.TimelineId.ToString("D"),
            ["status"] = job.Status,
            ["revision"] = job.Revision,
            ["preset"] = PresetOf(job),
            ["outputFileName"] = job.OutputFileName,
            ["errorMessage"] = job.ErrorMessage,
            ["stepResultId"] = null,
            ["hasOutput"] = hasOutput,
            ["outputFileId"] = hasOutput ? file!.Id.ToString("D") : null,
            ["sizeBytes"] = hasOutput ? file!.Size : null,
            ["durationSec"] = DurationOf(job.ReportJson),
            ["startedAt"] = job.StartedAt?.UtcDateTime,
            ["completedAt"] = job.CompletedAt?.UtcDateTime,
        };
    }

    private static string PresetOf(RenderJobRecord job)
    {
        try
        {
            return JsonSerializer.Deserialize<TimelineRenderStepConfig>(job.ConfigJson, ConfigJsonOptions)?.Preset.ToString()
                ?? TimelineRenderPreset.Hd1080p16x9.ToString();
        }
        catch (JsonException)
        {
            return TimelineRenderPreset.Hd1080p16x9.ToString();
        }
    }

    private static double? DurationOf(string? reportJson)
    {
        if (reportJson is null)
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(reportJson);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("durationSec", out var value)
                && value.TryGetDouble(out var seconds)
                    ? seconds
                    : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string DefaultRenderFileName(string timelineName)
    {
        var builder = new System.Text.StringBuilder();
        foreach (var character in timelineName)
        {
            if (char.IsAsciiLetterOrDigit(character) || character is '.' or '_' or '-' or ' ')
            {
                builder.Append(character);
            }
            else if (char.IsWhiteSpace(character))
            {
                builder.Append(' ');
            }
            else if (character is '/' or '\\')
            {
                builder.Append('-');
            }
        }

        var name = builder.ToString();
        while (name.Contains("..", StringComparison.Ordinal))
        {
            name = name.Replace("..", ".", StringComparison.Ordinal);
        }

        while (name.Contains("  ", StringComparison.Ordinal))
        {
            name = name.Replace("  ", " ", StringComparison.Ordinal);
        }

        name = name.TrimStart('.', '_', '-', ' ').TrimEnd('.', ' ');
        if (name.Length > 100)
        {
            name = name[..100].TrimEnd('.', ' ');
        }

        if (name.Length == 0 || !char.IsAsciiLetterOrDigit(name[0]))
        {
            name = "timeline-render";
        }

        return name + ".mp4";
    }

    private static IResult RenderRequestError(
        string message, IReadOnlyList<string> errors, bool flat,
        int status = StatusCodes.Status400BadRequest, string code = "invalid_request") =>
        flat
            ? ApiResults.FlatWith(
                status,
                code,
                message,
                new { errors = errors.ToArray() })
            : ApiResults.Error(status, code, message, new { errors = errors.ToArray() });

    private static IResult RenderInvalidDocument(IReadOnlyList<(string Path, string Message)> violations, bool flat) =>
        flat
            ? ApiResults.FlatWith(
                StatusCodes.Status400BadRequest,
                "invalid_document",
                "The timeline document is not valid.",
                new { violations = ViolationViews(violations) })
            : InvalidDocument(violations);

    private static IResult RenderNotFound() =>
        ApiResults.Error(StatusCodes.Status404NotFound, "not_found", "The render was not found.");

    internal sealed record LocalRenderRequest(
        int? Revision = null,
        TimelineRenderRange? Range = null,
        TimelineRenderPreset? Preset = null,
        TimelineRenderEncodeSettings? Encode = null,
        string? OutputFileName = null,
        bool? RegisterProjectFile = null,
        TimelineRenderLoudness? Loudness = null,
        TimelineRenderCaptions? Captions = null,
        JsonElement? Preview = null);
}
