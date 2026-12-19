using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using ReelBolt.Engine.Agentic;
using ReelBolt.Engine.Local;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Editing.Proposals;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.Shared.Workflows.RunTimeline.Tools;

namespace ReelBolt.Engine.Host.Local;

/// <summary><c>reelbolt-engine mcp --root &lt;dir&gt; [--project &lt;guid|name&gt;]</c>: the local timeline tools over stdio.</summary>
public static class McpCommand
{
    public static async Task<int> RunAsync(string[] args, CancellationToken stop)
    {
        var log = Console.Error;
        Console.SetOut(log);
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "ReelBolt");
        string? project = null;
        HashSet<string> seen = new(StringComparer.Ordinal);
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--root" when i + 1 < args.Length:
                    if (!seen.Add("--root"))
                    {
                        await log.WriteLineAsync("usage: reelbolt-engine mcp [--root <dir>] [--project <guid|name>]").ConfigureAwait(false);
                        return 2;
                    }

                    root = args[++i];
                    break;
                case "--project" when i + 1 < args.Length:
                    if (!seen.Add("--project"))
                    {
                        await log.WriteLineAsync("usage: reelbolt-engine mcp [--root <dir>] [--project <guid|name>]").ConfigureAwait(false);
                        return 2;
                    }

                    project = args[++i];
                    break;
                default:
                    await log.WriteLineAsync("usage: reelbolt-engine mcp [--root <dir>] [--project <guid|name>]").ConfigureAwait(false);
                    return 2;
            }
        }

        Directory.CreateDirectory(root);
        LocalMcpService service;
        try
        {
            service = LocalMcpService.Open(root, project);
        }
        catch (LocalProjectBindingException ex)
        {
            await log.WriteLineAsync($"mcp: {ex.Message}").ConfigureAwait(false);
            return 2;
        }

        var builder = Microsoft.Extensions.Hosting.Host.CreateApplicationBuilder(args);
        builder.Logging.ClearProviders();
        builder.Services.AddMcpServer()
            .WithStdioServerTransport()
            .WithTools(service.Tools);
        using IHost host = builder.Build();
        await host.RunAsync(stop).ConfigureAwait(false);
        return 0;
    }
}

/// <summary>Thrown when <c>--project</c> names a project that is not in the store.</summary>
public sealed class LocalProjectBindingException(string message) : Exception(message);

/// <summary>One bound project per process, chosen from <c>--project</c>, the only project, the call's timeline, the newest timeline or the newest project.</summary>
public sealed class LocalProjectBinder(LocalStore store, TimelineStore timelines, Guid? fixedProject)
{
    private readonly object _lock = new();
    private Guid? _bound = fixedProject;

    public Guid? Bound
    {
        get { lock (_lock) return _bound; }
    }

    public Guid? Resolve(IReadOnlyDictionary<string, JsonElement>? arguments)
    {
        lock (_lock)
        {
            if (_bound is { } bound)
                return bound;

            if (arguments is not null
                && arguments.TryGetValue(TimelineToolNames.TimelineArgument, out JsonElement timelineId)
                && timelineId.ValueKind == JsonValueKind.String
                && Guid.TryParse(timelineId.GetString(), out Guid parsed)
                && timelines.FindById(parsed) is { } named)
            {
                _bound = named.ProjectId;
                return _bound;
            }

            if (NewestTimelineProject() is { } fromTimeline)
            {
                _bound = fromTimeline;
                return _bound;
            }

            _bound = store.ListProjects().OrderByDescending(p => p.CreatedAt).FirstOrDefault()?.Id;
            return _bound;
        }
    }

    private Guid? NewestTimelineProject()
    {
        Guid? project = null;
        DateTimeOffset newest = DateTimeOffset.MinValue;
        foreach (ProjectRecord candidate in store.ListProjects())
        {
            foreach (TimelineSummary timeline in timelines.List(candidate.Id))
            {
                if (project is null || timeline.UpdatedAt > newest)
                {
                    newest = timeline.UpdatedAt;
                    project = candidate.Id;
                }
            }
        }

        return project;
    }
}

/// <summary>The one local tool layer: builds the catalog's stdio tools and runs them against the local store.</summary>
public sealed class LocalMcpService
{
    public const string Agent = "Claude";

    public static readonly Guid LocalUser = Guid.Parse("00000000-0000-4000-8000-00000000a17e");

    private static readonly Guid LocalOrganization = Guid.Empty;

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private static readonly JsonSerializerOptions StagedJson = TimelineStagedSet.StagedJson;

    private static readonly TimelineAgentTools AgentTools = new();

