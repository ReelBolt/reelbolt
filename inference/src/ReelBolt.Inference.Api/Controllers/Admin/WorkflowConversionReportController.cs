using System.Reflection;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Shared.Auth;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Workflows.Apps;

namespace ReelBolt.Inference.Api.Controllers.Admin;

/// <summary>One saved workflow's verdict. Ids and words only: no config, no prompt, no tenant content.</summary>
public sealed record WorkflowConversionReportItem(Guid WorkflowDefinitionId, string Status, IReadOnlyList<StepConversionFinding> Findings);

/// <summary>The report: how many workflows make a film outside the run timeline, how many convert, and the listing.</summary>
public sealed record WorkflowConversionReportResponse(int Workflows, int Convertible, int Blocked, int AlreadyConverted, IReadOnlyList<WorkflowConversionReportItem> Items);

/// <summary>Convert these workflows. <c>Confirm</c> false (the default) is a dry run that writes nothing.</summary>
public sealed record ApplyWorkflowConversionRequest(IReadOnlyList<Guid> WorkflowIds, bool Confirm = false);

/// <summary>What happened to one requested workflow: <c>dry-run</c>, <c>converted</c>, <c>refused</c> or <c>not-found</c>.</summary>
public sealed record WorkflowConversionOutcome(Guid WorkflowDefinitionId, string Outcome, string? Reason, Guid? NewWorkflowDefinitionId, string? Status, IReadOnlyList<StepConversionFinding> Findings, string? Code = null);

public sealed record ApplyWorkflowConversionResponse(bool DryRun, IReadOnlyList<WorkflowConversionOutcome> Outcomes);

/// <summary>
/// Platform-admin tooling for the new engine (<see cref="NewEngine"/>). The report says, for every saved workflow that makes a film outside the run
/// timeline, whether the new engine can make it and, if not, which steps stop it, each with a code. The apply path writes a NEW workflow definition
/// (the original is never edited or deleted) and records it in <c>admin_audit_events</c>. It is a dry run unless <c>confirm</c> is true.
/// Both answer 404 while <c>ENGINE_TIMELINE_RENDER_ENABLED</c> is off. Routed under <c>/api/v1/platform</c>.
/// The copy is named "... (new engine)" and keeps its source's recipe key. It is made to be used with the switch on: once the switch is turned
/// off again, a run of the copy is refused at start with <see cref="NewEngine.OffCode"/>. A source is converted once: a second confirmed apply
/// is refused with <see cref="AlreadyConvertedCode"/>, naming the copy the audit row links to.
/// </summary>
[ApiController]
[Route("api/v1/platform/workflow-conversion")]
[Authorize]
public class WorkflowConversionReportController(InferenceApiDbContext db, ICurrentUser currentUser, IConfiguration configuration) : ControllerBase
{
    public const string AuditAction = "workflow.convert_new_engine";
    public const string AlreadyConvertedCode = "ALREADY_CONVERTED";
    private const int MaxApplyBatch = 50;
    private const string NameSuffix = " (new engine)";

    [HttpGet("report")]
    public async Task<ActionResult<WorkflowConversionReportResponse>> Report(CancellationToken ct)
    {
        if (!NewEngine.IsEnabled(configuration)) return NotFound();
        if (!currentUser.IsPlatformAdmin) return Forbid();

        List<WorkflowDefinition> workflows = await db.WorkflowDefinitions.IgnoreQueryFilters().AsNoTracking()
            .Where(w => w.Kind == WorkflowDefinitionKind.Standard && db.WorkflowSteps.IgnoreQueryFilters().Any(s => s.WorkflowDefinitionId == w.Id && s.StepType == StepType.VideoCompile))
            .ToListAsync(ct);
        List<Guid> ids = [.. workflows.Select(w => w.Id)];
        ILookup<Guid, WorkflowStep> steps = (await db.WorkflowSteps.IgnoreQueryFilters().AsNoTracking()
            .Where(s => ids.Contains(s.WorkflowDefinitionId)).ToListAsync(ct)).ToLookup(s => s.WorkflowDefinitionId);

        List<WorkflowConversionReportItem> items = [];
        foreach (WorkflowDefinition w in workflows)
        {
            List<WorkflowStep> workflowSteps = [.. steps[w.Id]];
            IReadOnlyDictionary<Guid, AgentType> agentTypes = await ReelBolt.Inference.Api.Services.Workflows.NewEngineStartCheck.AgentTypesAsync(db, workflowSteps, ct, ignoreQueryFilters: true);
            SavedWorkflowConversionReport report = SavedWorkflowConverter.Analyze(w.TemplateKey, workflowSteps, agentTypes);
            items.Add(new(w.Id, report.Status.ToString(), report.Findings));
        }

        return new WorkflowConversionReportResponse(
            items.Count,
            items.Count(i => i.Status == nameof(SavedWorkflowConversionStatus.Convertible)),
            items.Count(i => i.Status == nameof(SavedWorkflowConversionStatus.Blocked)),
            items.Count(i => i.Status == nameof(SavedWorkflowConversionStatus.AlreadyConverted)),
            items);
    }

