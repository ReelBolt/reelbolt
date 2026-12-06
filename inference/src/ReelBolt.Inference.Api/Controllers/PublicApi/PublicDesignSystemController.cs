using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Mvc;
using ReelBolt.Inference.Api.Agents.Tools;
using ReelBolt.Inference.Api.Controllers.Dto;
using ReelBolt.Inference.Api.Controllers.PublicApi.Dto;
using ReelBolt.Inference.Api.Services.Auth;
using ReelBolt.Inference.Api.Services.DesignSystems;
using ReelBolt.Inference.Api.Services.PublicApi;
using ReelBolt.Shared.Auth;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.DesignSystems;
using ReelBolt.Shared.Tenancy;

namespace ReelBolt.Inference.Api.Controllers.PublicApi;

/// <summary>
/// <c>/api/public/v1/projects/{projectId}/design-system</c>: the brand design system and its pending changes. Reads
/// and the reject decision run <see cref="IDesignSystemService"/>, the dashboard's own service. Approving a change is a
/// person's decision: the assistant refuses it (<see cref="ExecutionInitiator.IsAutomation"/>) and so does this route,
/// by the code <see cref="HumanApprovalRequiredCode"/>.
/// </summary>
[Route("api/public/v1/projects/{projectId:guid}/design-system")]
public sealed class PublicDesignSystemController : PublicResourceControllerBase
{
    private readonly IProjectAccessService _projectAccess;
    private readonly IDesignSystemService designSystems;
    private readonly ICurrentUser currentUser;
    private readonly IPublicPictureToolRunner? runner;

    public PublicDesignSystemController(
        IProjectAccessService projectAccess,
        IDesignSystemService designSystems,
        ICurrentUser currentUser,
        IPublicPictureToolRunner? runner = null)
    {
        _projectAccess = projectAccess;
        this.designSystems = designSystems;
        this.currentUser = currentUser;
        this.runner = runner;
    }

    public const string HumanApprovalRequiredCode = "HUMAN_APPROVAL_REQUIRED";
    public const string ChangeNotPendingCode = "DESIGN_CHANGE_NOT_PENDING";
    public const string ChangeStaleCode = "DESIGN_CHANGE_STALE";
    public const string DecidedViaApiNote = "via API";
    private const ExecutionInitiator Caller = ExecutionInitiator.Api;