    private readonly LocalStore _store;
    private readonly TimelineStore _timelines;
    private readonly SqliteTimelineToolStore _toolStore;
    private readonly AnalysisReader _reader;
    private readonly FootageViews _views;
    private readonly LocalProjectBinder _binder;
    private readonly TimelineToolRunner _runner;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private LocalMcpService(
        LocalStore store, TimelineStore timelines, SqliteTimelineToolStore toolStore, AnalysisReader reader,
        FootageViews views, LocalProjectBinder binder)
    {
        _store = store;
        _timelines = timelines;
        _toolStore = toolStore;
        _reader = reader;
        _views = views;
        _binder = binder;
        _runner = new TimelineToolRunner(toolStore, new TimelineToolDelegates(
            CompileAsync: (projectId, batches, document, view, fps, aliases, ct) =>
            {
                (List<TimelineProposalGroup> groups, List<string> rejected) = TimelineActionCompile.Compile(batches, document, view, fps, hosted: null);
                return Task.FromResult(((IReadOnlyList<TimelineProposalGroup>)groups, rejected));
            },
            PrepareAnchorViewAsync: (projectId, document, view, actions, ct) =>
                Task.FromResult((view, new Dictionary<string, string>(StringComparer.Ordinal))),
            ReconcileAsync: (projectId, document, ct) => Task.FromResult(document),
            ValidateAsync: (projectId, document, ct) =>
                Task.FromResult(TimelineDocuments.Violations(timelines, projectId, document.Id, document)),
            UnplacedAnchorsAsync: (projectId, document, ct) => Task.FromResult(new JsonArray())));
    }

    public LocalProjectBinder Binder => _binder;

    internal AnalysisReader Analysis => _reader;

    public IReadOnlyList<McpServerTool> Tools => LocalMcpTools.Build(this);

    public static LocalMcpService Open(string root, string? project = null, bool? screeningEnabled = null)
    {
        var store = new LocalStore(root);
        var timelines = new TimelineStore(store);
        var toolStore = new SqliteTimelineToolStore(store, timelines);
        Func<string, string> versionOf = ReelBolt.Engine.Local.Bridge.MediaAnalysisFootagePasses.VersionOfKind;
        var binder = new LocalProjectBinder(store, timelines, ResolveFixedProject(store, project));
        return new LocalMcpService(store, timelines, toolStore, new AnalysisReader(store, versionOf) { ScreeningEnabled = screeningEnabled ?? ReelBolt.Shared.Analysis.ScreeningOptions.EnabledInEnvironment() }, new FootageViews(store, versionOf), binder);
    }

    private static Guid? ResolveFixedProject(LocalStore store, string? project)
    {
        if (project is null)
            return null;

        IReadOnlyList<ProjectRecord> projects = store.ListProjects();
        if (Guid.TryParse(project, out Guid byId) && projects.FirstOrDefault(p => p.Id == byId) is { } byGuid)
            return byGuid.Id;
        List<ProjectRecord> exact = [.. projects.Where(p => string.Equals(p.Name, project, StringComparison.Ordinal))];
        if (exact.Count == 1)
            return exact[0].Id;
        List<ProjectRecord> named = [.. projects.Where(p => string.Equals(p.Name, project, StringComparison.OrdinalIgnoreCase))];
        if (named.Count == 1)
            return named[0].Id;
        if (named.Count > 1)
            throw new LocalProjectBindingException($"more than one project is named '{project}'; pass its id");
        throw new LocalProjectBindingException($"no project matches '{project}'");
    }

    public async Task<string> InvokeAsync(string name, IReadOnlyDictionary<string, JsonElement>? arguments, CancellationToken ct)
    {
        if (LocalTimelineToolCatalog.IsHostedOnly(name))
            return LocalTimelineToolCatalog.Unavailable(name);

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return name switch
            {
                TimelineToolNames.ApplySilenceTrim => LocalTimelineToolCatalog.Unavailable(name),
                TimelineToolNames.GetMediaAnalysis => ReadAnalysis(arguments),
                TimelineToolNames.ReadProjectTranscript => ReadTranscript(arguments),
                TimelineToolNames.CreateEditTimeline => CreateTimeline(arguments),
                TimelineToolNames.ApplyTimelineChanges => await ApplyAsync(arguments, ct).ConfigureAwait(false),
                TimelineToolNames.RejectTimelineChanges => await RejectAsync(arguments, ct).ConfigureAwait(false),
                TimelineToolNames.ApplyTimelineOps => await ApplyOpsAsync(arguments, ct).ConfigureAwait(false),
                _ => await RunStagedOrReadAsync(name, arguments, ct).ConfigureAwait(false)
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            await Console.Error.WriteLineAsync($"mcp: tool {name} failed: {ex.Message}").ConfigureAwait(false);
            return TimelineAnswers.Fail("internal");
        }
        finally
        {
            _gate.Release();
        }
    }