    /// <summary>Dry run unless <c>confirm</c>: converts each listed workflow into a new definition. Refuses what the report blocks.</summary>
    [HttpPost("apply")]
    public async Task<ActionResult<ApplyWorkflowConversionResponse>> Apply(ApplyWorkflowConversionRequest request, CancellationToken ct)
    {
        if (!NewEngine.IsEnabled(configuration)) return NotFound();
        if (!currentUser.IsPlatformAdmin) return Forbid();
        if (request.WorkflowIds is not { Count: > 0 } ids)
            return BadRequest(new { message = "workflowIds must list at least one workflow." });
        if (ids.Count > MaxApplyBatch)
            return BadRequest(new { message = $"workflowIds is at most {MaxApplyBatch} per call." });

        Guid renderAgentId = await db.AgentDefinitions.AsNoTracking()
            .Where(a => a.IsBuiltIn && a.AgentType == AgentType.VideoTransform).Select(a => a.Id).FirstOrDefaultAsync(ct);
        List<WorkflowConversionOutcome> outcomes = [];
        foreach (Guid id in ids.Distinct())
            outcomes.Add(await ApplyOneAsync(id, request.Confirm, renderAgentId, ct));
        return new ApplyWorkflowConversionResponse(!request.Confirm, outcomes);
    }

    private async Task<WorkflowConversionOutcome> ApplyOneAsync(Guid id, bool confirm, Guid renderAgentId, CancellationToken ct)
    {
        WorkflowDefinition? source = await db.WorkflowDefinitions.IgnoreQueryFilters().AsNoTracking().FirstOrDefaultAsync(w => w.Id == id && w.Kind == WorkflowDefinitionKind.Standard, ct);
        if (source is null)
            return new(id, "not-found", "No such workflow.", null, null, []);

        // A confirmed apply is serialized per source: the lock is held until the transaction ends, so two applies of one source cannot both pass the check below.
        await using Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction? transaction = confirm && db.Database.IsNpgsql()
            ? await db.Database.BeginTransactionAsync(ct)
            : null;
        if (transaction is not null)
        {
            string lockKey = "workflow-convert:" + id.ToString("D");
            await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtext({lockKey}))", ct);
        }

        if (await ExistingCopyAsync(id, ct) is { } existing)
            return new(id, "refused", $"{AlreadyConvertedCode}: this workflow was converted into {existing}.", existing, nameof(SavedWorkflowConversionStatus.AlreadyConverted), [], AlreadyConvertedCode);

        List<WorkflowStep> steps = await db.WorkflowSteps.IgnoreQueryFilters().AsNoTracking()
            .Where(s => s.WorkflowDefinitionId == id).OrderBy(s => s.StepOrder).ToListAsync(ct);
        IReadOnlyDictionary<Guid, AgentType> agentTypes = await ReelBolt.Inference.Api.Services.Workflows.NewEngineStartCheck.AgentTypesAsync(db, steps, ct, ignoreQueryFilters: true);
        SavedWorkflowConversionReport report = SavedWorkflowConverter.Analyze(source.TemplateKey, [.. steps], agentTypes);
        string status = report.Status.ToString();
        if (report.Status != SavedWorkflowConversionStatus.Convertible)
            return new(id, "refused", $"The report says {status}; only a convertible workflow is converted.", null, status, report.Findings);
        if (!confirm)
            return new(id, "dry-run", null, null, status, report.Findings);
        if (renderAgentId == Guid.Empty)
            return new(id, "refused", "The render agent is not available.", null, status, report.Findings);

