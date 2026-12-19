using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ReelBolt.Engine.Local;

namespace ReelBolt.Engine.Host.Local;

internal static partial class MediaRoutes
{
    private const string Base = "/projects/{projectId:guid}";
    public const string PassiveContentSecurityPolicy = "default-src 'none'; sandbox";
    private const string UserFiles = "userFiles";
    private const int MaxKinds = 16;
    private const int MaxProbeJsonChars = 1024 * 1024;
    private static readonly string[] ReadMethods = ["GET", "HEAD"];

    public static void Map(WebApplication appHost, UiCredential credential)
    {
        var app = appHost.MapGroup("/api/v1").AddEndpointFilter(async (context, next) =>
        {
            var response = context.HttpContext.Response;
            response.Headers.ContentSecurityPolicy = PassiveContentSecurityPolicy;
            response.Headers.XContentTypeOptions = "nosniff";
            if (!credential.Matches(context.HttpContext.Request.Cookies[UiCredential.CookieName]))
            {
                return ApiResults.Flat(StatusCodes.Status401Unauthorized, "unauthorized", "A valid engine token is required.");
            }

            return await next(context).ConfigureAwait(false);
        });
        app.MapGet(Base + "/media", Pool);
        app.MapGet(Base + "/files", Files);
        app.MapMethods(Base + "/files/{fileId:guid}/media", ReadMethods, (LocalStore store, Guid projectId, Guid fileId) => Original(store, projectId, fileId, attachment: false));
        app.MapMethods(Base + "/files/{fileId:guid}/content", ReadMethods, (LocalStore store, Guid projectId, Guid fileId) => Original(store, projectId, fileId, attachment: false));
        app.MapMethods(Base + "/files/{fileId:guid}/download", ReadMethods, (LocalStore store, Guid projectId, Guid fileId) => Original(store, projectId, fileId, attachment: true));
        DerivativeRoutes.Map(app);
        AiRoutes.Map(app);
        app.MapPost(Base + "/media/derivatives/request", RequestDerivatives);
        app.MapGet(Base + "/media/{mediaRef}/analysis", Analysis);
        app.MapGet(Base + "/media/{mediaRef}/analysis/{kind}", AnalysisData);
        app.MapPost(Base + "/media/{mediaRef}/analysis", StartAnalysis);
        app.MapPost(Base + "/media/{mediaRef}/analysis/estimate", EstimateAnalysis);
        app.MapGet(Base + "/local/transcription", TranscriptionStatus);
        app.MapPut(Base + "/local/transcription-consent", AllowTranscription);
        app.MapDelete(Base + "/local/transcription-consent", RevokeTranscription);
        app.MapGet(Base + "/media/bins", Empty);
        app.MapGet(Base + "/media/annotations", Empty);
        app.MapGet("/workflows/events", Events);
    }

    private static IResult Pool(LocalStore store, Guid projectId)
    {
        if (FindProject(store, projectId) is null)
        {
            return ProjectNotFound();
        }

        var kinds = new[] { FileKinds.Video, FileKinds.Audio, FileKinds.Image };
        return Results.Json(new JsonArray([.. store.ListFiles(projectId).Where(f => kinds.Contains(f.Kind)).Select(f => PoolItem(projectId, f))]));
    }

    private static IResult Files(LocalStore store, Guid projectId)
    {
        if (FindProject(store, projectId) is null)
        {
            return ProjectNotFound();
        }

        return Results.Json(new JsonArray([.. store.ListFiles(projectId).Select(f => (JsonNode)new JsonObject
        {
            ["id"] = f.Id.ToString("D"),
            ["fileName"] = Path.GetFileName(f.RelPath),
            ["mimeType"] = MediaTypes.For(f.RelPath),
            ["sizeBytes"] = f.Size,
            ["category"] = UserFiles,
        })]));
    }

    private static IResult Original(LocalStore store, Guid projectId, Guid fileId, bool attachment)
    {
        if (FindProject(store, projectId) is not { } project)
        {
            return ProjectNotFound();
        }

        if (store.ListFiles(projectId).FirstOrDefault(f => f.Id == fileId) is not { } file)
        {
            return FileNotFound();
        }

        var opened = ProjectFileOpener.Open(store, project, file);
        if (opened.Stream is null)
        {
            return opened.Failure switch
            {
                OpenFailure.ProjectFolderRefused or OpenFailure.EscapesProject =>
                    ApiResults.Flat(StatusCodes.Status404NotFound, "path_outside_project", "The file is outside the project folder."),
                OpenFailure.NotRegularFile => ApiResults.Flat(StatusCodes.Status404NotFound, "not_regular_file", "The file is not a regular file."),
                _ => FileNotFound(),
            };
        }

        var served = MediaTypes.Serve(file.RelPath, opened.Stream);
        return new MediaFileResult(opened.Stream, served.ContentType, Path.GetFileName(file.RelPath), attachment || !served.Inline);
    }