    private string CreateTimeline(IReadOnlyDictionary<string, JsonElement>? arguments)
    {
        Guid projectId = _binder.Resolve(arguments) ?? throw new LocalProjectBindingException("no project is open");
        if (!TimelineSettingsReader.TryReadSettings(Read(arguments, "settings"), out EditTimelineSettings? settings, out string? problem))
            return TimelineAnswers.CreateFailure("invalid_settings", problem);

        string? given = ReadString(arguments, "name");
        string name = string.IsNullOrWhiteSpace(given) ? "Untitled timeline" : given.Trim();
        if (TimelineDocuments.NameProblem(name) is { } nameProblem)
            return TimelineAnswers.CreateFailure("invalid_name", nameProblem);
        if (settings is not null && TimelineDocuments.SettingsProblem(settings) is { } settingsProblem)
            return TimelineAnswers.CreateFailure("invalid_settings", settingsProblem);

        Guid timelineId = Guid.NewGuid();
        EditTimeline document = TimelineDocuments.Blank(projectId, timelineId, name, settings);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        string documentJson = JsonSerializer.Serialize(document, EditTimelineJson.Options);
        TimelineRecord? created = _timelines.TryInsert(
            new TimelineRecord(timelineId, projectId, name, documentJson, 1, now, now), TimelineLimits.MaxTimelinesPerProject);
        if (created is null)
        {
            return new JsonObject
            {
                ["ok"] = false,
                ["error"] = "timeline_limit_reached",
                ["message"] = TimelineLimits.TimelineLimitMessage
            }.ToJsonString();
        }

        return new JsonObject
        {
            ["ok"] = true,
            ["editTimelineId"] = created.Id.ToString(),
            ["revision"] = created.Revision,
            ["unplacedItems"] = new JsonArray()
        }.ToJsonString();
    }

    private string ReadAnalysis(IReadOnlyDictionary<string, JsonElement>? arguments)
    {
        Guid projectId = _binder.Resolve(arguments) ?? throw new LocalProjectBindingException("no project is open");
        string mediaRef = (ReadString(arguments, "mediaRef") ?? string.Empty).Trim();
        if (mediaRef.Length == 0)
            return TimelineAnswers.Fail("media_required");

        string kind = (ReadString(arguments, "kind") ?? string.Empty).Trim();
        if (string.Equals(kind, "transcript", StringComparison.OrdinalIgnoreCase))
        {
            return new JsonObject
            {
                ["ok"] = false,
                ["error"] = AnalysisStatus.Refused,
                ["mediaRef"] = mediaRef,
                ["kind"] = "transcript",
                ["status"] = AnalysisStatus.Refused,
                ["note"] = "transcript is not an analysis kind. Use ReadProjectTranscript for words."
            }.ToJsonString();
        }

        AnalysisAnswer answer = _reader.Read(projectId, new AnalysisRequest(
            mediaRef, kind,
            TryReadDouble(arguments, "fromSec", out double from) ? from : null,
            TryReadDouble(arguments, "toSec", out double to) ? to : null,
            ReadString(arguments, "cursor"),
            TryReadInt(arguments, "limit", out int limit) ? limit : null));
        return ShapeAnalysis(mediaRef, answer);
    }

    private static string ShapeAnalysis(string mediaRef, AnalysisAnswer answer)
    {
        bool failed = answer.Status is AnalysisStatus.Refused or AnalysisStatus.NotFound
            or AnalysisStatus.Unavailable or AnalysisStatus.NotAvailableLocally;
        JsonObject o = new()
        {
            ["ok"] = !failed,
            ["mediaRef"] = mediaRef,
            ["kind"] = answer.Kind,
            ["status"] = answer.Status
        };
        if (failed)
            o["error"] = answer.Code ?? answer.Status;
        if (answer.Code is { } code)
            o["code"] = code;
        if (answer.Note is { } note)
            o["note"] = note;
        if (answer.NextStep is { } step)
            o["nextStep"] = new JsonObject { ["kind"] = step.Kind, ["cost"] = step.Cost, ["instruction"] = step.Instruction };
        if (answer.BeatGrid is { } grid)
            o["beatGrid"] = JsonSerializer.SerializeToNode(grid, Web);
        if (answer.Items is { } items)
            o["items"] = new JsonArray([.. items.Select(item => TimelineAnalysisFence.Item(answer.Kind, JsonNode.Parse(item.GetRawText())))]);
        o["truncated"] = answer.Truncated;
        if (answer.NextCursor is { } next)
            o["nextCursor"] = next;
        return o.ToJsonString();
    }

    private string ReadTranscript(IReadOnlyDictionary<string, JsonElement>? arguments)
    {
        Guid projectId = _binder.Resolve(arguments) ?? throw new LocalProjectBindingException("no project is open");
        string mediaRef = (ReadString(arguments, "mediaRef") ?? string.Empty).Trim();
        if (mediaRef.Length == 0)
            return TimelineAnswers.Fail("media_required");
        if (!TryReadDouble(arguments, "fromSec", out double from) || !TryReadDouble(arguments, "toSec", out double to))
        {
            return new JsonObject
            {
                ["ok"] = false,
                ["error"] = AnalysisStatus.Refused,
                ["mediaRef"] = mediaRef,
                ["kind"] = "transcript",
                ["status"] = AnalysisStatus.Refused,
                ["note"] = "fromSec and toSec are required: the transcript is read one window at a time."
            }.ToJsonString();
        }

        AnalysisAnswer answer = _reader.ReadTranscript(projectId, new AnalysisRequest(
            mediaRef, "transcript", from, to,
            ReadString(arguments, "cursor"),
            TryReadInt(arguments, "limit", out int limit) ? limit : null));
        JsonObject shaped = JsonNode.Parse(ShapeAnalysis(mediaRef, answer))!.AsObject();
        if (answer.Language is { } language)
            shaped["language"] = language;
        return shaped.ToJsonString();
    }