        Guid newId = Guid.NewGuid();
        DateTime now = DateTime.UtcNow;
        List<WorkflowStep> copies = [.. steps.Select(s => CopyStep(s, newId))];
        SavedWorkflowConverter.Convert(source.TemplateKey, copies, renderAgentId, agentTypes);
        db.WorkflowDefinitions.Add(new WorkflowDefinition
        {
            Id = newId,
            Name = source.Name + NameSuffix,
            ProjectId = source.ProjectId,
            CreatedAt = now,
            UpdatedAt = now,
            RequiresUserInput = source.RequiresUserInput,
            Kind = source.Kind,
            TemplateKey = source.TemplateKey,
            AppManifestJson = source.AppManifestJson,
            CreatedVia = source.CreatedVia,
        });
        db.WorkflowSteps.AddRange(copies);
        db.AdminAuditEvents.Add(new AdminAuditEvent
        {
            Id = Guid.NewGuid(),
            ActorUserId = currentUser.UserId,
            Action = AuditAction,
            ChangedFields = JsonSerializer.Serialize(new { sourceWorkflowId = id, newWorkflowId = newId, status }),
            ClientIp = HttpContext?.Connection.RemoteIpAddress?.ToString(),
            UserAgent = Truncate(Request?.Headers.UserAgent.ToString(), 512),
            CreatedAt = now,
        });
        await db.SaveChangesAsync(ct);
        if (transaction is not null)
            await transaction.CommitAsync(ct);
        return new(id, "converted", null, newId, status, report.Findings);
    }

    /// <summary>The copy an earlier apply of this source made, if it still exists. A copy that has since been deleted does not block a new conversion.</summary>
    private async Task<Guid?> ExistingCopyAsync(Guid sourceId, CancellationToken ct)
    {
        string idText = sourceId.ToString("D");
        List<string> rows = db.Database.IsNpgsql()
            ? await db.Database.SqlQuery<string>(
                $"SELECT changed_fields::text AS \"Value\" FROM admin_audit_events WHERE action = {AuditAction} AND changed_fields->>'sourceWorkflowId' = {idText} ORDER BY created_at DESC")
                .ToListAsync(ct)
            : [.. (await db.AdminAuditEvents.AsNoTracking().Where(e => e.Action == AuditAction && e.ChangedFields != null).Select(e => e.ChangedFields!).ToListAsync(ct))
                .Where(r => r.Contains(idText, StringComparison.OrdinalIgnoreCase))];
        foreach (string row in rows)
        {
            using JsonDocument doc = JsonDocument.Parse(row);
            if (doc.RootElement.TryGetProperty("sourceWorkflowId", out JsonElement src) && src.GetGuid() == sourceId
                && doc.RootElement.TryGetProperty("newWorkflowId", out JsonElement copy)
                && await db.WorkflowDefinitions.IgnoreQueryFilters().AsNoTracking().AnyAsync(w => w.Id == copy.GetGuid(), ct))
                return copy.GetGuid();
        }

        return null;
    }

    /// <summary>A copy of the step in the new workflow: every scalar column is carried, the original is not touched.</summary>
    private static WorkflowStep CopyStep(WorkflowStep old, Guid newWorkflowId)
    {
        WorkflowStep copy = new();
        foreach (PropertyInfo p in typeof(WorkflowStep).GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (!p.CanRead || !p.CanWrite || (p.PropertyType.IsClass && p.PropertyType != typeof(string)))
                continue;
            p.SetValue(copy, p.GetValue(old));
        }

        copy.Id = Guid.NewGuid();
        copy.WorkflowDefinitionId = newWorkflowId;
        return copy;
    }

    private static string? Truncate(string? value, int max) =>
        string.IsNullOrEmpty(value) ? null : value.Length <= max ? value : value[..max];
}