    private static IResult Analysis(LocalStore store, AnalysisServices services, Guid projectId, string mediaRef)
    {
        if (Source(store, projectId, mediaRef, out var file) is { } failure)
        {
            return failure;
        }

        var kinds = new JsonObject();
        foreach (var kind in MediaAnalysisStates.Kinds)
        {
            var (state, summary) = services.Reader.StateWithSummary(file!, kind);
            kinds[kind] = new JsonObject
            {
                ["state"] = state.State,
                ["reason"] = state.Reason,
                ["requestId"] = null,
                ["updatedAt"] = state.UpdatedAt?.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'", CultureInfo.InvariantCulture),
                ["summary"] = summary,
            };
        }

        return Results.Json(new JsonObject { ["mediaRef"] = MediaRef.Of(file!.Id), ["kinds"] = kinds });
    }

    private static IResult AnalysisData(LocalStore store, AnalysisServices services, Guid projectId, string mediaRef, string kind)
    {
        if (Source(store, projectId, mediaRef, out var file) is { } failure)
        {
            return failure;
        }

        if (services.Reader.ScreeningRefusalFor(kind) is { } screening)
        {
            return AnalysisRequests.Refuse(screening);
        }

        if (AnalysisRequests.EditorKind(kind) is not { } known)
        {
            return InvalidRequest(AnalysisRequests.UnknownKindMessage(kind));
        }

        var stored = services.Reader.Stored(file!, known);
        return stored switch
        {
            { State.State: MediaAnalysisStates.Ready, Json: { } json } => Results.Content(json, "application/json"),
            { State.State: MediaAnalysisStates.NotApplicable } => Results.Json(new JsonObject { ["state"] = stored.State.State, ["reason"] = stored.State.Reason }),
            _ => ApiResults.FlatWith(
                StatusCodes.Status409Conflict, "analysis_not_ready", AnalysisRequests.NotReadyMessage(stored.State), new { state = stored.State.State, reason = stored.State.Reason }),
        };
    }

    private static async Task<IResult> StartAnalysis(HttpContext context, LocalStore store, AnalysisServices services, Guid projectId, string mediaRef)
    {
        if (Source(store, projectId, mediaRef, out var file) is { } failure)
        {
            return failure;
        }

        var parsed = await AnalysisRequests.ReadAsync(context, file!).ConfigureAwait(false);
        if (parsed.Refusal is { } refusal)
        {
            return refusal;
        }

        var transcript = parsed.Kinds.Contains(MediaAnalysisStates.TranscriptKind);
        if (transcript && services.Transcription.Refusal(projectId) is { } transcriptRefusal)
        {
            return AnalysisRequests.Refuse(transcriptRefusal);
        }

        if (services.Indexer is null)
        {
            return ApiResults.Flat(StatusCodes.Status409Conflict, ApiResults.NotAvailableLocally, AnalysisRequests.NoAnalysisToolsMessage);
        }

        var states = services.Reader.States(file!);
        var wanted = parsed.Kinds.Where(k => states[k].State is MediaAnalysisStates.None or MediaAnalysisStates.Failed).ToList();
        if (wanted.Count > 0)
        {
            services.Reader.ForgetFailures(file!, wanted);
            services.Indexer.Prioritise(file!.Id, wanted.Contains(MediaAnalysisStates.TranscriptKind));
        }

        var after = services.Reader.States(file!);
        var answered = new JsonObject();
        foreach (var kind in parsed.Kinds)
        {
            answered[kind] = new JsonObject { ["state"] = after[kind].State, ["reason"] = after[kind].Reason };
        }

        return Results.Json(
            new JsonObject { ["requestId"] = Guid.NewGuid().ToString("D"), ["mediaRef"] = MediaRef.Of(file!.Id), ["states"] = answered },
            statusCode: StatusCodes.Status202Accepted);
    }