    private async Task<string> ApplyAsync(IReadOnlyDictionary<string, JsonElement>? arguments, CancellationToken ct)
    {
        if (ResolveTarget(arguments, out Guid projectId, out TimelineToolDocument timeline, out string? refusal) is false)
            return refusal!;
        TimelineOpenSession opened = await _runner.OpenAsync(timeline, projectId, LocalUser, Agent, DateTime.UtcNow, ct).ConfigureAwait(false);
        if (opened.Document is not { } document || opened.View is null)
            return TimelineAnswers.Fail("timeline_unreadable");
        return await _runner.ApplyAsync(new TimelineApplyRequest(
            projectId, timeline.Id, timeline.Revision, document, opened.View, opened.Fps, LocalUser, LocalOrganization, Agent,
            DateTime.UtcNow, ReadGuid(arguments, "changeSetId"), ReadInt(arguments, "baseRevision"),
            TryReadInt(arguments, "changeSetSeen", out int seen) ? seen : null, opened.Open), ct).ConfigureAwait(false);
    }

    private async Task<string> RejectAsync(IReadOnlyDictionary<string, JsonElement>? arguments, CancellationToken ct)
    {
        if (ResolveTarget(arguments, out Guid projectId, out TimelineToolDocument timeline, out string? refusal) is false)
            return refusal!;
        return await _runner.RejectAsync(new TimelineRejectRequest(
            projectId, timeline.Id, LocalUser, LocalOrganization, Agent, DateTime.UtcNow,
            ReadGuid(arguments, "changeSetId"), null), ct).ConfigureAwait(false);
    }

