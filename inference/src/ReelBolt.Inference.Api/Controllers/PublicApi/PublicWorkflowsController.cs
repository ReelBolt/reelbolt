using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using ReelBolt.Inference.Api.Agents.Tools;
using ReelBolt.Inference.Api.Controllers.Dto;
using ReelBolt.Inference.Api.Controllers.PublicApi.Dto;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.Auth;
using ReelBolt.Inference.Api.Services.Billing;
using ReelBolt.Inference.Api.Services.Telemetry;
using ReelBolt.Inference.Api.Services.PublicApi;
using ReelBolt.Inference.Api.Services.Workflows;
using ReelBolt.Shared.Auth;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Tenancy;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.Apps;

namespace ReelBolt.Inference.Api.Controllers.PublicApi;

/// <summary>
/// <c>/api/public/v1/projects/{projectId}/workflows</c>: Standard workflows only (the hidden composition
/// and snapshot kinds do not exist here, exactly as in the dashboard list). Create applies a template through
/// the dashboard's own provisioning path, so the template's step defaults (egress consent off) are kept.
/// </summary>
[Route("api/public/v1/projects/{projectId:guid}/workflows")]
public sealed class PublicWorkflowsController : PublicResourceControllerBase
{
    private const int MaxNameLength = 200;

    private readonly InferenceApiDbContext _db;
    private readonly ICurrentUser _currentUser;
    private readonly IProjectAccessService _projectAccess;
    private readonly WorkflowTemplateProvisioningService _templates;
    private readonly IProductEventEmitter? _productEvents;
    private readonly AssistantWorkflowPatchTools? _patchTools;
    private readonly IWorkflowEditDiffService? _diffService;
    private readonly IPlanGateService? _planGate;
    private readonly StepProviderOwnershipValidator? _providerOwnership;
    private readonly IWorkflowValidationService? _validation;

    public PublicWorkflowsController(
        InferenceApiDbContext db, ICurrentUser currentUser, IProjectAccessService projectAccess,
        WorkflowTemplateProvisioningService templates, IProductEventEmitter? productEvents = null,
        AssistantWorkflowPatchTools? patchTools = null, IWorkflowEditDiffService? diffService = null,
        IPlanGateService? planGate = null, StepProviderOwnershipValidator? providerOwnership = null,
        IWorkflowValidationService? validation = null)
    {
        _db = db;
        _currentUser = currentUser;
        _projectAccess = projectAccess;
        _templates = templates;
        _productEvents = productEvents;
        _patchTools = patchTools;
        _diffService = diffService;
        _planGate = planGate;
        _providerOwnership = providerOwnership;
        _validation = validation;
    }