    [RequireScope(ApiScopes.ProjectsRead)]
    [HttpGet("")]
    [PublicOperationId("projects.designSystem.get")]
    [PublicApiExample(200, """{"systems":[{"kind":"design","name":"Brand","currentVersionNumber":2,"currentApprovedAt":"2026-01-01T10:00:00Z","latestDraftVersionNumber":null,"pendingChanges":0,"versions":[{"versionNumber":2,"state":"approved","origin":"manual","createdAt":"2026-01-01T09:00:00Z","approvedAt":"2026-01-01T10:00:00Z"}],"brand":{"versionNumber":2,"primaryColor":"#ff5a1f","secondaryColor":null,"backgroundColor":"#101820","textColor":"#ffffff","headingFont":"Chakra Petch","bodyFont":"Inter","taglines":["Make it move"]}}]}""")]
    [ProducesResponseType(typeof(PublicDesignSystemsView), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> Get(Guid projectId, [FromQuery] string? kind, CancellationToken ct)
    {
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.View, ct);
        if (access.Failure is { } denied) return PublicRefusal(denied);
        if (!TryKinds(kind, out string[] kinds)) return InvalidRequest("kind must be design or product_map.");

        DesignSystemsSummaryResponse summary = await designSystems.GetSummaryAsync(projectId, ct);
        List<PublicDesignSystemView> systems = [];
        foreach (string wanted in kinds)
        {
            DesignSystemSummaryResponse? system = wanted == DesignSystemKinds.Design ? summary.Design : summary.ProductMap;
            if (system is null) continue;
            IReadOnlyList<DesignVersionSummaryResponse> versions = await designSystems.ListVersionsAsync(projectId, wanted, ct);
            systems.Add(new PublicDesignSystemView(
                wanted, DesignText.Sanitize(system.Name, 120) ?? string.Empty, system.CurrentVersion?.VersionNumber,
                system.CurrentVersion?.ApprovedAt is { } approvedAt ? Utc(approvedAt) : null, system.LatestDraft?.VersionNumber,
                system.PendingProposals,
                [.. versions.Take(10).Select(v => new PublicDesignVersionView(
                    v.VersionNumber, Camel(v.State), Camel(v.Origin), Utc(v.CreatedAt), v.ApprovedAt is { } at ? Utc(at) : null))],
                wanted == DesignSystemKinds.Design ? await ReadBrandAsync(projectId, ct) : null));
        }

        return Ok(new PublicDesignSystemsView(systems));
    }

    [RequireScope(ApiScopes.ProjectsRead)]
    [HttpGet("changes")]
    [PublicOperationId("projects.designSystem.changes.list")]
    [PublicApiExample(200, """{"changes":[{"id":"7a4c2d10-3e55-4d3a-9b9e-5c1f0d2a8b66","kind":"design","trigger":"import","driftScore":0.2,"changedPaths":["color.brand.primary"],"status":"pending","raisedAt":"2026-01-01T10:00:00Z"}]}""")]
    [ProducesResponseType(typeof(PublicDesignChangesView), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> ListChanges(Guid projectId, [FromQuery] string? kind, CancellationToken ct)
    {
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.View, ct);
        if (access.Failure is { } denied) return PublicRefusal(denied);
        if (!TryKinds(kind, out string[] kinds)) return InvalidRequest("kind must be design or product_map.");

        List<PublicDesignChangeView> changes = [];
        foreach (string wanted in kinds)
            foreach (ProposalResponse proposal in await designSystems.ListProposalsAsync(projectId, wanted, DesignProposalStatus.Pending, ct))
                changes.Add(ToView(proposal, wanted));
        return Ok(new PublicDesignChangesView(changes));
    }

    [RequireScope(ApiScopes.ProjectsWrite)]
    [HttpPost("changes/{changeId:guid}/decision")]
    [PublicOperationId("projects.designSystem.changes.decide")]
    [PublicApiExample(200, """{"id":"7a4c2d10-3e55-4d3a-9b9e-5c1f0d2a8b66","status":"rejected","decidedAt":"2026-01-01T11:00:00Z"}""", Request = """{"decision":"reject","note":"Not on brand"}""")]
    [ProducesResponseType(typeof(PublicDesignChangeDecisionView), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult> Decide(
        Guid projectId, Guid changeId, [FromBody] PublicDecideDesignChangeRequest? request, CancellationToken ct)
    {
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.Edit, ct);
        if (access.Failure is { } denied) return PublicRefusal(denied);
        string decision = request?.Decision?.Trim().ToLowerInvariant() ?? string.Empty;
        if (decision is not ("approve" or "reject"))
            return InvalidRequest("decision must be \"approve\" or \"reject\".");
        if (decision == "approve" && Caller.IsAutomation())
            return PublicError(StatusCodes.Status403Forbidden, HumanApprovalRequiredCode, AssistantDesignSystemTools.AutoApproveRefusalMessage);

        DesignSystemProposalResult result = await designSystems.RejectProposalAsync(
            projectId, changeId, currentUser.UserId, request?.Note ?? DecidedViaApiNote, ct);
        return result.Status switch
        {
            DesignSystemProposalDecisionStatus.Ok when result.Proposal is { } proposal =>
                Ok(new PublicDesignChangeDecisionView(Id(proposal.Id), Camel(proposal.Status), proposal.DecidedAt is { } at ? Utc(at) : null)),
            DesignSystemProposalDecisionStatus.NotPending or DesignSystemProposalDecisionStatus.VersionNotDraft =>
                PublicError(StatusCodes.Status409Conflict, ChangeNotPendingCode, "That design change is no longer pending."),
            DesignSystemProposalDecisionStatus.StaleBase =>
                PublicError(StatusCodes.Status409Conflict, ChangeStaleCode, "That design change is based on an older version."),
            _ => NotFoundError("The design change was not found.")
        };
    }

    [RequireScope(ApiScopes.ProjectsWrite)]
    [HttpPost("drafts")]
    [PublicOperationId("projects.designSystem.save")]
    [PublicApiExample(201, """{"saved":true,"summary":"Save a new draft","versionNumber":3,"state":"draft","alreadyCurrent":false}""", Request = """{"primaryColor":"#ff5a1f","headingFont":"Chakra Petch"}""")]
    [ProducesResponseType(typeof(PublicSaveDesignSystemView), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult> Save(Guid projectId, [FromBody] PublicSaveDesignSystemRequest? request, CancellationToken ct)
    {
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.Edit, ct);
        if (access.Failure is { } denied) return PublicRefusal(denied);
        if (request is null) return InvalidRequest("A body is required.");
        if (runner is null)
            return PublicError(StatusCodes.Status501NotImplemented, "DESIGN_SAVE_UNAVAILABLE", "Saving a design system is not available in this deployment.");

        Dictionary<string, object?> args = new()
        {
            ["primaryColor"] = request.PrimaryColor,
            ["secondaryColor"] = request.SecondaryColor,
            ["backgroundColor"] = request.BackgroundColor,
            ["textColor"] = request.TextColor,
            ["headingFont"] = request.HeadingFont,
            ["bodyFont"] = request.BodyFont,
            ["tagline"] = request.Tagline,
            ["guidanceSummary"] = request.GuidanceSummary,
            ["tone"] = request.Tone,
            ["dos"] = request.Dos,
            ["donts"] = request.Donts,
            ["vocabulary"] = request.Vocabulary,
            ["logoProjectFileIds"] = request.LogoFileIds,
            ["iconProjectFileIds"] = request.IconFileIds,
            ["previewProjectFileIds"] = request.PreviewFileIds
        };
        JsonObject proposal = await runner.InvokeAsync("ProposeSaveDesignSystem", projectId, null, args, ct);
        if (Refused(proposal) is { } proposed) return proposed;
        if (proposal["alreadyCurrent"]?.GetValue<bool>() == true)
            return Ok(new PublicSaveDesignSystemView(false, proposal["summary"]?.ToString() ?? string.Empty, null, null, true));

        args["confirmationToken"] = proposal["confirmationToken"]?.GetValue<string>();
        JsonObject applied = await runner.InvokeAsync("ApplySaveDesignSystem", projectId, null, args, ct);
        if (Refused(applied) is { } refused) return refused;
        return StatusCode(StatusCodes.Status201Created, new PublicSaveDesignSystemView(
            true, applied["summary"]?.ToString() ?? string.Empty, applied["versionNumber"] is JsonValue v && v.TryGetValue(out int n) ? n : null,
            applied["state"]?.ToString() is { } state ? Camel(state) : null, false));
    }

    private ObjectResult? Refused(JsonObject answer) => PublicToolRefusals.From(answer) is { } r
        ? PublicError(r.Status, r.Code, r.Message, r.Extras)
        : null;

    private static bool TryKinds(string? kind, out string[] kinds)
    {
        kinds = [DesignSystemKinds.Design, DesignSystemKinds.ProductMap];
        if (string.IsNullOrWhiteSpace(kind)) return true;
        if (!DesignSystemKinds.IsValid(kind.Trim())) return false;
        kinds = [kind.Trim()];
        return true;
    }

    private PublicDesignChangeView ToView(ProposalResponse p, string kind) => new(
        Id(p.Id), kind, DesignText.Sanitize(p.Trigger, 40) ?? string.Empty, p.DriftScore,
        AssistantDesignSystemTools.ChangedPaths(p.Diff, 10), Camel(p.Status), Utc(p.CreatedAt));

    private async Task<PublicDesignBrandView?> ReadBrandAsync(Guid projectId, CancellationToken ct)
    {
        DesignSystemVersion? current = await designSystems.GetCurrentApprovedAsync(projectId, DesignSystemKinds.Design, ct);
        if (current is null) return null;
        JsonObject? document;
        try
        {
            document = JsonNode.Parse(current.DocumentJson) as JsonObject;
        }
        catch (System.Text.Json.JsonException)
        {
            document = null;
        }

        if (document is null)
            return new PublicDesignBrandView(current.VersionNumber, null, null, null, null, null, null, []);
        return new PublicDesignBrandView(
            current.VersionNumber,
            DesignText.Sanitize(AssistantDesignSystemTools.ColorAt(document, "color.brand.primary"), 40),
            DesignText.Sanitize(AssistantDesignSystemTools.ColorAt(document, "color.brand.secondary"), 40),
            DesignText.Sanitize(AssistantDesignSystemTools.ColorAt(document, "color.background"), 40),
            DesignText.Sanitize(AssistantDesignSystemTools.ColorAt(document, "color.text"), 40),
            DesignText.Sanitize(AssistantDesignSystemTools.FontAt(document, "typography.family.heading"), 80),
            DesignText.Sanitize(AssistantDesignSystemTools.FontAt(document, "typography.family.body"), 80),
            [.. AssistantDesignSystemTools.Taglines(document)]);
    }
}