    private static async Task<IResult> EstimateAnalysis(HttpContext context, LocalStore store, AnalysisServices services, Guid projectId, string mediaRef)
    {
        if (Source(store, projectId, mediaRef, out var file) is { } failure)
        {
            return failure;
        }

        var parsed = await AnalysisRequests.ReadAsync(context, file!).ConfigureAwait(false);
        if (parsed.Refusal is { } refusal)
        {
            return refusal;
        }

        var unavailable = parsed.Kinds.Contains(MediaAnalysisStates.TranscriptKind) ? services.Transcription.Refusal(projectId) : null;
        return Results.Json(new JsonObject
        {
            ["billingEnabled"] = false,
            ["credits"] = null,
            ["seconds"] = null,
            ["balanceCredits"] = null,
            ["affordable"] = unavailable is null,
            ["cached"] = false,
            ["unavailableReason"] = unavailable?.Message,
        });
    }

    private static IResult TranscriptionStatus(LocalStore store, AnalysisServices services, Guid projectId) =>
        FindProject(store, projectId) is null ? ProjectNotFound() : TranscriptionBody(services.Transcription, projectId);

    private static IResult AllowTranscription(LocalStore store, AnalysisServices services, Guid projectId)
    {
        if (FindProject(store, projectId) is null)
        {
            return ProjectNotFound();
        }

        return services.Transcription.Allow(projectId, DateTimeOffset.UtcNow) is { } refusal
            ? AnalysisRequests.Refuse(refusal)
            : TranscriptionBody(services.Transcription, projectId);
    }

    private static IResult RevokeTranscription(LocalStore store, AnalysisServices services, Guid projectId)
    {
        if (FindProject(store, projectId) is null)
        {
            return ProjectNotFound();
        }

        services.Transcription.Revoke(projectId);
        return TranscriptionBody(services.Transcription, projectId);
    }

    private static IResult TranscriptionBody(TranscriptionAccess access, Guid projectId)
    {
        var status = access.Status(projectId);
        return Results.Json(new JsonObject
        {
            ["configured"] = status.Configured,
            ["providerHost"] = status.ProviderHost,
            ["model"] = status.Model,
            ["consent"] = status.Consent,
            ["consentedHost"] = status.ConsentedHost,
            ["keyUnavailable"] = access.KeyUnavailable,
            ["consentedAt"] = status.ConsentedAt?.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'", CultureInfo.InvariantCulture),
        });
    }

    private static async Task<IResult> RequestDerivatives(HttpContext context, LocalStore store, DerivativeRequestStore requests, DerivativeScheduler scheduler, Guid projectId)
    {
        if (FindProject(store, projectId) is null)
        {
            return ProjectNotFound();
        }

        JsonNode? body;
        try
        {
            body = await JsonNode.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            return InvalidRequest("The body must be a JSON object.");
        }

        if (body is not JsonObject request || request["mediaRef"] is not JsonValue reference || !reference.TryGetValue<string>(out var mediaRef)
            || !MediaRef.TryParse(mediaRef, out var fileId))
        {
            return InvalidRequest("mediaRef must be a file id or file:{id}.");
        }

        if (!TryKinds(request["kinds"], out var kinds) || !TryRequester(request["requestedBy"], out var requestedBy))
        {
            return InvalidRequest("kinds must be a list of derivative kinds and requestedBy a short token.");
        }

        if (store.ListFiles(projectId).FirstOrDefault(f => f.Id == fileId) is not { } requested)
        {
            return SourceNotFound();
        }

        requests.Record(projectId, fileId, kinds, requestedBy, DateTimeOffset.UtcNow);
        scheduler.Request(requested, kinds, retryFailed: requestedBy == DerivativeRequesters.ExplicitRetry);
        return Results.Json(
            new JsonObject
            {
                ["mediaRef"] = MediaRef.Of(fileId),
                ["kinds"] = new JsonArray([.. kinds.Select(k => (JsonNode)JsonValue.Create(k)!)]),
                ["requestedBy"] = requestedBy,
            },
            statusCode: StatusCodes.Status202Accepted);
    }

    private static IResult Empty(LocalStore store, Guid projectId) =>
        FindProject(store, projectId) is null ? ProjectNotFound() : Results.Json(new JsonArray());

    private static Task Events(HttpContext context, WorkflowStreams streams, IHostApplicationLifetime lifetime) =>
        streams.RunAsync(context, lifetime.ApplicationStopping);

    internal static IResult? Source(LocalStore store, Guid projectId, string mediaRef, out FileRecord? file)
    {
        file = null;
        if (FindProject(store, projectId) is null)
        {
            return ProjectNotFound();
        }

        if (!MediaRef.TryParse(mediaRef, out var fileId))
        {
            return InvalidRequest("mediaRef must be a file id or file:{id}.");
        }

        file = store.ListFiles(projectId).FirstOrDefault(f => f.Id == fileId);
        return file is null ? SourceNotFound() : null;
    }