    private async Task<string> ApplyOpsAsync(IReadOnlyDictionary<string, JsonElement>? arguments, CancellationToken ct)
    {
        if (ResolveTarget(arguments, out Guid projectId, out TimelineToolDocument timeline, out string? refusal) is false)
            return refusal!;

        int baseRevision = ReadInt(arguments, "baseRevision");
        if (baseRevision < 1)
            return TimelineOpsAnswers.OpsFail("invalid_argument", "BASE_REVISION_REQUIRED", "baseRevision is required: the revision this edit was made from (1 or more)");
        if (ReadFlag(arguments, "undo"))
        {
            return new JsonObject
            {
                ["ok"] = false,
                ["error"] = LocalTimelineToolCatalog.NotAvailableLocally,
                ["code"] = "UNDO_NOT_AVAILABLE_LOCALLY",
                ["message"] = "The stored undo of an edit-op set is not available on the local engine yet."
            }.ToJsonString();
        }

        object? rawOps = Read(arguments, "ops");
        if (!TimelineOpsArguments.TryReadOps(rawOps, TimelineLimits.MaxOpsBytes, out List<JsonObject>? ops, out string? opsError, out bool opsTooLarge) || ops is null)
        {
            return opsTooLarge
                ? TimelineOpsAnswers.OpsTooLarge("OPS_TOO_LARGE", $"the ops argument exceeds the {TimelineLimits.MaxOpsBytes}-byte limit", "opsBytes", TimelineLimits.MaxOpsBytes)
                : TimelineOpsAnswers.OpsFail("invalid_argument", "INVALID_ARGUMENT", opsError ?? "invalid ops");
        }

        if (TimelineOpsArguments.Check(ops) is { } opsRefusal)
            return TimelineOpsAnswers.OpsFail(opsRefusal);
        if (timeline.Revision != baseRevision)
            return TimelineOpsAnswers.OpsStale(timeline.Revision, baseRevision);

        EditTimeline document;
        try
        {
            document = JsonSerializer.Deserialize<EditTimeline>(timeline.DocumentJson, EditTimelineJson.Options) ?? throw new JsonException();
        }
        catch (JsonException)
        {
            return TimelineAnswers.Fail("timeline_unreadable");
        }

        OpBatchResult batch = new EditTimelineOpsApplier().ApplyBatch(document, ops);
        if (!batch.Applied)
        {
            PrimitiveRefusal refused = batch.Refusal!;
            return new JsonObject
            {
                ["ok"] = false,
                ["error"] = "not_applicable",
                ["code"] = "OP_REFUSED",
                ["op"] = refused.Op,
                ["reason"] = refused.Reason.ToString().ToLowerInvariant(),
                ["detail"] = TimelineAnswers.Fence(refused.Message, 300)
            }.ToJsonString();
        }

        EditTimeline next = batch.Document!;
        IReadOnlyList<(string Path, string Message)> violations = TimelineDocuments.Violations(_timelines, projectId, timeline.Id, next);
        if (violations.Count > 0)
        {
            return new JsonObject
            {
                ["ok"] = false,
                ["error"] = "invalid",
                ["code"] = "VALIDATOR_VIOLATION",
                ["currentRevision"] = timeline.Revision,
                ["violations"] = new JsonArray([.. violations.Select(v => (JsonNode)new JsonObject { ["path"] = v.Path, ["message"] = v.Message })])
            }.ToJsonString();
        }

        DateTime now = DateTime.UtcNow;
        TimelineToolChangeSet? open = await _toolStore.FindOpenChangeSetAsync(projectId, timeline.Id, LocalUser, Agent, now, ct).ConfigureAwait(false);
        JsonObject outcome = open?.OutcomeJson is { } existing
            ? JsonNode.Parse(existing)?.AsObject() ?? []
            : [];
        JsonArray groups = outcome["groups"] as JsonArray ?? [];
        JsonArray stagedOps = outcome[TimelineStagedSet.OpsKey] as JsonArray ?? [];
        if (stagedOps.Count > 0)
            return TimelineOpsAnswers.OpsFail("invalid_argument", "CHANGE_SET_HAS_OPS", "this pending change set already holds an edit-op batch; accept or reject that set first, then stage this batch as its own set");
        stagedOps.Add(new JsonArray([.. ops.Select(o => (JsonNode)o.DeepClone())]));
        groups.Add(new JsonObject
        {
            ["label"] = $"{ops.Count} edit op(s)",
            ["ops"] = new JsonArray([.. ops.Select(o => (JsonNode)o.DeepClone())]),
            ["touchedItemIds"] = new JsonArray(),
            ["touchesUserOwned"] = false,
            ["reason"] = null
        });

        Guid changeSetId = open?.Id ?? Guid.NewGuid();
        outcome["proposalId"] = changeSetId.ToString();
        outcome["agent"] = Agent;
        outcome["groups"] = groups;
        outcome["rejected"] = outcome["rejected"] as JsonArray ?? new JsonArray();
        outcome[TimelineStagedSet.StagedKey] = outcome[TimelineStagedSet.StagedKey] as JsonArray ?? new JsonArray();
        outcome[TimelineStagedSet.OpsKey] = stagedOps;
        outcome[TimelineStagedSet.OpsAfterSeqKey] = TimelineStagedSet.StagedSeqOf(open?.OutcomeJson, TimelineStagedSet.StagedActionsOf(open?.OutcomeJson).Count).DefaultIfEmpty(0).Max();
        outcome[TimelineStagedSet.WritesKey] = JsonSerializer.SerializeToNode(
            TimelineStagedSet.WriteTimes(open?.OutcomeJson).Where(t => t > now.AddMinutes(-5)).Append(now).ToList(), StagedJson);
        outcome[TimelineStagedSet.RevisionKey] = TimelineStagedSet.StagedActionsOf(open?.OutcomeJson).Count
            + stagedOps.Sum(node => node?.AsArray().Count ?? 0);
        outcome["summary"] = $"{groups.Count} change(s) to review.";
        string outcomeJson = outcome.ToJsonString();

        TimelineStageOutcome staged = await _runner.StageOpsAsync(
            projectId, timeline.Id, LocalUser, LocalOrganization, Agent, McpClientLabel.Fallback, timeline.Revision, now,
            outcomeJson, open, changeSetId, updateBaseRevision: true, ct).ConfigureAwait(false);
        if (staged == TimelineStageOutcome.RateLimited)
            return TimelineAnswers.Fail("rate_limited");
        if (staged == TimelineStageOutcome.Conflict)
        {
            return TimelineOpsAnswers.OpsFail("conflict", "CHANGE_SET_BUSY", open is null
                ? "another write staged a change set first; re-read it and retry"
                : "the open change set moved while this batch was staged; re-read it and retry");
        }

        return new JsonObject
        {
            ["ok"] = true,
            ["editTimelineId"] = timeline.Id.ToString(),
            ["changeSetId"] = changeSetId.ToString(),
            ["revision"] = timeline.Revision,
            ["staged"] = ops.Count,
            ["inverse"] = new JsonObject
            {
                ["stored"] = false,
                ["changeSetId"] = changeSetId.ToString(),
                ["ops"] = ops.Count,
                ["note"] = "The undo is not available on the local engine; re-read the timeline through ReadTimeline."
            }
        }.ToJsonString();
    }

    private bool ResolveTarget(
        IReadOnlyDictionary<string, JsonElement>? arguments, out Guid projectId, out TimelineToolDocument timeline, out string? refusal)
    {
        timeline = null!;
        refusal = null;
        projectId = _binder.Resolve(arguments) ?? Guid.Empty;
        if (projectId == Guid.Empty)
        {
            refusal = TimelineAnswers.Fail("project_required");
            return false;
        }

        Guid? requested = null;
        if (ReadString(arguments, TimelineToolNames.TimelineArgument) is { Length: > 0 } raw)
        {
            if (!Guid.TryParse(raw, out Guid parsed))
            {
                refusal = TimelineAnswers.Fail("not_found");
                return false;
            }

            requested = parsed;
        }

        TimelineToolDocument? found = _toolStore.FindTimelineAsync(projectId, requested, CancellationToken.None).GetAwaiter().GetResult();
        if (found is null)
        {
            if (requested is { } id && _timelines.FindById(id) is { } owner && owner.ProjectId != projectId)
            {
                refusal = BoundToOtherProject(owner.ProjectId);
                return false;
            }

            refusal = TimelineAnswers.Fail("not_found");
            return false;
        }

        timeline = found;
        return true;
    }

