using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using ReelBolt.Inference.Api.Controllers.PublicApi.Dto;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.Auth;
using ReelBolt.Inference.Api.Services.PublicApi;
using ReelBolt.Shared.Auth;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Tenancy;

namespace ReelBolt.Inference.Api.Controllers.PublicApi;

/// <summary>
/// A project's avatars and the workspace avatar library. Reads and every free or paid action run through the shared avatar tools
/// as an API caller, so the plan feature, the verified email, the object statement, the person check, the media-egress rule and
/// the credit check are the app's own. A person's avatar and consent are never created, re-attested, revoked or deleted here: only
/// objects are made, and the project's one-time media agreement is never recorded by a route. Importing a library item is the
/// one way a person's avatar reaches a project: the consent recorded on the library item is carried with it, exactly as for the
/// assistant and MCP. The library is workspace-level, so a project-restricted key reads and imports it only through a listed project. An action that costs credits first
/// answers its estimate and a <c>confirmationToken</c>; the action itself needs that token.
/// </summary>
[Route("api/public/v1/projects/{projectId:guid}")]
public sealed class PublicAvatarsController : PublicToolControllerBase
{
    private readonly InferenceApiDbContext _db;
    private readonly IProjectAccessService _projectAccess;

    public PublicAvatarsController(
        InferenceApiDbContext db, IProjectAccessService projectAccess, IPublicToolInvoker tools)
        : base(tools)
    {
        _db = db;
        _projectAccess = projectAccess;
    }

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    [RequireScope(ApiScopes.ProjectsRead)]
    [HttpGet("avatars")]
    [PublicOperationId("projects.avatars.list")]
    [PublicApiExample(200, """{"available":true,"items":[{"id":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","name":"Kettle","kind":"object","description":"Red kettle","selectable":true,"unselectableReason":null,"coversPictures":true,"references":{"images":3,"videos":1,"audio":0},"variantOf":null,"variantLabel":null,"variantDescription":null,"fromLibrary":false,"keepUntil":null}],"builds":[],"mediaConsentRecorded":false}""")]
    [ProducesResponseType(typeof(PublicAvatarListView), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> List(Guid projectId, CancellationToken ct)
    {
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.View, ct);
        if (access.Failure is { } denied) return PublicRefusal(denied);

        (JsonObject? answer, ObjectResult? refusal) = await RunToolAsync("ListProjectAvatars", projectId, NoArguments, ct);
        if (refusal is not null) return refusal;
        ToolAvatarList list = answer!.Deserialize<ToolAvatarList>(Web) ?? new();
        if (list.Available == false)
            return Ok(new PublicAvatarListView(false, [], [], false));

        Dictionary<string, Guid> ids = (await _db.ProjectAvatars.AsNoTracking()
            .Where(a => a.ProjectId == projectId).Select(a => new { a.Name, a.Id }).ToListAsync(ct))
            .GroupBy(a => a.Name, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First().Id, StringComparer.Ordinal);

        return Ok(new PublicAvatarListView(
            true,
            [.. (list.Avatars ?? []).Select(a => new PublicAvatarView(
                ids.TryGetValue(a.Name ?? string.Empty, out Guid id) ? Id(id) : null, a.Name ?? string.Empty, a.Kind ?? "person",
                a.Description, a.Selectable, a.UnselectableReason, a.CoversPictures,
                a.References is { } r ? new PublicAvatarReferenceCounts(r.Images, r.Videos, r.Audio) : null,
                a.VariantOf, a.VariantLabel, a.VariantDescription, a.FromLibrary, a.KeepUntil))],
            [.. (list.Builds ?? []).Select(b => new PublicAvatarBuildView(b.Name ?? string.Empty, b.Kind ?? string.Empty, b.State ?? string.Empty, b.Stage, b.Message))],
            list.MediaConsent));
    }

    [RequireScope(ApiScopes.ProjectsRead)]
    [HttpGet("avatar-library")]
    [PublicOperationId("avatarLibrary.list")]
    [PublicApiExample(200, """{"available":true,"items":[{"name":"Brand mug","kind":"object","description":null,"usable":true,"unusableReason":null,"references":{"images":4,"videos":0,"audio":0},"keepUntil":null,"usedInProjects":2,"inThisProject":false,"variantOf":null,"variantLabel":null,"variantDescription":null,"variants":null}]}""")]
    [ProducesResponseType(typeof(PublicAvatarLibraryView), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> Library(Guid projectId, CancellationToken ct)
    {
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.View, ct);
        if (access.Failure is { } denied) return PublicRefusal(denied);

        (JsonObject? answer, ObjectResult? refusal) = await RunToolAsync("ListAvatarLibrary", projectId, NoArguments, ct);
        if (refusal is not null) return refusal;
        ToolLibrary list = answer!.Deserialize<ToolLibrary>(Web) ?? new();
        if (list.Available == false)
            return Ok(new PublicAvatarLibraryView(false, []));

        return Ok(new PublicAvatarLibraryView(
            true,
            [.. (list.Items ?? []).Select(i => new PublicLibraryAvatarView(
                i.Name ?? string.Empty, i.Kind ?? "person", i.Description, i.Usable, i.UnusableReason,
                i.References is { } r ? new PublicAvatarReferenceCounts(r.Images, r.Videos, r.Audio) : null,
                i.KeepUntil, i.UsedInProjects, i.InThisProject, i.VariantOf, i.VariantLabel, i.VariantDescription, i.Variants))]));
    }

    [RequireScope(ApiScopes.ProjectsWrite)]
    [HttpPost("avatars/objects")]
    [PublicOperationId("projects.avatars.createObject")]
    [PublicApiExample(201, """{"created":true,"imported":false,"alreadyImported":false,"started":false,"name":"Kettle","kind":"object","variantOf":null,"variantLabel":null,"state":null,"pictures":3,"videos":1,"fromLibrary":null}""", Request = """{"name":"Kettle","files":[{"path":"photos/kettle-front.png","role":"Front"}],"locale":"en","statement":"<the object statement of the locale, verbatim>"}""")]
    [ProducesResponseType(typeof(PublicAvatarOutcomeView), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult> CreateObject(Guid projectId, [FromBody] PublicCreateObjectAvatarRequest? request, CancellationToken ct)
    {
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.Edit, ct);
        if (access.Failure is { } denied) return PublicRefusal(denied);
        if (request is null) return InvalidRequest("A request body is required.");

        Dictionary<string, object?> arguments = new(StringComparer.Ordinal)
        {
            ["name"] = request.Name,
            ["files"] = Files(request.Files),
            ["description"] = request.Description,
            ["locale"] = request.Locale,
            ["statement"] = request.Statement
        };
        (JsonObject? done, ObjectResult? refused) = await ProposeThenApplyAsync("ProposeCreateObjectAvatar", "ApplyCreateObjectAvatar", projectId, arguments, ct);
        return refused ?? StatusCode(StatusCodes.Status201Created, Outcome(done!));
    }

    [RequireScope(ApiScopes.ProjectsWrite)]
    [HttpPost("avatars/import")]
    [PublicOperationId("projects.avatars.import")]
    [PublicApiExample(201, """{"created":false,"imported":true,"alreadyImported":false,"started":false,"name":"Brand mug","kind":"object","variantOf":null,"variantLabel":null,"state":null,"pictures":null,"videos":null,"fromLibrary":true}""", Request = """{"name":"Brand mug"}""")]
    [ProducesResponseType(typeof(PublicAvatarOutcomeView), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult> Import(Guid projectId, [FromBody] PublicImportLibraryAvatarRequest? request, CancellationToken ct)
    {
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.Edit, ct);
        if (access.Failure is { } denied) return PublicRefusal(denied);
        if (string.IsNullOrWhiteSpace(request?.Name)) return InvalidRequest("name is required: the library item's name.");

        Dictionary<string, object?> arguments = new(StringComparer.Ordinal) { ["name"] = request!.Name };
        (JsonObject? done, ObjectResult? refused) = await ProposeThenApplyAsync("ProposeImportLibraryAvatar", "ApplyImportLibraryAvatar", projectId, arguments, ct);
        if (refused is not null) return refused;
        PublicAvatarOutcomeView view = Outcome(done!);
        return view.AlreadyImported ? Ok(view) : StatusCode(StatusCodes.Status201Created, view);
    }

    [RequireScope(ApiScopes.RunsExecute)]
    [HttpPost("avatars/extract-object/estimate")]
    [PublicOperationId("projects.avatars.extractObject.estimate")]
    [PublicApiExample(200, """{"confirmationToken":"<token>","summary":"Up to 4 frames are shown to the object-finding model; about 0.4 credits.","free":false,"credits":0.4,"name":"Kettle","kind":null}""", Request = """{"video":"clips/kitchen.mp4","objectDescription":"the red kettle","name":"Kettle","locale":"en","statement":"<verbatim>"}""")]
    [ProducesResponseType(typeof(PublicAvatarEstimateView), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> EstimateExtract(Guid projectId, [FromBody] PublicExtractObjectRequest? request, CancellationToken ct)
    {
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.Edit, ct);
        if (access.Failure is { } denied) return PublicRefusal(denied);
        if (request is null) return InvalidRequest("A request body is required.");
        (JsonObject? answer, ObjectResult? refusal) = await RunToolAsync("ProposeExtractObjectFromVideo", projectId, ExtractArguments(request), ct);
        return refusal ?? Ok(Estimate(answer!));
    }

    [RequireScope(ApiScopes.RunsExecute)]
    [HttpPost("avatars/extract-object")]
    [PublicOperationId("projects.avatars.extractObject")]
    [PublicApiExample(202, """{"created":false,"imported":false,"alreadyImported":false,"started":true,"name":"Kettle","kind":"object","variantOf":null,"variantLabel":null,"state":"queued","pictures":null,"videos":null,"fromLibrary":null}""", Request = """{"video":"clips/kitchen.mp4","objectDescription":"the red kettle","name":"Kettle","locale":"en","statement":"<verbatim>","confirmationToken":"<token>"}""")]
    [ProducesResponseType(typeof(PublicAvatarOutcomeView), StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status402PaymentRequired)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult> Extract(Guid projectId, [FromBody] PublicExtractObjectRequest? request, CancellationToken ct)
    {
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.Edit, ct);
        if (access.Failure is { } denied) return PublicRefusal(denied);
        if (request is null) return InvalidRequest("A request body is required.");
        if (string.IsNullOrWhiteSpace(request.ConfirmationToken)) return EstimateRequired();

        Dictionary<string, object?> arguments = ExtractArguments(request);
        arguments["confirmationToken"] = request.ConfirmationToken;
        (JsonObject? answer, ObjectResult? refusal) = await RunToolAsync("ApplyExtractObjectFromVideo", projectId, arguments, ct);
        return refusal ?? Accepted(Outcome(answer!));
    }

    [RequireScope(ApiScopes.RunsExecute)]
    [HttpPost("avatars/{avatarId:guid}/variants/estimate")]
    [PublicOperationId("projects.avatars.variants.estimate")]
    [PublicApiExample(200, """{"confirmationToken":"<token>","summary":"Make the variant Red of the object Kettle.","free":false,"credits":0.8,"name":"Kettle Red","kind":null}""", Request = """{"label":"Red","description":"the same kettle in red","instruction":"paint it red","locale":"en","statement":"<verbatim>"}""")]
    [ProducesResponseType(typeof(PublicAvatarEstimateView), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> EstimateVariant(Guid projectId, Guid avatarId, [FromBody] PublicAvatarVariantRequest? request, CancellationToken ct)
    {
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.Edit, ct);
        if (access.Failure is { } denied) return PublicRefusal(denied);
        if (request is null) return InvalidRequest("A request body is required.");
        if (await OriginalNameAsync(projectId, avatarId, ct) is not { } original) return NotFoundError("The avatar was not found.");

        (JsonObject? answer, ObjectResult? refusal) = await RunToolAsync("ProposeCreateAvatarVariant", projectId, VariantArguments(original, request), ct);
        return refusal ?? Ok(Estimate(answer!));
    }

    [RequireScope(ApiScopes.RunsExecute)]
    [HttpPost("avatars/{avatarId:guid}/variants")]
    [PublicOperationId("projects.avatars.variants.create")]
    [PublicApiExample(201, """{"created":true,"imported":false,"alreadyImported":false,"started":false,"name":"Kettle Red","kind":"object","variantOf":"Kettle","variantLabel":"Red","state":null,"pictures":2,"videos":0,"fromLibrary":null}""", Request = """{"label":"Red","description":"the same kettle in red","instruction":"paint it red","locale":"en","statement":"<verbatim>","confirmationToken":"<token>"}""")]
    [ProducesResponseType(typeof(PublicAvatarOutcomeView), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(PublicAvatarOutcomeView), StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status402PaymentRequired)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult> CreateVariant(Guid projectId, Guid avatarId, [FromBody] PublicAvatarVariantRequest? request, CancellationToken ct)
    {
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.Edit, ct);
        if (access.Failure is { } denied) return PublicRefusal(denied);
        if (request is null) return InvalidRequest("A request body is required.");
        if (string.IsNullOrWhiteSpace(request.ConfirmationToken)) return EstimateRequired();
        if (await OriginalNameAsync(projectId, avatarId, ct) is not { } original) return NotFoundError("The avatar was not found.");

        Dictionary<string, object?> arguments = VariantArguments(original, request);
        arguments["confirmationToken"] = request.ConfirmationToken;
        (JsonObject? answer, ObjectResult? refusal) = await RunToolAsync("ApplyCreateAvatarVariant", projectId, arguments, ct);
        if (refusal is not null) return refusal;
        PublicAvatarOutcomeView view = Outcome(answer!);
        return view.Started ? Accepted(view) : StatusCode(StatusCodes.Status201Created, view);
    }

    private static readonly IReadOnlyDictionary<string, object?> NoArguments = new Dictionary<string, object?>();

    private ObjectResult EstimateRequired() => PublicError(
        StatusCodes.Status400BadRequest, EstimateRequiredCode,
        "This action may cost credits. Ask for its estimate first (the same body to the estimate route) and send the confirmationToken it returns.");

    private async Task<string?> OriginalNameAsync(Guid projectId, Guid avatarId, CancellationToken ct) =>
        await _db.ProjectAvatars.AsNoTracking()
            .Where(a => a.ProjectId == projectId && a.Id == avatarId)
            .Select(a => a.Name)
            .FirstOrDefaultAsync(ct);

    private async Task<(JsonObject? Done, ObjectResult? Refusal)> ProposeThenApplyAsync(
        string propose, string apply, Guid projectId, Dictionary<string, object?> arguments, CancellationToken ct)
    {
        (JsonObject? proposal, ObjectResult? refusal) = await RunToolAsync(propose, projectId, arguments, ct);
        if (refusal is not null) return (null, refusal);
        if (Text(proposal!, "confirmationToken") is not { } token)
        {
            return Flag(proposal!, "alreadyImported")
                ? (proposal, null)
                : (null, PublicError(StatusCodes.Status409Conflict, "confirmation_unavailable", "The action could not be prepared, so nothing was written."));
        }

        arguments["confirmationToken"] = token;
        return await RunToolAsync(apply, projectId, arguments, ct);
    }

    private static Dictionary<string, object?> ExtractArguments(PublicExtractObjectRequest request) => new(StringComparer.Ordinal)
    {
        ["video"] = request.Video,
        ["objectDescription"] = request.ObjectDescription,
        ["name"] = request.Name,
        ["description"] = request.Description,
        ["atSeconds"] = request.AtSeconds,
        ["locale"] = request.Locale,
        ["statement"] = request.Statement,
        ["allowMediaEgress"] = request.AllowMediaEgress
    };

    private static Dictionary<string, object?> VariantArguments(string original, PublicAvatarVariantRequest request) => new(StringComparer.Ordinal)
    {
        ["original"] = original,
        ["label"] = request.Label,
        ["description"] = request.Description,
        ["files"] = Files(request.Files),
        ["instruction"] = request.Instruction,
        ["includeVideos"] = request.IncludeVideos,
        ["locale"] = request.Locale,
        ["statement"] = request.Statement,
        ["allowMediaEgress"] = request.AllowMediaEgress
    };

    private static object? Files(IReadOnlyList<PublicAvatarFileRef>? files) =>
        files?.Select(f => new { path = f.Path, role = f.Role }).ToArray();

    private static PublicAvatarEstimateView Estimate(JsonObject answer)
    {
        JsonNode? credits = answer["credits"];
        double? amount = credits is JsonValue v && v.TryGetValue(out double number) ? number : null;
        return new PublicAvatarEstimateView(
            Text(answer, "confirmationToken") ?? string.Empty, Text(answer, "summary"), amount is null,
            amount, Text(answer, "name"), Text(answer, "kind"));
    }

    private static PublicAvatarOutcomeView Outcome(JsonObject answer) => new(
        Flag(answer, "created"), Flag(answer, "imported"), Flag(answer, "alreadyImported"), Flag(answer, "started"),
        Text(answer, "name"), Text(answer, "kind"), Text(answer, "variantOf") ?? Text(answer, "original"), Text(answer, "variantLabel") ?? Text(answer, "label"),
        Text(answer, "state"), Count(answer, "pictures"), Count(answer, "videos"),
        answer["fromLibrary"] is JsonValue f && f.TryGetValue(out bool fromLibrary) ? fromLibrary : null);

    private sealed record ToolReferences(int Images = 0, int Videos = 0, int Audio = 0);

    private sealed record ToolAvatar(
        string? Name, string? Kind, string? Description, bool Selectable, string? UnselectableReason, bool? CoversPictures,
        ToolReferences? References, string? VariantOf, string? VariantLabel, string? VariantDescription, bool FromLibrary, string? KeepUntil);

    private sealed record ToolBuild(string? Name, string? Kind, string? State, string? Stage, string? Message);

    private sealed record ToolAvatarList
    {
        public bool? Available { get; init; }
        public bool MediaConsent { get; init; }
        public List<ToolAvatar>? Avatars { get; init; }
        public List<ToolBuild>? Builds { get; init; }
    }

    private sealed record ToolLibraryItem(
        string? Name, string? Kind, string? Description, bool Usable, string? UnusableReason, ToolReferences? References,
        string? KeepUntil, int UsedInProjects, bool? InThisProject, string? VariantOf, string? VariantLabel,
        string? VariantDescription, int? Variants);

    private sealed record ToolLibrary
    {
        public bool? Available { get; init; }
        public List<ToolLibraryItem>? Items { get; init; }
    }
}