    private static bool TryKinds(JsonNode? node, out IReadOnlyList<string> kinds)
    {
        kinds = DerivativeKinds.Default;
        if (node is null)
        {
            return true;
        }

        if (node is not JsonArray array || array.Count == 0 || array.Count > MaxKinds)
        {
            return false;
        }

        List<string> chosen = [];
        foreach (var item in array)
        {
            if (item is not JsonValue value || !value.TryGetValue<string>(out var text) || DerivativeKinds.Canonical(text) is not { } kind)
            {
                return false;
            }

            if (!chosen.Contains(kind))
            {
                chosen.Add(kind);
            }
        }

        kinds = chosen;
        return true;
    }

    private static bool TryRequester(JsonNode? node, out string requestedBy)
    {
        requestedBy = "editor-open";
        if (node is null)
        {
            return true;
        }

        if (node is not JsonValue value || !value.TryGetValue<string>(out var text) || !RequesterPattern().IsMatch(text))
        {
            return false;
        }

        requestedBy = text;
        return true;
    }

    [GeneratedRegex("^[A-Za-z0-9._-]{1,64}$", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex RequesterPattern();

    private static JsonNode? ProbeOf(string? probeJson)
    {
        if (string.IsNullOrWhiteSpace(probeJson) || probeJson.Length > MaxProbeJsonChars)
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(probeJson);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || root.TryGetProperty("error", out _))
            {
                return null;
            }

            return new JsonObject
            {
                ["durationSec"] = Number(root, "durationSec"),
                ["fpsNum"] = Number(root, "fpsNum"),
                ["fpsDen"] = Number(root, "fpsDen"),
                ["width"] = Number(root, "width"),
                ["height"] = Number(root, "height"),
                ["videoCodec"] = Text(root, "videoCodec"),
                ["audioCodec"] = Text(root, "audioCodec"),
                ["container"] = Text(root, "container"),
                ["audioChannels"] = Number(root, "audioChannels"),
                ["audioSampleRateHz"] = Number(root, "audioSampleRateHz"),
                ["bitrateBps"] = Number(root, "bitrateBps"),
                ["hasAudio"] = root.TryGetProperty("hasAudio", out var audio) && audio.ValueKind == JsonValueKind.True,
            };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static JsonNode? Number(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Number)
        {
            return null;
        }

        if (value.TryGetInt64(out var whole))
        {
            return JsonValue.Create(whole);
        }

        return value.TryGetDouble(out var real) && double.IsFinite(real) ? JsonValue.Create(real) : null;
    }

    private static JsonNode? Text(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? JsonValue.Create(value.GetString()) : null;

    private static JsonNode PoolItem(Guid projectId, FileRecord file)
    {
        var mediaRef = MediaRef.Of(file.Id);
        return new JsonObject
        {
            ["mediaRef"] = mediaRef,
            ["kind"] = file.Kind,
            ["fileName"] = Path.GetFileName(file.RelPath),
            ["mimeType"] = MediaTypes.For(file.RelPath),
            ["sizeBytes"] = file.Size,
            ["category"] = UserFiles,
            ["bins"] = new JsonArray(),
            ["filmstripUrl"] = $"/api/v1/projects/{projectId:D}/media/{mediaRef}/filmstrip",
            ["probe"] = ProbeOf(file.ProbeJson),
        };
    }

    internal static ProjectRecord? FindProject(LocalStore store, Guid projectId) =>
        store.ListProjects().FirstOrDefault(p => p.Id == projectId);

    internal static IResult ProjectNotFound() =>
        ApiResults.Flat(StatusCodes.Status404NotFound, "not_found", "The project was not found.");

    private static IResult FileNotFound() =>
        ApiResults.Flat(StatusCodes.Status404NotFound, "not_found", "The file was not found.");

    private static IResult SourceNotFound() =>
        ApiResults.Flat(StatusCodes.Status404NotFound, "not_found", "No media of this project matches that reference.");

    internal static IResult DerivativeNotFound() =>
        ApiResults.Flat(StatusCodes.Status404NotFound, "not_found", "No derivative with that id exists yet.");

    private static IResult InvalidRequest(string message) =>
        ApiResults.Flat(StatusCodes.Status400BadRequest, "invalid_request", message);
}