    private string BoundToOtherProject(Guid ownerProjectId)
    {
        ProjectRecord owner = _store.ListProjects().FirstOrDefault(p => p.Id == ownerProjectId);
        return new JsonObject
        {
            ["ok"] = false,
            ["error"] = "bound_to_other_project",
            ["project"] = owner?.Name ?? ownerProjectId.ToString(),
            ["projectId"] = ownerProjectId.ToString()
        }.ToJsonString();
    }

    private async Task<string> RunStagedOrReadAsync(
        string name, IReadOnlyDictionary<string, JsonElement>? arguments, CancellationToken ct)
    {
        if (ResolveTarget(arguments, out Guid projectId, out TimelineToolDocument timeline, out string? refusal) is false)
            return refusal!;

        TimelineOpenSession opened = await _runner.OpenAsync(timeline, projectId, LocalUser, Agent, DateTime.UtcNow, ct).ConfigureAwait(false);
        if (opened.Document is not { } document || opened.View is null)
            return TimelineAnswers.Fail("timeline_unreadable");
        double fps = opened.Fps;
        EditProposalView view = opened.View;

        (List<TimelineAction> staged, List<string> dropped, List<int> keptIndex) =
            TimelineActionBindings.Rebind(opened.Stored, opened.Bound, view);
        List<int> keptSeq = [.. keptIndex.Select(i => opened.StoredSeq[i])];
        var host = new StagedTimelineHost(staged);
        int batchesBefore = (await host.ListBatchesAsync(ct).ConfigureAwait(false)).Count;

        object? raw;
        using (TimelineStepAmbient.Enter(host))
        {
            raw = await Declared(name)().InvokeAsync(Forward(arguments), ct).ConfigureAwait(false);
        }

        string text = TimelineActionCap.NormalizeCap(raw switch
        {
            null => string.Empty,
            string value => value,
            JsonElement { ValueKind: JsonValueKind.String } element => element.GetString() ?? string.Empty,
            JsonElement element => element.GetRawText(),
            _ => JsonSerializer.Serialize(raw)
        });

        if (TimelineToolNames.IsRead(name) || !text.Contains("\"ok\":true", StringComparison.Ordinal))
            return text;

        IReadOnlyList<TimelineBatch> all = await host.ListBatchesAsync(ct).ConfigureAwait(false);
        (_, List<string> rejected) = TimelineActionCompile.Compile(all.Skip(batchesBefore).ToList(), document, view, fps, hosted: null);
        if (rejected.Any(IsUnknownId))
            return TimelineAnswers.FailReason("unknown_id");
        if (rejected.Count > 0)
        {
            return new JsonObject
            {
                ["ok"] = false,
                ["error"] = "not_applicable",
                ["reason"] = "not_applicable",
                ["detail"] = TimelineAnswers.Fence(rejected[0], 200)
            }.ToJsonString();
        }

        List<TimelineAction> allActions = [.. all.SelectMany(batch => batch.Actions)];
        TimelineStageOutcome stagedOutcome = await _runner.StageActionsAsync(new TimelineStageActionsRequest(
            projectId, timeline.Id, timeline.Revision, document, view, fps, LocalUser, LocalOrganization, Agent,
            McpClientLabel.Fallback, opened.Open?.Id ?? Guid.NewGuid(), DateTime.UtcNow, opened.Open, keptSeq, opened.NextSeq,
            allActions, allActions, dropped, null), ct).ConfigureAwait(false);
        return stagedOutcome switch
        {
            TimelineStageOutcome.Staged => text,
            TimelineStageOutcome.RateLimited => TimelineAnswers.Fail("rate_limited"),
            _ => new JsonObject { ["ok"] = false, ["error"] = "busy" }.ToJsonString()
        };
    }

    private static bool IsUnknownId(string rejection) =>
        rejection.EndsWith("is not an offered item", StringComparison.Ordinal)
        || rejection.EndsWith("is not an offered sound file", StringComparison.Ordinal)
        || rejection.EndsWith("is not an offered line", StringComparison.Ordinal)
        || rejection.EndsWith("is not an offered moment", StringComparison.Ordinal)
        || rejection.Contains("is not a line of", StringComparison.Ordinal)
        || rejection.Contains("is not an offered line:", StringComparison.Ordinal);

    private static AIFunctionArguments Forward(IReadOnlyDictionary<string, JsonElement>? arguments)
    {
        var forwarded = new AIFunctionArguments();
        if (arguments is null)
            return forwarded;
        foreach ((string key, JsonElement value) in arguments)
        {
            if (!string.Equals(key, TimelineToolNames.TimelineArgument, StringComparison.Ordinal))
                forwarded[key] = value;
        }

        return forwarded;
    }

