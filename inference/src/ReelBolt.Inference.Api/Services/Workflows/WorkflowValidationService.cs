using System.Text.Json;
using ReelBolt.Inference.Api.Agents.Tools;
using ReelBolt.Inference.Api.Controllers.Dto;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.Billing;
using ReelBolt.Inference.Api.Services.Briefs;
using ReelBolt.Shared.Briefs;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Workflows.Apps;
using ReelBolt.Shared.Workflows.Lint;

namespace ReelBolt.Inference.Api.Services.Workflows;

/// <summary>The assistant's <c>ValidateWorkflow</c> answer: workflow errors, findings and project-state needs.</summary>
public sealed record WorkflowValidationReport(
    bool Valid,
    IReadOnlyList<string> Errors,
    IReadOnlyList<LintFindingResponse> Findings,
    IReadOnlyList<LintFindingResponse> NeedsBeforeRunning);

/// <summary>Either the report, or the reason the draft could not be parsed.</summary>
public sealed record WorkflowValidationCall(bool Ok, string? Error, WorkflowValidationReport? Report)
{
    public static WorkflowValidationCall Failed(string error) => new(false, error, null);
    public static WorkflowValidationCall Succeeded(WorkflowValidationReport report) => new(true, null, report);
}

/// <summary>The one draft-workflow validation, shared by the assistant's <c>ValidateWorkflow</c> and the public route.</summary>
public interface IWorkflowValidationService
{
    Task<WorkflowValidationCall> ValidateAsync(
        Project project, IReadOnlyList<CreateWorkflowStepRequest> steps, JsonElement? briefJson,
        JsonElement? appManifestJson, CancellationToken ct);
}

/// <summary>
/// Runs exactly what <c>ValidateWorkflow</c> ran before the extraction: the save diff's errors, the plan
/// gate, the app-input checks and the pre-run linter, with project-state findings reported apart from the
/// workflow's own. Advisory lint infrastructure never turns a structural pass into a failure.
/// </summary>
public sealed class WorkflowValidationService(
    InferenceApiDbContext db, IWorkflowEditDiffService diffService, IPlanGateService? planGate = null,
    IWorkflowLinter? linter = null) : IWorkflowValidationService
{
    public async Task<WorkflowValidationCall> ValidateAsync(
        Project project, IReadOnlyList<CreateWorkflowStepRequest> steps, JsonElement? briefJson,
        JsonElement? appManifestJson, CancellationToken ct)
    {
        AppManifest? manifest = AssistantAppInputs.ParseManifest(appManifestJson, out string? manifestError);
        if (manifestError is not null)
            return WorkflowValidationCall.Failed(manifestError);

        (RunBrief? brief, string? briefError) = RunBriefValidator.ParseJson(briefJson);
        if (briefError is null && brief is not null)
            briefError = RunBriefValidator.Validate(brief);
        if (briefError is not null)
            return WorkflowValidationCall.Failed(briefError);

        WorkflowValidationResult result = diffService.ValidateProposedSteps(project.Id, steps);
        List<string> errors = [.. result.Errors];
        if (planGate is not null && await planGate.CheckStepsAsync(project.OrganizationId, steps, CancellationToken.None) is { } refused)
            errors.Add(refused.ToString());
        errors.AddRange(await AppInputSaveErrorsAsync(steps, manifest, null, ct));

        WorkflowLintReport? report = await AssistantLintRefusal.LintDraftAsync(linter, db, project, steps, brief, ct, manifest);
        List<LintFinding> all = report is null ? [] : [.. report.Findings];
        List<LintFinding> needs = [.. all.Where(f => f.Severity == LintSeverity.Error && AssistantLintPolicy.ProjectStateRules.Contains(f.RuleId))];
        List<LintFinding> findings = [.. all.Except(needs)];
        bool valid = result.Valid && errors.Count == result.Errors.Count && !findings.Any(f => f.Severity == LintSeverity.Error);
        return WorkflowValidationCall.Succeeded(new WorkflowValidationReport(
            valid, errors,
            [.. findings.Select(LintFindingResponse.ForAssistant)],
            [.. needs.Select(LintFindingResponse.ForAssistant)]));
    }

    private async Task<List<string>> AppInputSaveErrorsAsync(
        IReadOnlyList<CreateWorkflowStepRequest> steps, AppManifest? supplied, string? storedManifestJson, CancellationToken ct)
    {
        List<string> errors = [.. StepConfigSaveValidator.ValidateAppInputBindings(steps)];
        (_, IReadOnlyList<string> manifestErrors) = WorkflowAppSupport.CheckForSave(
            supplied, storedManifestJson, await WorkflowAppSupport.FactsForRequestAsync(db, steps, ct), StepConfigSaveValidator.BindingStepsOf(steps));
        errors.AddRange(manifestErrors);
        return errors;
    }
}
