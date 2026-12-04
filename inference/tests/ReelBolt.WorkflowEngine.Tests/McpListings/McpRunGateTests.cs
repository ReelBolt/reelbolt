using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.Assistant.McpListings;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Workflows;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.McpListings;

/// <summary>The run-time gate: step types that reach an excluded category, and voices we hold no consent for.</summary>
public class McpRunGateTests
{
    private static readonly Guid TestOrg = Guid.Parse("11111111-1111-1111-1111-111111111111");

    private static readonly DateTime Now = new(2026, 11, 28, 12, 0, 0, DateTimeKind.Utc);

    private static InferenceApiDbContext Db() =>
        new(new DbContextOptionsBuilder<InferenceApiDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    [Fact]
    public void Every_step_type_has_an_explicit_category_decision()
    {
        // A new StepType makes the switch throw (and warn at compile time) until its category is decided.
        foreach (StepType type in Enum.GetValues<StepType>())
            McpRunGate.CategoriesOf(type).Should().NotBeNull(type.ToString());
    }

    [Theory]
    [InlineData(StepType.VideoGenerate, "generate-video")]
    [InlineData(StepType.VideoEnhance, "generate-video")]
    [InlineData(StepType.Voiceover, "generate-audio")]
    [InlineData(StepType.AudioGenerate, "generate-audio")]
    [InlineData(StepType.AudioCleanup, "generate-audio")]
    [InlineData(StepType.ImageGenerate, "generate-image")]
    [InlineData(StepType.DesignGraphic, "generate-image")]
    public void Generating_step_types_map_to_their_category(StepType type, string category) =>
        McpRunGate.CategoriesOf(type).Should().Equal(category);

    [Theory]
    [InlineData(StepType.Agent)]
    [InlineData(StepType.VideoCompile)]
    [InlineData(StepType.ThumbnailGenerate)]
    [InlineData(StepType.TimelineRender)]
    public void Non_generating_step_types_map_to_nothing(StepType type) =>
        McpRunGate.CategoriesOf(type).Should().BeEmpty();

    private static (Guid Project, Guid Workflow) SeedWorkflow(InferenceApiDbContext db, params (StepType Type, string? Voiceover)[] steps)
    {
        Guid project = Guid.NewGuid(), workflow = Guid.NewGuid();
        db.Projects.Add(new Project { Id = project, Name = "p", OrganizationId = TestOrg });
        db.WorkflowDefinitions.Add(new WorkflowDefinition { Id = workflow, ProjectId = project, Name = "wf" });
        int order = 0;
        foreach ((StepType type, string? voiceover) in steps)
            db.WorkflowSteps.Add(new WorkflowStep
            {
                Id = Guid.NewGuid(),
                WorkflowDefinitionId = workflow,
                StepType = type,
                VoiceoverConfigJson = voiceover,
                StepOrder = order++,
            });
        db.SaveChanges();
        return (project, workflow);
    }

    private static Dictionary<string, JsonElement> Args(Guid workflow, object? brief = null)
    {
        Dictionary<string, JsonElement> args = new() { ["workflowId"] = JsonSerializer.SerializeToElement(workflow.ToString()) };
        if (brief is not null)
            args["brief"] = JsonSerializer.SerializeToElement(brief);
        return args;
    }

    private static string Narration(Guid? projectVoiceId = null, string? defaultVoiceId = null, bool fromAvatar = false, string? lineVoice = null) =>
        JsonSerializer.Serialize(new
        {
            source = new { kind = "Inline", lines = new[] { new { text = "hi", startSec = 0, voiceId = lineVoice } } },
            projectVoiceId,
            defaultVoiceId,
            voiceFromAvatar = fromAvatar,
        });

    private static Guid SeedVoice(InferenceApiDbContext db, Guid project, ProjectVoiceSource source, bool consented = true, bool revoked = false)
    {
        var voice = new ProjectVoice
        {
            Id = Guid.NewGuid(),
            ProjectId = project,
            Name = "v",
            Source = source,
            RemoteVoiceId = "remote",
            ConsentAttestedAt = consented ? Now.AddDays(-1) : null,
            ConsentRevokedAt = revoked ? Now.AddHours(-1) : null,
            RetentionUntil = source == ProjectVoiceSource.Library ? null : Now.AddDays(30),
        };
        db.ProjectVoices.Add(voice);
        db.SaveChanges();
        return voice.Id;
    }

    private static Task<string?> Check(InferenceApiDbContext db, string listing, string tool, Dictionary<string, JsonElement> args) =>
        McpRunGate.CheckAsync(db, listing, tool, args, null, TestOrg, Now, CancellationToken.None);

    [Theory]
    [InlineData(StepType.VideoGenerate)]
    [InlineData(StepType.Voiceover)]
    [InlineData(StepType.AudioGenerate)]
    [InlineData(StepType.ImageGenerate)]
    [InlineData(StepType.DesignGraphic)]
    public async Task Claude_refuses_a_workflow_with_a_generating_step(StepType type)
    {
        using InferenceApiDbContext db = Db();
        var (_, wf) = SeedWorkflow(db, (StepType.Agent, null), (type, null));
        (await Check(db, "claude", "ExecuteWorkflow", Args(wf))).Should().NotBeNull();
    }

    [Fact]
    public async Task A_team_hides_nothing_the_gate_reads_every_step_of_the_workflow_and_a_team_alone_generates_no_media()
    {
        // The gate walks EVERY step of the workflow (StepsOfAsync), seats included; a Team step adds no category of its own (its seats are Agent steps).
        using InferenceApiDbContext db = Db();
        var (_, plain) = SeedWorkflow(db, (StepType.Team, null), (StepType.Agent, null), (StepType.Agent, null));
        (await Check(db, "claude", "ExecuteWorkflow", Args(plain))).Should().BeNull();

        var (_, withMedia) = SeedWorkflow(db, (StepType.Team, null), (StepType.Agent, null), (StepType.VideoGenerate, null));
        (await Check(db, "claude", "ExecuteWorkflow", Args(withMedia))).Should().NotBeNull("a media step in a workflow with a Team is judged like any other");
    }

    [Fact]
    public async Task Claude_allows_a_workflow_without_generating_steps_and_a_missing_workflow_is_left_to_the_tool()
    {
        using InferenceApiDbContext db = Db();
        var (_, wf) = SeedWorkflow(db, (StepType.Agent, null), (StepType.VideoCompile, null));
        (await Check(db, "claude", "ExecuteWorkflow", Args(wf))).Should().BeNull();
        (await Check(db, "claude", "ExecuteWorkflow", Args(Guid.NewGuid()))).Should().BeNull();
    }

    [Fact]
    public async Task An_unreadable_workflow_id_is_refused()
    {
        using InferenceApiDbContext db = Db();
        (await Check(db, "claude", "ExecuteWorkflow", new())).Should().NotBeNull();
    }

    [Fact]
    public async Task Chatgpt_allows_video_but_refuses_an_unconsented_voice_in_every_way()
    {
        using InferenceApiDbContext db = Db();
        var (project, wfVideo) = SeedWorkflow(db, (StepType.VideoGenerate, null));
        (await Check(db, "chatgpt", "ExecuteWorkflow", Args(wfVideo))).Should().BeNull("video is allowed at chatgpt");

        Guid cloned = SeedVoice(db, project, ProjectVoiceSource.Cloned);
        Guid library = SeedVoice(db, project, ProjectVoiceSource.Library);
        Guid revoked = SeedVoice(db, project, ProjectVoiceSource.Cloned, revoked: true);
        Guid unattested = SeedVoice(db, project, ProjectVoiceSource.Cloned, consented: false);

        async Task<string?> Run(string narration, object? brief = null)
        {
            Guid wf = Guid.NewGuid();
            db.WorkflowDefinitions.Add(new WorkflowDefinition { Id = wf, ProjectId = project, Name = "n" });
            db.WorkflowSteps.Add(new WorkflowStep { Id = Guid.NewGuid(), WorkflowDefinitionId = wf, StepType = StepType.Voiceover, VoiceoverConfigJson = narration });
            await db.SaveChangesAsync();
            return await Check(db, "chatgpt", "ExecuteWorkflow", Args(wf, brief));
        }

        (await Run(Narration(projectVoiceId: cloned))).Should().BeNull("a consented cloned project voice may speak");
        (await Run(Narration(projectVoiceId: library))).Should().NotBeNull("a Library project voice");
        (await Run(Narration(projectVoiceId: revoked))).Should().NotBeNull("revoked consent");
        (await Run(Narration(projectVoiceId: unattested))).Should().NotBeNull("no attested consent");
        (await Run(Narration(projectVoiceId: Guid.NewGuid()))).Should().NotBeNull("a voice that does not resolve");
        (await Run(Narration())).Should().NotBeNull("no voice: the provider default is a library voice");
        (await Run(Narration(defaultVoiceId: "vendor-voice"))).Should().NotBeNull("a vendor default voice");
        (await Run(Narration(projectVoiceId: cloned, defaultVoiceId: "other"))).Should().NotBeNull("a vendor voice next to the project voice");
        (await Run(Narration(projectVoiceId: cloned, fromAvatar: true))).Should().NotBeNull("voice from avatar cannot be resolved");
        (await Run(Narration(projectVoiceId: cloned, lineVoice: "lib"))).Should().NotBeNull("a line names a vendor voice");
        (await Run("{ not json")).Should().NotBeNull("unreadable settings");
        (await Run(Narration(projectVoiceId: cloned), new { voice = new { voiceId = "lib" } })).Should().NotBeNull("a brief naming a library voice");
        (await Run(Narration(), new { voice = new { projectVoiceId = library } })).Should().NotBeNull("a brief naming a library project voice");
        (await Run(Narration(), new { voice = new { projectVoiceId = cloned } })).Should().BeNull("a brief naming a consented project voice");
    }

    [Fact]
    public async Task Listings_that_keep_library_voices_are_not_voice_gated()
    {
        using InferenceApiDbContext db = Db();
        var (_, wf) = SeedWorkflow(db, (StepType.Voiceover, Narration(defaultVoiceId: "vendor")));
        (await Check(db, "community", "ExecuteWorkflow", Args(wf))).Should().NotBeNull("community excludes library-voice");
        McpRunGate.Applies("none-such", "ExecuteWorkflow").Should().BeFalse();
        McpRunGate.Applies(null, "ExecuteWorkflow").Should().BeFalse();
    }

    [Fact]
    public async Task StepChange_refuses_a_voiceId_override_and_a_generating_step()
    {
        using InferenceApiDbContext db = Db();
        var (project, wf) = SeedWorkflow(db, (StepType.Agent, null));
        Guid exec = Guid.NewGuid();
        db.WorkflowExecutions.Add(new WorkflowExecution { Id = exec, WorkflowDefinitionId = wf, ProjectId = project });
        await db.SaveChangesAsync();

        Dictionary<string, JsonElement> plain = new() { ["executionId"] = JsonSerializer.SerializeToElement(exec.ToString()) };
        (await Check(db, "chatgpt", "StepChange", plain)).Should().BeNull();

        Dictionary<string, JsonElement> withVoice = new(plain)
        {
            ["overrides"] = JsonSerializer.SerializeToElement(new { s1 = new { voiceId = "vendor" } }),
        };
        (await Check(db, "chatgpt", "StepChange", withVoice)).Should().NotBeNull();

        var (project2, wf2) = SeedWorkflow(db, (StepType.ImageGenerate, null));
        Guid exec2 = Guid.NewGuid();
        db.WorkflowExecutions.Add(new WorkflowExecution { Id = exec2, WorkflowDefinitionId = wf2, ProjectId = project2 });
        await db.SaveChangesAsync();
        (await Check(db, "claude", "StepChange", new() { ["executionId"] = JsonSerializer.SerializeToElement(exec2.ToString()) })).Should().NotBeNull();
    }

    [Fact]
    public async Task GenerateSubjectClip_is_not_run_gated_and_its_speech_file_is_allowed_where_only_library_voices_are_out()
    {
        using InferenceApiDbContext db = Db();
        McpRunGate.Applies("chatgpt", "GenerateSubjectClip").Should().BeFalse();
        McpListingPolicy.IsServed("chatgpt", "GenerateSubjectClip").Should().BeTrue();
        (await Check(db, "chatgpt", "GenerateSubjectClip", new() { ["speech"] = JsonSerializer.SerializeToElement("file-id") })).Should().BeNull();
    }

    [Fact]
    public void Every_run_gated_tool_in_the_classification_has_an_explicit_gate_case()
    {
        string[] gated = McpListingPolicy.Classification.Keys.Where(McpListingPolicy.IsRunGateTool).ToArray();
        gated.Should().NotBeEmpty();
        gated.Where(t => !McpRunGate.HandledTools.Contains(t)).Should().BeEmpty("a runGate tool needs its own case in McpRunGate");
    }

    [Fact]
    public async Task ReviseComposition_is_judged_on_the_source_runs_workflow()
    {
        using InferenceApiDbContext db = Db();
        var (project, wf) = SeedWorkflow(db, (StepType.VideoCompile, null), (StepType.Voiceover, Narration(defaultVoiceId: "vendor")));
        Guid exec = Guid.NewGuid();
        db.WorkflowExecutions.Add(new WorkflowExecution { Id = exec, WorkflowDefinitionId = wf, ProjectId = project });
        await db.SaveChangesAsync();
        Dictionary<string, JsonElement> args = new() { ["executionId"] = JsonSerializer.SerializeToElement(exec.ToString()) };
        (await Check(db, "claude", "ReviseComposition", args)).Should().NotBeNull("a replay could re-run the Voiceover");
        (await Check(db, "chatgpt", "ReviseComposition", args)).Should().NotBeNull("the narration uses a vendor voice");
        (await Check(db, "claude", "ReviseComposition", new())).Should().NotBeNull("no executionId");
    }

    [Fact]
    public async Task CreateFromTemplate_judges_the_templates_own_steps_and_refuses_unknown_input()
    {
        using InferenceApiDbContext db = Db();
        WorkflowTemplateDefinition withVideo = WorkflowTemplateCatalog.GetAll().First(t => t.Steps.Any(st => st.StepType == StepType.VideoGenerate));
        Dictionary<string, JsonElement> videoArgs = new() { ["templateKey"] = JsonSerializer.SerializeToElement(withVideo.Key) };
        (await Check(db, "claude", "CreateFromTemplate", videoArgs)).Should().NotBeNull("the template makes a video generation step");

        (await Check(db, "claude", "CreateFromTemplate", new() { ["templateKey"] = JsonSerializer.SerializeToElement("no-such-recipe") }))
            .Should().NotBeNull("an unknown template is refused, not guessed");
        (await Check(db, "claude", "CreateFromTemplate", new())).Should().NotBeNull();

        WorkflowTemplateDefinition plain = WorkflowTemplateCatalog.GetAll().First(t =>
            t.SupersededBy is null && t.Steps.All(st => McpRunGate.CategoriesOf(st.StepType).Count == 0));
        Dictionary<string, JsonElement> plainArgs = new() { ["templateKey"] = JsonSerializer.SerializeToElement(plain.Key) };
        (await Check(db, "claude", "CreateFromTemplate", plainArgs)).Should().BeNull();
        plainArgs["patches"] = JsonSerializer.SerializeToElement(new[] { "addVoiceover" });
        (await Check(db, "claude", "CreateFromTemplate", plainArgs)).Should().NotBeNull("a patch that adds narration");
        plainArgs["patches"] = JsonSerializer.SerializeToElement(new[] { "somethingNew" });
        (await Check(db, "claude", "CreateFromTemplate", plainArgs)).Should().NotBeNull("an unclassified patch");
    }

    [Fact]
    public async Task An_unhandled_gated_tool_is_refused_not_allowed()
    {
        using InferenceApiDbContext db = Db();
        (await Check(db, "claude", "SomeFutureRunTool", new())).Should().NotBeNull("the default arm refuses");
    }

    [Fact]
    public void GenerateSubjectClip_is_static_at_claude_and_never_served_there()
    {
        McpListingPolicy.IsRunGateTool("GenerateSubjectClip").Should().BeFalse();
        McpListingPolicy.IsServed("claude", "GenerateSubjectClip").Should().BeFalse("generate-video, likeness and spend are excluded statically, with or without speech");
    }

    private static async Task<Guid> SeedExecution(InferenceApiDbContext db, Guid project, Guid workflow, Guid? snapshot = null)
    {
        Guid exec = Guid.NewGuid();
        db.WorkflowExecutions.Add(new WorkflowExecution { Id = exec, WorkflowDefinitionId = workflow, ProjectId = project, SnapshotDefinitionId = snapshot });
        await db.SaveChangesAsync();
        return exec;
    }

    [Fact]
    public async Task StepChange_judges_the_executions_snapshot_not_the_edited_workflow()
    {
        using InferenceApiDbContext db = Db();
        var (project, live) = SeedWorkflow(db, (StepType.Agent, null)); // the workflow was edited: the video step is gone
        var (_, snapshot) = SeedWorkflow(db, (StepType.Agent, null), (StepType.VideoGenerate, null)); // what the run actually ran
        Guid exec = await SeedExecution(db, project, live, snapshot);
        foreach (string tool in new[] { "StepChange", "ReviseComposition" })
            (await Check(db, "claude", tool, new() { ["executionId"] = JsonSerializer.SerializeToElement(exec.ToString()) }))
                .Should().NotBeNull($"{tool} replays the snapshot, which has a VideoGenerate step");
    }

    [Fact]
    public async Task The_brief_is_judged_with_the_tools_own_case_insensitive_parser()
    {
        using InferenceApiDbContext db = Db();
        var (project, wf) = SeedWorkflow(db, (StepType.Voiceover, Narration(Guid.NewGuid())));
        Guid cloned = SeedVoice(db, project, ProjectVoiceSource.Cloned);
        await db.SaveChangesAsync();

        async Task<string?> Run(string briefJson)
        {
            Dictionary<string, JsonElement> args = Args(wf);
            args["brief"] = JsonDocument.Parse(briefJson).RootElement.Clone();
            return await Check(db, "chatgpt", "ExecuteWorkflow", args);
        }

        (await Run($"{{\"Voice\":{{\"LibraryVoiceId\":\"{Guid.NewGuid()}\"}}}}")).Should().NotBeNull("differently-cased member names still parse as a library voice");
        (await Run($"{{\"voice\":{{\"mode\":\"narrated\",\"libraryVoiceId\":\"{Guid.NewGuid()}\"}}}}")).Should().NotBeNull();
        (await Run("{\"voice\":{\"mode\":\"narrated\"}}")).Should().NotBeNull("narrated without a consented project voice");
        (await Run("{\"voice\":{\"nonsense\":1}}")).Should().NotBeNull("a brief that does not parse");
        (await Run("{\"voice\":{\"mode\":\"none\"}}")).Should().BeNull("mode none means no narration");
        (await Run($"{{\"Voice\":{{\"mode\":\"narrated\",\"ProjectVoiceId\":\"{cloned}\"}}}}")).Should().BeNull("a consented project voice");
    }

    [Fact]
    public async Task Likeness_is_judged_for_avatar_steps_and_brief_avatars()
    {
        using InferenceApiDbContext db = Db();
        Guid project = Guid.NewGuid(), wf = Guid.NewGuid();
        db.Projects.Add(new Project { Id = project, Name = "p", OrganizationId = TestOrg });
        db.WorkflowDefinitions.Add(new WorkflowDefinition { Id = wf, ProjectId = project, Name = "n" });
        db.WorkflowSteps.Add(new WorkflowStep
        {
            Id = Guid.NewGuid(),
            WorkflowDefinitionId = wf,
            StepType = StepType.VideoGenerate,
            VideoGenerateConfigJson = JsonSerializer.Serialize(new { avatarId = Guid.NewGuid() }),
        });
        await db.SaveChangesAsync();
        // claude excludes video anyway; use a listing that keeps video but drops likeness: none today, so judge the brief path
        (await Check(db, "claude", "ExecuteWorkflow", Args(wf))).Should().NotBeNull();

        var (_, plain) = SeedWorkflow(db, (StepType.Agent, null));
        Dictionary<string, JsonElement> args = Args(plain);
        args["brief"] = JsonSerializer.SerializeToElement(new { avatar = new { avatarId = Guid.NewGuid() } });
        (await Check(db, "claude", "ExecuteWorkflow", args)).Should().NotBeNull("claude excludes likeness and the brief names an avatar");
    }

    [Fact]
    public async Task A_voice_named_argument_at_any_level_is_refused_where_library_voices_are_out()
    {
        using InferenceApiDbContext db = Db();
        var (project, wf) = SeedWorkflow(db, (StepType.Agent, null));
        Guid exec = await SeedExecution(db, project, wf);
        Dictionary<string, JsonElement> top = new() { ["executionId"] = JsonSerializer.SerializeToElement(exec.ToString()), ["voiceId"] = JsonSerializer.SerializeToElement("x") };
        (await Check(db, "chatgpt", "StepChange", top)).Should().NotBeNull("a top-level voiceId argument");
        Dictionary<string, JsonElement> nested = new()
        {
            ["executionId"] = JsonSerializer.SerializeToElement(exec.ToString()),
            ["changes"] = JsonSerializer.SerializeToElement(new[] { new { stepOrder = 1, overrides = new { s = new { DefaultVoiceId = "x" } } } })
        };
        (await Check(db, "chatgpt", "StepChange", nested)).Should().NotBeNull("a voice key inside changes[].overrides");
    }

    private static Dictionary<string, JsonElement> Exec(Guid exec) => new() { ["executionId"] = JsonSerializer.SerializeToElement(exec.ToString()) };

    [Fact]
    public async Task A_stored_brief_with_a_library_voice_is_judged_for_StepChange_and_ReviseComposition()
    {
        using InferenceApiDbContext db = Db();
        var (project, wf) = SeedWorkflow(db, (StepType.Agent, null));
        Guid exec = Guid.NewGuid();
        db.WorkflowExecutions.Add(new WorkflowExecution
        {
            Id = exec,
            WorkflowDefinitionId = wf,
            ProjectId = project,
            RunBriefJson = JsonSerializer.Serialize(new { version = 1, voice = new { libraryVoiceId = Guid.NewGuid() } }),
        });
        await db.SaveChangesAsync();
        (await Check(db, "chatgpt", "StepChange", Exec(exec))).Should().NotBeNull("the replay re-applies the stored library voice");
        (await Check(db, "chatgpt", "ReviseComposition", Exec(exec))).Should().NotBeNull();
        (await Check(db, "community", "StepChange", Exec(exec))).Should().NotBeNull();
    }

    [Fact]
    public async Task ReviseComposition_judges_the_lineage_not_just_the_given_revision_run()
    {
        using InferenceApiDbContext db = Db();
        var (project, origin) = SeedWorkflow(db, (StepType.VideoCompile, null), (StepType.Voiceover, Narration(defaultVoiceId: "vendor")));
        Guid originExec = await SeedExecution(db, project, origin);
        Guid revisionWf = Guid.NewGuid();
        db.WorkflowDefinitions.Add(new WorkflowDefinition { Id = revisionWf, ProjectId = project, Name = "rev", Kind = WorkflowDefinitionKind.CompositionRevision });
        db.WorkflowSteps.Add(new WorkflowStep { Id = Guid.NewGuid(), WorkflowDefinitionId = revisionWf, StepType = StepType.Revise });
        Guid revisionExec = await SeedExecution(db, project, revisionWf);
        Guid workspace = Guid.NewGuid();
        db.CompositionWorkspaces.Add(new CompositionWorkspace { Id = workspace, ProjectId = project, OrganizationId = TestOrg, OriginExecutionId = originExec });
        db.CompositionRevisions.Add(new CompositionRevision
        {
            Id = Guid.NewGuid(),
            ProjectId = project,
            OrganizationId = TestOrg,
            WorkspaceId = workspace,
            SourceExecutionId = originExec,
            ExecutionId = revisionExec,
            WorkflowDefinitionId = revisionWf,
        });
        await db.SaveChangesAsync();
        (await Check(db, "chatgpt", "ReviseComposition", Exec(revisionExec))).Should().NotBeNull("the origin run's Voiceover would re-run");
        (await Check(db, "claude", "ReviseComposition", Exec(revisionExec))).Should().NotBeNull();
    }

    [Fact]
    public async Task A_voice_carried_forward_from_an_earlier_change_is_refused()
    {
        using InferenceApiDbContext db = Db();
        var (project, wf) = SeedWorkflow(db, (StepType.Agent, null));
        Guid earlier = await SeedExecution(db, project, wf);
        Guid exec = await SeedExecution(db, project, wf);
        db.StepChangeRequests.Add(new StepChangeRequest
        {
            Id = Guid.NewGuid(),
            ProjectId = project,
            ExecutionId = exec,
            SourceExecutionId = earlier,
            OverridesJson = "{\"lines\":{\"voiceId\":\"vendor\"}}",
        });
        await db.SaveChangesAsync();
        (await Check(db, "chatgpt", "StepChange", Exec(exec))).Should().NotBeNull();
        (await Check(db, "claude", "StepChange", Exec(earlier))).Should().BeNull("no carried voice on the earlier run itself");
    }

    [Fact]
    public async Task A_foreign_organizations_rows_are_left_to_the_tool_and_never_described()
    {
        using InferenceApiDbContext db = Db();
        var (project, wf) = SeedWorkflow(db, (StepType.VideoGenerate, null));
        Guid exec = await SeedExecution(db, project, wf);
        Guid foreignOrg = Guid.NewGuid();
        (await McpRunGate.CheckAsync(db, "claude", "ExecuteWorkflow", Args(wf), null, foreignOrg, Now, CancellationToken.None))
            .Should().BeNull("not the caller's workflow: the tool says not found, the gate names no step types");
        (await McpRunGate.CheckAsync(db, "claude", "StepChange", Exec(exec), null, foreignOrg, Now, CancellationToken.None)).Should().BeNull();
        (await McpRunGate.CheckAsync(db, "claude", "StepChange", Exec(exec), null, null, Now, CancellationToken.None)).Should().BeNull("no organization: nothing is described");
        (await Check(db, "claude", "ExecuteWorkflow", Args(wf))).Should().NotBeNull("the caller's own workflow is judged");
    }

    [Fact]
    public async Task Generating_steps_in_a_workflow_with_container_steps_are_still_seen()
    {
        // ForEach, Parallel, Conditional and ReviewLoop steps are flat workflow_steps rows that name agents or other step
        // orders; no step config holds a nested list of step types. So every generating step is a row the gate reads.
        using InferenceApiDbContext db = Db();
        var (_, wf) = SeedWorkflow(db, (StepType.ForEach, null), (StepType.Parallel, null), (StepType.Agent, null), (StepType.ReviewLoop, null), (StepType.ImageGenerate, null));
        (await Check(db, "claude", "ExecuteWorkflow", Args(wf))).Should().NotBeNull();
        var (_, plain) = SeedWorkflow(db, (StepType.ForEach, null), (StepType.Parallel, null), (StepType.Conditional, null));
        (await Check(db, "claude", "ExecuteWorkflow", Args(plain))).Should().BeNull();
    }

    [Fact]
    public async Task A_lineage_over_the_cap_is_refused_not_partly_judged()
    {
        using InferenceApiDbContext db = Db();
        var (project, wf) = SeedWorkflow(db, (StepType.Agent, null));
        Guid origin = await SeedExecution(db, project, wf);
        Guid workspace = Guid.NewGuid();
        db.CompositionWorkspaces.Add(new CompositionWorkspace { Id = workspace, ProjectId = project, OrganizationId = TestOrg, OriginExecutionId = origin });
        for (int i = 0; i < 70; i++)
            db.CompositionRevisions.Add(new CompositionRevision
            {
                Id = Guid.NewGuid(),
                ProjectId = project,
                OrganizationId = TestOrg,
                WorkspaceId = workspace,
                SourceExecutionId = origin,
                ExecutionId = Guid.NewGuid(),
                WorkflowDefinitionId = wf,
            });
        await db.SaveChangesAsync();
        (await Check(db, "claude", "ReviseComposition", Exec(origin))).Should().Be("Cannot confirm this run is allowed at this listing.");
    }

    [Fact]
    public async Task A_carried_override_history_over_the_cap_is_refused()
    {
        using InferenceApiDbContext db = Db();
        var (project, wf) = SeedWorkflow(db, (StepType.Agent, null));
        Guid first = await SeedExecution(db, project, wf);
        Guid current = first;
        for (int i = 0; i < 70; i++)
        {
            Guid next = Guid.NewGuid();
            db.StepChangeRequests.Add(new StepChangeRequest { Id = Guid.NewGuid(), ProjectId = project, ExecutionId = current, SourceExecutionId = next });
            current = next;
        }

        await db.SaveChangesAsync();
        (await Check(db, "chatgpt", "StepChange", Exec(first))).Should().NotBeNull("the chain is longer than the gate will judge");
    }

    [Theory]
    [InlineData("voiceId")]
    [InlineData("projectVoiceId")]
    [InlineData("defaultVoiceId")]
    [InlineData("libraryVoiceId")]
    [InlineData("voiceFromAvatar")]
    [InlineData("VOICEID")]
    public async Task Each_voice_selecting_key_is_refused_at_a_library_voice_listing(string key)
    {
        using InferenceApiDbContext db = Db();
        var (project, wf) = SeedWorkflow(db, (StepType.Agent, null));
        Guid exec = await SeedExecution(db, project, wf);
        Dictionary<string, JsonElement> args = Exec(exec);
        args["overrides"] = JsonSerializer.SerializeToElement(new Dictionary<string, object> { ["s1"] = new Dictionary<string, object> { [key] = "x" } });
        (await Check(db, "chatgpt", "StepChange", args)).Should().NotBeNull(key);
    }

    [Fact]
    public async Task A_voiceover_script_text_override_is_not_a_voice_choice()
    {
        using InferenceApiDbContext db = Db();
        var (project, wf) = SeedWorkflow(db, (StepType.Agent, null));
        Guid exec = await SeedExecution(db, project, wf);
        Dictionary<string, JsonElement> args = Exec(exec);
        args["overrides"] = JsonSerializer.SerializeToElement(new { s1 = new { voiceover = "A new line of script" } });
        (await Check(db, "chatgpt", "StepChange", args)).Should().BeNull();
    }

    [Fact]
    public async Task A_lineage_run_missing_from_executions_is_refused_not_skipped()
    {
        using InferenceApiDbContext db = Db();
        var (project, wf) = SeedWorkflow(db, (StepType.Agent, null));
        Guid origin = await SeedExecution(db, project, wf);
        Guid workspace = Guid.NewGuid();
        db.CompositionWorkspaces.Add(new CompositionWorkspace { Id = workspace, ProjectId = project, OrganizationId = TestOrg, OriginExecutionId = origin });
        db.CompositionRevisions.Add(new CompositionRevision
        {
            Id = Guid.NewGuid(),
            ProjectId = project,
            OrganizationId = TestOrg,
            WorkspaceId = workspace,
            SourceExecutionId = origin,
            ExecutionId = Guid.NewGuid(),
            WorkflowDefinitionId = wf,
        });
        await db.SaveChangesAsync();
        (await Check(db, "claude", "ReviseComposition", Exec(origin))).Should().Be("Cannot confirm this run is allowed at this listing.");
    }

    [Fact]
    public void GenerateSubjectClip_is_not_a_handled_gate_tool()
    {
        McpRunGate.HandledTools.Should().NotContain("GenerateSubjectClip");
        McpRunGate.HandledTools.Should().BeEquivalentTo(new[] { "ExecuteWorkflow", "StepChange", "ReviseComposition", "CreateFromTemplate" });
    }

    [Fact]
    public async Task Duplicate_and_null_lineage_rows_cannot_hide_a_generating_run_past_the_row_budget()
    {
        using InferenceApiDbContext db = Db();
        var (project, plain) = SeedWorkflow(db, (StepType.Agent, null));
        var (_, video) = SeedWorkflow(db, (StepType.VideoGenerate, null));
        Guid origin = await SeedExecution(db, project, plain);
        Guid videoRun = await SeedExecution(db, project, video);
        Guid workspace = Guid.NewGuid();
        db.CompositionWorkspaces.Add(new CompositionWorkspace { Id = workspace, ProjectId = project, OrganizationId = TestOrg, OriginExecutionId = origin });
        for (int i = 0; i < 70; i++)
        {
            // Rows with no creating run, and duplicates of the origin, that would fill a raw row budget.
            db.CompositionWorkspaceVersions.Add(new CompositionWorkspaceVersion { Id = Guid.NewGuid(), WorkspaceId = workspace, ProjectId = project, VersionNumber = i + 1, CreatedByExecutionId = null });
            db.CompositionWorkspaceVersions.Add(new CompositionWorkspaceVersion { Id = Guid.NewGuid(), WorkspaceId = workspace, ProjectId = project, VersionNumber = i + 100, CreatedByExecutionId = origin });
        }

        db.CompositionWorkspaceVersions.Add(new CompositionWorkspaceVersion { Id = Guid.NewGuid(), WorkspaceId = workspace, ProjectId = project, VersionNumber = 500, CreatedByExecutionId = videoRun });
        await db.SaveChangesAsync();
        (await Check(db, "claude", "ReviseComposition", Exec(origin))).Should().NotBeNull("the VideoGenerate run is part of the lineage and must be judged");
    }
}