    private static object? Read(IReadOnlyDictionary<string, JsonElement>? arguments, string key) =>
        arguments is not null && arguments.TryGetValue(key, out JsonElement value) ? value : null;

    private static string? ReadString(IReadOnlyDictionary<string, JsonElement>? arguments, string key) =>
        Read(arguments, key) is JsonElement { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    private static int ReadInt(IReadOnlyDictionary<string, JsonElement>? arguments, string key) =>
        TryReadInt(arguments, key, out int value) ? value : 0;

    private static Guid? ReadGuid(IReadOnlyDictionary<string, JsonElement>? arguments, string key) =>
        ReadString(arguments, key) is { } text && Guid.TryParse(text, out Guid parsed) ? parsed : null;

    private static bool ReadFlag(IReadOnlyDictionary<string, JsonElement>? arguments, string key) =>
        Read(arguments, key) is JsonElement element && element.ValueKind == JsonValueKind.True;

    private static bool TryReadInt(IReadOnlyDictionary<string, JsonElement>? arguments, string key, out int value)
    {
        value = 0;
        return Read(arguments, key) switch
        {
            JsonElement { ValueKind: JsonValueKind.Number } element when element.TryGetInt32(out value) => true,
            JsonElement { ValueKind: JsonValueKind.String } element when int.TryParse(element.GetString(), out value) => true,
            _ => false
        };
    }

    private static bool TryReadDouble(IReadOnlyDictionary<string, JsonElement>? arguments, string key, out double value)
    {
        value = 0;
        return Read(arguments, key) switch
        {
            JsonElement { ValueKind: JsonValueKind.Number } element when element.TryGetDouble(out value) => true,
            JsonElement { ValueKind: JsonValueKind.String } element when double.TryParse(element.GetString(), out value) => true,
            _ => false
        };
    }

    internal static Func<AIFunction> Declared(string name) => name switch
    {
        "ReadTimeline" => () => AIFunctionFactory.Create(TimelineToolShapes.ReadTimelineShape, "ReadTimeline", TimelineToolShapes.ReadTimelineDescription),
        "DescribeTimelineItem" => () => AIFunctionFactory.Create(AgentTools.DescribeTimelineItem),
        "ListTimelineChanges" => () => AIFunctionFactory.Create(TimelineToolShapes.ListTimelineChangesShape, "ListTimelineChanges", TimelineToolShapes.ListTimelineChangesDescription),
        "CheckTimeline" => () => AIFunctionFactory.Create(AgentTools.CheckTimeline),
        TimelineToolNames.CreateEditTimeline => () => AIFunctionFactory.Create(TimelineToolShapes.CreateEditTimelineShape, TimelineToolNames.CreateEditTimeline, TimelineToolShapes.CreateEditTimelineDescription),
        TimelineToolNames.CreateEditTimelineFromRun => () => AIFunctionFactory.Create(TimelineToolShapes.CreateEditTimelineFromRunShape, TimelineToolNames.CreateEditTimelineFromRun, TimelineToolShapes.CreateEditTimelineFromRunDescription),
        TimelineToolNames.ApplyTimelineChanges => () => AIFunctionFactory.Create(TimelineToolShapes.ApplyTimelineChangesShape, TimelineToolNames.ApplyTimelineChanges, TimelineToolShapes.ApplyTimelineChangesDescription),
        TimelineToolNames.RejectTimelineChanges => () => AIFunctionFactory.Create(TimelineToolShapes.RejectTimelineChangesShape, TimelineToolNames.RejectTimelineChanges, TimelineToolShapes.RejectTimelineChangesDescription),
        TimelineToolNames.RenderTimeline => () => AIFunctionFactory.Create(TimelineToolShapes.RenderTimelineShape, TimelineToolNames.RenderTimeline, TimelineToolShapes.RenderTimelineDescription),
        TimelineToolNames.GetTimelineRender => () => AIFunctionFactory.Create(TimelineToolShapes.GetTimelineRenderShape, TimelineToolNames.GetTimelineRender, TimelineToolShapes.GetTimelineRenderDescription),
        TimelineToolNames.ApplyTimelineOps => () => AIFunctionFactory.Create(TimelineToolShapes.ApplyTimelineOpsShape, TimelineToolNames.ApplyTimelineOps, TimelineToolShapes.ApplyTimelineOpsDescription),
        "KeepSpans" => () => AIFunctionFactory.Create(AgentTools.KeepSpans),
        "RemoveSpan" => () => AIFunctionFactory.Create(AgentTools.RemoveSpan),
        "PlaceMusic" => () => AIFunctionFactory.Create(AgentTools.PlaceMusic),
        "PlaceSound" => () => AIFunctionFactory.Create(AgentTools.PlaceSound),
        "AddTitle" => () => AIFunctionFactory.Create(AgentTools.AddTitle),
        "AddGraphicAsset" => () => AIFunctionFactory.Create(AgentTools.AddGraphicAsset),
        "SetLook" => () => AIFunctionFactory.Create(AgentTools.SetLook),
        "AddMove" => () => AIFunctionFactory.Create(AgentTools.AddMove),
        "AddRamp" => () => AIFunctionFactory.Create(AgentTools.AddRamp),
        "AddFlash" => () => AIFunctionFactory.Create(AgentTools.AddFlash),
        TimelineToolNames.FollowSubject => () => AIFunctionFactory.Create(AgentTools.FollowSubject, TimelineToolNames.FollowSubject, TimelineToolShapes.FollowSubjectDescription),
        TimelineToolNames.ApplyRegionEffect => () => AIFunctionFactory.Create(AgentTools.ApplyRegionEffect, TimelineToolNames.ApplyRegionEffect, TimelineToolShapes.ApplyRegionEffectDescription),
        TimelineToolNames.PinScreen => () => AIFunctionFactory.Create(TimelineToolShapes.PinScreenShape, TimelineToolNames.PinScreen, TimelineToolShapes.PinScreenDescription),
        TimelineToolNames.ApplySilenceTrim => () => AIFunctionFactory.Create(TimelineToolShapes.ApplySilenceTrimShape, TimelineToolNames.ApplySilenceTrim, TimelineToolShapes.ApplySilenceTrimDescription),
        "ReviseItem" => () => AIFunctionFactory.Create(AgentTools.ReviseItem),
        "RemoveItem" => () => AIFunctionFactory.Create(AgentTools.RemoveItem),
        "AddNote" => () => AIFunctionFactory.Create(AgentTools.AddNote),
        TimelineToolNames.AskSpecialist => () => AIFunctionFactory.Create(TimelineToolShapes.AskSpecialistShape, TimelineToolNames.AskSpecialist, TimelineToolShapes.AskSpecialistDescription),
        TimelineToolNames.GetMediaAnalysis => () => AIFunctionFactory.Create(TimelineToolShapes.GetMediaAnalysisShape, TimelineToolNames.GetMediaAnalysis, TimelineToolShapes.GetMediaAnalysisDescription),
        TimelineToolNames.ReadProjectTranscript => () => AIFunctionFactory.Create(TimelineToolShapes.ReadProjectTranscriptShape, TimelineToolNames.ReadProjectTranscript, TimelineToolShapes.ReadProjectTranscriptDescription),
        _ => throw new ArgumentOutOfRangeException(nameof(name), name, "not a timeline tool")
    };
}

/// <summary>Builds the local stdio tool list: one tool per catalog name with the hosted schema, title and annotations.</summary>
public static class LocalMcpTools
{
    public static IReadOnlyList<McpServerTool> Build(LocalMcpService service) =>
        [.. TimelineToolNames.All.Select(name => (McpServerTool)new LocalMcpTool(name, LocalMcpService.Declared(name)(), service))];
}

/// <summary>One published timeline tool, run through the local service.</summary>
public sealed class LocalMcpTool(string name, AIFunction declaration, LocalMcpService service) : McpServerTool
{
    private readonly Tool _tool = new()
    {
        Name = name,
        Title = TimelineToolNames.Titles[name],
        Description = LocalTimelineToolCatalog.RefusedLocally(name)
            ? declaration.Description + " " + LocalTimelineToolCatalog.LocalUnavailableNote
            : name == TimelineToolNames.GetMediaAnalysis && service.Analysis.ScreeningEnabled
                ? declaration.Description + " " + ReelBolt.Shared.Analysis.ScreeningToolText.GetMediaAnalysis
                : declaration.Description,
        InputSchema = TimelineToolShapes.WithTimelineArgument(declaration.JsonSchema),
        Annotations = new ToolAnnotations
        {
            ReadOnlyHint = TimelineToolNames.IsRead(name),
            DestructiveHint = !TimelineToolNames.IsRead(name),
            IdempotentHint = TimelineToolNames.IsRead(name) || name == TimelineToolNames.RejectTimelineChanges,
            OpenWorldHint = false
        }
    };

    public override Tool ProtocolTool => _tool;

    public override IReadOnlyList<object> Metadata => [];

    public override async ValueTask<CallToolResult> InvokeAsync(
        RequestContext<CallToolRequestParams> request, CancellationToken cancellationToken = default)
    {
        IReadOnlyDictionary<string, JsonElement>? arguments =
            request.Params.Arguments is { } given ? new Dictionary<string, JsonElement>(given) : null;
        string text = await service.InvokeAsync(name, arguments, cancellationToken).ConfigureAwait(false);
        return new CallToolResult
        {
            Content = [new TextContentBlock { Text = text }],
            IsError = ErrorFlag(text)
        };
    }

    private static bool? ErrorFlag(string text)
    {
        try
        {
            if (JsonNode.Parse(text) is not JsonObject answer)
                return true;
            JsonNode? ok = answer["ok"];
            if (ok is not JsonValue)
                return null;
            return ok.ToJsonString() == "false" ? true : null;
        }
        catch (JsonException)
        {
            return true;
        }
    }
}