    [RequireScope(ApiScopes.WorkflowsRead)]
    [PublicOperationId("workflows.list")]
    [PublicApiExample(200, """{"data":[{"id":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","name":"Example","description":"Example text","templateKey":"example","steps":[{"order":1,"type":"example","name":"Example"}],"appInputs":[{"kind":"example","field":"example","role":"example","label":"example","min":1.5,"max":1.5,"id":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","type":"example","required":true,"options":[],"unit":"example","default":{},"help":"example","example":"example","maxLength":1,"step":1.5}],"costClass":"example","createdAt":"2026-12-06T10:00:00Z","updatedAt":"2026-12-06T10:00:00Z","inputSchema":{}}],"nextCursor":"eyJ2IjoxfQ"}""")]
    [HttpGet]
    [ProducesResponseType(typeof(PublicApiPage<PublicWorkflowView>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> List(Guid projectId, [FromQuery] int? limit, [FromQuery] string? cursor, CancellationToken ct)
    {
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.View, ct);
        if (access.Failure is { } denied) return PublicRefusal(denied);

        int take = PublicApiPagination.NormalizeLimit(limit);
        IQueryable<WorkflowDefinition> query = _db.WorkflowDefinitions.AsNoTracking()
            .Where(w => w.ProjectId == projectId && w.Kind == WorkflowDefinitionKind.Standard);
        if (!string.IsNullOrWhiteSpace(cursor))
        {
            if (!PublicApiPagination.TryDecodeCursor(cursor, out DateTime at, out Guid after))
                return InvalidRequest("The cursor is not valid.");
            query = query.Where(w => w.CreatedAt < at || (w.CreatedAt == at && w.Id.CompareTo(after) < 0));
        }

        List<WorkflowDefinition> rows = await query.Include(w => w.Steps)
            .OrderByDescending(w => w.CreatedAt).ThenByDescending(w => w.Id).Take(take + 1).ToListAsync(ct);
        bool more = rows.Count > take;
        if (more) rows.RemoveAt(rows.Count - 1);
        string? next = more ? PublicApiPagination.EncodeCursor(rows[^1].CreatedAt, rows[^1].Id) : null;

        Dictionary<Guid, AgentType> agentTypes = await AgentTypesAsync(rows, ct);
        return Ok(new PublicApiPage<PublicWorkflowView>([.. rows.Select(w => ToView(w, agentTypes))], next));
    }

    [RequireScope(ApiScopes.WorkflowsRead)]
    [PublicOperationId("workflows.get")]
    [PublicApiExample(200, """{"id":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","name":"Example","description":"Example text","templateKey":"example","steps":[{"order":1,"type":"example","name":"Example"}],"appInputs":[{"kind":"example","field":"example","role":"example","label":"example","min":1.5,"max":1.5,"id":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","type":"example","required":true,"options":[{"value":{},"label":"example"}],"unit":"example","default":{},"help":"example","example":"example","maxLength":1,"step":1.5}],"costClass":"example","createdAt":"2026-12-06T10:00:00Z","updatedAt":"2026-12-06T10:00:00Z","inputSchema":{}}""")]
    [HttpGet("{workflowId:guid}")]
    [ProducesResponseType(typeof(PublicWorkflowView), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> Get(Guid projectId, Guid workflowId, CancellationToken ct)
    {
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.View, ct);
        if (access.Failure is { } denied) return PublicRefusal(denied);

        WorkflowDefinition? workflow = await LoadStandardAsync(projectId, workflowId, ct);
        if (workflow is null) return NotFoundError("The workflow was not found.");
        return Ok(ToView(workflow, await AgentTypesAsync([workflow], ct)));
    }

    [RequireScope(ApiScopes.WorkflowsWrite)]
    [Idempotent]
    [PublicOperationId("workflows.create")]
    [PublicApiExample(201, """{"id":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","name":"Example","description":"Example text","templateKey":"example","steps":[{"order":1,"type":"example","name":"Example"}],"appInputs":[{"kind":"example","field":"example","role":"example","label":"example","min":1.5,"max":1.5,"id":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","type":"example","required":true,"options":[{"value":{},"label":"example"}],"unit":"example","default":{},"help":"example","example":"example","maxLength":1,"step":1.5}],"costClass":"example","createdAt":"2026-12-06T10:00:00Z","updatedAt":"2026-12-06T10:00:00Z","inputSchema":{}}""", Request = """{"templateKey":"example","name":"Example"}""")]
    [HttpPost]
    [ProducesResponseType(typeof(PublicWorkflowView), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult> Create(Guid projectId, [FromBody] PublicCreateWorkflowRequest? request, CancellationToken ct)
    {
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.Edit, ct);
        if (access.Failure is { } denied) return PublicRefusal(denied);
        Project project = access.Project!;

        string templateKey = request?.TemplateKey?.Trim() ?? string.Empty;
        if (templateKey.Length == 0) return InvalidRequest("templateKey is required.");
        if (WorkflowTemplateCatalog.GetByKey(templateKey) is not { } chosen)
            return PublicError(StatusCodes.Status404NotFound, "template_not_found", "No workflow template has that key.");
        string? name = request!.Name?.Trim();
        if (name is { Length: > MaxNameLength }) return InvalidRequest($"name must be at most {MaxNameLength} characters.");

        WorkflowDefinition? workflow;
        try
        {
            workflow = await _templates.CreateFromTemplateAsync(projectId, templateKey, skipIfExists: false, ct);
        }
        catch (InvalidOperationException ex)
        {
            return PublicError(StatusCodes.Status409Conflict, "conflict", ex.Message);
        }

        if (workflow is null)
            return PublicError(StatusCodes.Status409Conflict, "conflict", "Template could not be applied.");

        workflow = await _db.WorkflowDefinitions.Include(w => w.Steps).FirstAsync(w => w.Id == workflow.Id, ct);
        if (!string.IsNullOrEmpty(name))
        {
            workflow.Name = name;
            workflow.UpdatedAt = DateTime.UtcNow;
            await _db.SaveChangesAsync(ct);
        }

        // product-analytics: the template chosen, as the dashboard records it (the catalog's key, never caller text).
        if (_productEvents is not null)
            await _productEvents.AppendAsync(_currentUser.UserId, project.OrganizationId, ProductEventNames.TemplateChosen, chosen.Key, ct);

        return StatusCode(StatusCodes.Status201Created, ToView(workflow, await AgentTypesAsync([workflow], ct)));
    }

    [RequireScope(ApiScopes.WorkflowsWrite)]
    [PublicOperationId("workflows.delete")]
    [HttpDelete("{workflowId:guid}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult> Delete(Guid projectId, Guid workflowId, CancellationToken ct)
    {
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.Edit, ct);
        if (access.Failure is { } denied) return PublicRefusal(denied);

        WorkflowDefinition? workflow = await _db.WorkflowDefinitions.FirstOrDefaultAsync(
            w => w.Id == workflowId && w.ProjectId == projectId && w.Kind == WorkflowDefinitionKind.Standard, ct);
        if (workflow is null) return NotFoundError("The workflow was not found.");

        // Refused while a run is in flight; otherwise every past run is re-pointed to its own snapshot first.
        if (!await new WorkflowStepReplacer(_db).DeleteAsync(workflow, ct))
            return PublicRefusal(Conflict(new { code = WorkflowStepReplacer.RunActiveCode, message = WorkflowStepReplacer.RunActiveMessage }));
        return NoContent();
    }

    [RequireScope(ApiScopes.WorkflowsWrite)]
    [PublicOperationId("workflows.patch")]
    [PublicApiExample(200, """{"workflowId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","workflowName":"example","projectId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","projectName":"example","stepCount":1,"changedSteps":1}""", Request = """{"operations":[{"op":"example","stepOrder":1,"patch":{},"label":"example","field":"example","value":{},"input":{},"id":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","inputId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","mode":"example","template":"example","title":"Example","tagline":"example","order":["example"],"requestTemplate":"example"}]}""")]
    [HttpPatch("{workflowId:guid}")]
    [ProducesResponseType(typeof(PublicWorkflowPatchResultView), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> Patch(Guid projectId, Guid workflowId, [FromBody] PublicPatchWorkflowRequest? request, CancellationToken ct)
    {
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.Edit, ct);
        if (access.Failure is { } denied) return PublicRefusal(denied);
        if (_patchTools is null)
            return PublicError(StatusCodes.Status501NotImplemented, "WORKFLOW_EDITING_DISABLED", "Workflow editing is not available in this deployment.");

        var context = new AssistantToolContext(
            _currentUser.UserId, projectId, workflowId, Initiator: ExecutionInitiator.Api);
        AssistantWorkflowPatchTools.WorkflowWriteResult result = await _patchTools.PatchAsync(
            context, workflowId, request?.Operations ?? [], ct);
        return WorkflowWrite(result);
    }

    [RequireScope(ApiScopes.WorkflowsWrite)]
    [PublicOperationId("workflows.clone")]
    [PublicApiExample(201, """{"workflowId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","workflowName":"example","projectId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","projectName":"example","stepCount":1,"clonedFromWorkflowId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","footageSharingPermissionTurnedOff":true}""", Request = """{"name":"Example","targetProjectId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23"}""")]
    [HttpPost("{workflowId:guid}/clone")]
    [ProducesResponseType(typeof(PublicWorkflowCloneResultView), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> Clone(Guid projectId, Guid workflowId, [FromBody] PublicCloneWorkflowRequest? request, CancellationToken ct)
    {
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.View, ct);
        if (access.Failure is { } denied) return PublicRefusal(denied);
        if (_patchTools is null)
            return PublicError(StatusCodes.Status501NotImplemented, "WORKFLOW_EDITING_DISABLED", "Workflow editing is not available in this deployment.");

        var context = new AssistantToolContext(
            _currentUser.UserId, projectId, workflowId, Initiator: ExecutionInitiator.Api);
        AssistantWorkflowPatchTools.WorkflowWriteResult result = await _patchTools.CloneAsync(
            context, workflowId, request?.Name, request?.TargetProjectId, ct);
        if (!result.Ok) return WorkflowWrite(result);
        return StatusCode(StatusCodes.Status201Created, result.Result);
    }

    [RequireScope(ApiScopes.WorkflowsRead)]
    [PublicOperationId("workflows.validateStored")]
    [PublicApiExample(200, """{"valid":true,"errors":["example"]}""", Request = """{"steps":[{"agentDefinitionId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","stepOrder":1,"edgeConditionJson":"example","label":"example","stepType":"example","conditionExpression":"example","loopSourceExpression":"example","loopTargetStepOrder":1,"maxIterations":1,"minScore":1,"inputMappingJson":"example","agentInputContextMode":"example","selectedPriorStepOrdersJson":"example","trueBranchStepOrder":"example","falseBranchStepOrder":"example","parallelAgentIdsJson":"example","extractConfigJson":"example","videoAnalyzeConfigJson":"example","videoCompileConfigJson":"example","editRoomConfigJson":"example","graphicsRoomConfigJson":"example","colorGradeRoomConfigJson":"example","conditionalConfigJson":"example","reviewLoopConfigJson":"example","cacheMode":"example","videoGenerateConfigJson":"example","voiceoverConfigJson":"example","thumbnailGenerateConfigJson":"example","dailiesRoomConfigJson":"example","timelineRenderConfigJson":"example","designSystemConfigJson":"example","continueCompositionJson":"example","registerOutputAsProjectFile":true,"extractFrameConfigJson":"example","audioGenerateConfigJson":"example","pinInsertConfigJson":"example","audioCleanupConfigJson":"example","videoEnhanceConfigJson":"example","imageGenerateConfigJson":"example","teamConfigJson":"example"}]}""")]
    [HttpPost("{workflowId:guid}/validate")]
    [ProducesResponseType(typeof(PublicWorkflowValidationView), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> Validate(Guid projectId, Guid workflowId, [FromBody] PublicValidateWorkflowRequest? request, CancellationToken ct)
    {
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.View, ct);
        if (access.Failure is { } denied) return PublicRefusal(denied);
        if (_diffService is null)
            return PublicError(StatusCodes.Status501NotImplemented, "WORKFLOW_VALIDATION_DISABLED", "Workflow validation is not available in this deployment.");

        Project project = access.Project!;
        WorkflowDefinition? workflow = await LoadStandardAsync(projectId, workflowId, ct);
        if (workflow is null) return NotFoundError("The workflow was not found.");

        if (request?.Steps is { Count: > MaxValidatedSteps })
            return TooManySteps();

        IReadOnlyList<CreateWorkflowStepRequest> steps = request?.Steps is { Count: > 0 }
            ? request.Steps
            : [.. workflow.Steps.OrderBy(s => s.StepOrder).Select(AssistantStepShapes.FromStep)];

        WorkflowValidationResult result = _diffService.ValidateProposedSteps(project.Id, steps);
        List<string> errors = [.. result.Errors];
        if (_providerOwnership is not null)
            errors.AddRange(await _providerOwnership.ValidateAsync(project.OrganizationId, project.Id, steps, ct));
        if (_planGate is not null && await _planGate.CheckStepsAsync(project.OrganizationId, steps, ct) is { } refused)
            errors.Add(refused.ToString());

        return Ok(new PublicWorkflowValidationView(result.Valid && errors.Count == result.Errors.Count, errors));
    }

    [RequireScope(ApiScopes.WorkflowsRead)]
    [PublicOperationId("workflows.validate")]
    [PublicApiExample(200, """{"valid":true,"errors":["example"],"findings":[{"ruleId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","severity":"example","stepOrder":1,"message":"Example text","messageKey":"Example text","args":{"key":"example"},"fix":{"kind":"example","label":"example","labelId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","args":{"key":"example"},"patchId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23"}}],"needsBeforeRunning":[{"ruleId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","severity":"example","stepOrder":1,"message":"Example text","messageKey":"Example text","args":{"key":"example"},"fix":{"kind":"example","label":"example","labelId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","args":{"key":"example"},"patchId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23"}}]}""", Request = """{"steps":[{"agentDefinitionId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","stepOrder":1,"edgeConditionJson":"example","label":"example","stepType":"example","conditionExpression":"example","loopSourceExpression":"example","loopTargetStepOrder":1,"maxIterations":1,"minScore":1,"inputMappingJson":"example","agentInputContextMode":"example","selectedPriorStepOrdersJson":"example","trueBranchStepOrder":"example","falseBranchStepOrder":"example","parallelAgentIdsJson":"example","extractConfigJson":"example","videoAnalyzeConfigJson":"example","videoCompileConfigJson":"example","editRoomConfigJson":"example","graphicsRoomConfigJson":"example","colorGradeRoomConfigJson":"example","conditionalConfigJson":"example","reviewLoopConfigJson":"example","cacheMode":"example","videoGenerateConfigJson":"example","voiceoverConfigJson":"example","thumbnailGenerateConfigJson":"example","dailiesRoomConfigJson":"example","timelineRenderConfigJson":"example","designSystemConfigJson":"example","continueCompositionJson":"example","registerOutputAsProjectFile":true,"extractFrameConfigJson":"example","audioGenerateConfigJson":"example","pinInsertConfigJson":"example","audioCleanupConfigJson":"example","videoEnhanceConfigJson":"example","imageGenerateConfigJson":"example","teamConfigJson":"example"}],"brief":{},"appManifest":{}}""")]
    [HttpPost("validate")]
    [ProducesResponseType(typeof(WorkflowValidationReport), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> ValidateDraft(Guid projectId, [FromBody] PublicValidateWorkflowDraftRequest? request, CancellationToken ct)
    {
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.View, ct);
        if (access.Failure is { } denied) return PublicRefusal(denied);
        if (_validation is null)
            return PublicError(StatusCodes.Status501NotImplemented, "WORKFLOW_VALIDATION_DISABLED", "Workflow validation is not available in this deployment.");
        if (request?.Steps is not { Count: > 0 })
            return InvalidRequest("steps is required.");
        if (request.Steps.Count > MaxValidatedSteps)
            return TooManySteps();

        WorkflowValidationCall call = await _validation.ValidateAsync(
            access.Project!, request.Steps, request.Brief, request.AppManifest, ct);
        if (!call.Ok) return InvalidRequest(call.Error ?? "The draft could not be validated.");
        return Ok(call.Report);
    }

    public const int MaxValidatedSteps = 200;

    private ObjectResult TooManySteps() =>
        PublicError(StatusCodes.Status400BadRequest, "too_many_steps", $"A validation request carries at most {MaxValidatedSteps} steps.");

    private ActionResult WorkflowWrite(AssistantWorkflowPatchTools.WorkflowWriteResult result)
    {
        if (result.Ok) return Ok(result.Result);

        string message = "The workflow change was refused.";
        JsonElement? errors = null;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(result.ErrorJson ?? "{}");
            if (doc.RootElement.TryGetProperty("error", out JsonElement error) && error.ValueKind == JsonValueKind.String)
                message = error.GetString() ?? message;
            if (doc.RootElement.TryGetProperty("errors", out JsonElement list))
                errors = JsonDocument.Parse(PublicWording.Neutral(list.GetRawText())).RootElement.Clone();
        }
        catch (JsonException)
        {
        }

        message = PublicWording.Neutral(message);
        if (message.Contains("not found", StringComparison.OrdinalIgnoreCase))
            return NotFoundError(message);
        object? extras = errors is { } e ? new { errors = e } : null;
        return PublicError(StatusCodes.Status400BadRequest, "workflow_refused", message, extras);
    }

    private Task<WorkflowDefinition?> LoadStandardAsync(Guid projectId, Guid workflowId, CancellationToken ct) =>
        _db.WorkflowDefinitions.AsNoTracking().Include(w => w.Steps)
            .FirstOrDefaultAsync(w => w.Id == workflowId && w.ProjectId == projectId && w.Kind == WorkflowDefinitionKind.Standard, ct);

    private async Task<Dictionary<Guid, AgentType>> AgentTypesAsync(IEnumerable<WorkflowDefinition> workflows, CancellationToken ct)
    {
        Guid[] ids = [.. workflows.SelectMany(w => w.Steps.Select(s => s.AgentDefinitionId)).Distinct()];
        return await _db.AgentDefinitions.AsNoTracking().Where(a => ids.Contains(a.Id)).ToDictionaryAsync(a => a.Id, a => a.AgentType, ct);
    }

    private static PublicWorkflowView ToView(WorkflowDefinition w, IReadOnlyDictionary<Guid, AgentType> agentTypes)
    {
        List<WorkflowStep> steps = [.. w.Steps.OrderBy(s => s.StepOrder)];
        IReadOnlyList<AppStepFacts> facts = [.. steps.Select(s => AppStepFacts.FromStep(
            s, agentTypes.TryGetValue(s.AgentDefinitionId, out AgentType t) ? t : null))];
        AppManifest manifest = AppManifestDeriver.Effective(
            AppManifestDeriver.UpgradeStored(AppManifestJson.TryParse(w.AppManifestJson), w.TemplateKey),
            facts, w.RequiresUserInput, w.Name, null);
        // The permission to send media is one of the app's fields wherever a step sends something (docs/public-api.md).
        manifest = MediaEgressPermission.WithField(manifest, [.. steps.Select(AppBindingStep.From)])!;

        return new PublicWorkflowView(
            Id(w.Id), w.Name, manifest.Tagline, w.TemplateKey,
            [.. steps.Select(s => new PublicWorkflowStepView(
                s.StepOrder, Camel(s.StepType.ToString()), string.IsNullOrWhiteSpace(s.Label) ? Camel(s.StepType.ToString()) : s.Label))],
            [.. (manifest.Inputs ?? []).Select(i => new PublicAppInputView(
                i.Kind, i.Field, i.Role, i.Label, i.Min, i.Max, i.Id, i.Type, i.Required,
                i.Options is { Count: > 0 } o ? [.. o.Select(x => new PublicAppInputOptionView(x.Value, x.Label))] : null, i.Unit,
                i.Default, i.Help, i.Example, i.MaxLength, i.Step))],
            AppCostClass.Derive(facts), Utc(w.CreatedAt), Utc(w.UpdatedAt),
            PublicAppInputSchema.Build(manifest, AppBindingAnalysis.Analyze(manifest, [.. steps.Select(AppBindingStep.From)])));
    }
}
