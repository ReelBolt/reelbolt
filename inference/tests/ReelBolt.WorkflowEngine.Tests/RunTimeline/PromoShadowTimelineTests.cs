using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Execution;
using ReelBolt.WorkflowEngine.Services.Video.Timeline;
using ReelBolt.WorkflowEngine.Services.Video.Timeline.Anchors;
using ReelBolt.WorkflowEngine.Data;
using ReelBolt.WorkflowEngine.Execution.RunTimeline;
using ReelBolt.WorkflowEngine.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.RunTimeline;

public class PromoShadowTimelineTests
{
    // A recorded promo run, trimmed: three scenes (the middle one silent), direction per scene, two spoken lines.
    private const string Script = """
        {"scenes":[
          {"sceneId":"sc1","voiceover":"Ship faster.","onScreenText":"Ship faster","visualDescription":"dashboard zoom"},
          {"sceneId":"sc2","voiceover":"","onScreenText":"","visualDescription":"logo sting"},
          {"sceneId":"sc3","voiceover":"Try it today.","onScreenText":"Try it","visualDescription":"call to action"}]}
        """;

    // The real DirectorOutput schema, built from the record types (shots, visual theme, audio guidance).
    private static readonly string Direction = System.Text.Json.JsonSerializer.Serialize(
        new ReelBolt.Shared.Data.OutputSchemas.DirectorOutput
        {
            Shots =
            [
                new() { ShotId = "sh1", SceneId = "sc1", Description = "dashboard zoom", StartTime = 0, Duration = 3, Camera = new() { Angle = "low", Movement = "push in", Focus = "chart" }, VisualElements = ["chart", "cursor"] },
                new() { ShotId = "sh2", SceneId = "sc2", Description = "logo sting", StartTime = 3, Duration = 2 },
                new() { ShotId = "sh3", SceneId = "sc3", Description = "call to action", StartTime = 5, Duration = 4 }
            ],
            VisualTheme = new() { Mood = "confident", ColorGrading = "cool", VisualMotifs = ["grid"] },
            Audio = new() { MusicStyle = "upbeat", SoundEffects = "soft clicks" }
        },
        new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));

    private static readonly Guid ScriptStep = Guid.NewGuid();
    private static readonly Guid DirectorStep = Guid.NewGuid();
    private static readonly Guid VoiceStep = Guid.NewGuid();
    private static readonly Guid AuthorStep = Guid.NewGuid();
    private static readonly Guid FilmResult = Guid.NewGuid();

    private static PromoShadowPlan Plan(PromoSceneLength word = PromoSceneLength.Medium, IReadOnlyList<PromoVoiceLine>? voice = null) =>
        PromoShadowTranslator.Translate(Script, Direction,
            voice ?? [new PromoVoiceLine("vo0", 2.41), new PromoVoiceLine("vo1", 1.0)], word,
            new PromoShadowSource(ScriptStep, "Scriptwriter"), new PromoShadowSource(DirectorStep, "Director"),
            new PromoShadowSource(VoiceStep, "Voiceover"), new PromoShadowSource(AuthorStep, "Author"), FilmResult);

    [Fact]
    public void Scenes_go_to_script_direction_to_direction_voice_to_voice_and_one_film_item()
    {
        PromoShadowPlan plan = Plan();

        Assert.Equal(3, plan.Actions.Count(a => a.Kind == TimelineActionKind.WriteScene && a.Lane == TimelineLane.Script));
        Assert.Equal(4, plan.Actions.Count(a => a.Kind == TimelineActionKind.DirectScene && a.Lane == TimelineLane.Direction));
        Assert.Contains(plan.Actions, a => a.Kind == TimelineActionKind.DirectScene && a.Ids.Count == 0 && a.Text.Contains("mood: confident"));
        TimelineAction[] voice = plan.Actions.Where(a => a.Lane == TimelineLane.Voice).ToArray();
        Assert.Equal(["sc1", "vo0"], voice[0].Ids);
        Assert.Equal(["sc3", "vo1"], voice[1].Ids);
        TimelineAction film = Assert.Single(plan.Actions, a => a.Kind == TimelineActionKind.PlaceFilm);
        Assert.Equal(TimelineLane.Composition, film.Lane);
        Assert.Equal([FilmResult.ToString("D"), "sc1", "sc2", "sc3"], film.Ids);
        Assert.Equal(AuthorStep, film.AuthorStep);
        Assert.Equal("Ship faster.", plan.Actions.First(a => a.Kind == TimelineActionKind.WriteScene).Text);
        Assert.Contains("movement: push in", plan.Actions.First(a => a.Kind == TimelineActionKind.DirectScene).Text);
        Assert.DoesNotContain(plan.Actions.Where(a => a.Kind == TimelineActionKind.DirectScene), a => a.Text.Contains("StartTime") || a.Words.Count > 0);
    }

    [Fact]
    public void Scene_timing_follows_the_spoken_length_like_the_staged_timing_file()
    {
        PromoShadowPlan plan = Plan(PromoSceneLength.Long);

        Assert.Equal((int)Math.Ceiling(2.41 * 30), plan.Timing[0].DurationFrames);
        Assert.True(plan.Timing[0].FromVoice);
        Assert.Equal(30, plan.Timing[2].DurationFrames);
        // The silent scene takes the template's duration word.
        Assert.False(plan.Timing[1].FromVoice);
        Assert.Equal(PromoShadowTranslator.FramesFor(PromoSceneLength.Long), plan.Timing[1].DurationFrames);
    }

    [Fact]
    public void Without_voice_every_scene_takes_the_duration_word_and_no_number_reaches_an_action()
    {
        PromoShadowPlan plan = Plan(PromoSceneLength.Short, []);

        Assert.All(plan.Timing, t => Assert.Equal(90, t.DurationFrames));
        Assert.DoesNotContain(plan.Actions, a => a.Lane == TimelineLane.Voice);
        Assert.All(plan.Actions.Where(a => a.Kind == TimelineActionKind.WriteScene), a => Assert.Equal("short", a.Words["length"]));
        Assert.All(plan.Actions, a => Assert.DoesNotContain(a.Words.Values, v => v.Any(char.IsDigit)));
    }

    [Fact]
    public void Output_that_is_not_a_script_yields_an_empty_plan()
    {
        PromoShadowPlan plan = PromoShadowTranslator.Translate("no json", null, [], PromoSceneLength.Medium,
            new PromoShadowSource(ScriptStep, "S"), null, null, new PromoShadowSource(AuthorStep, "A"));
        Assert.Empty(plan.Actions);
    }

    [Fact]
    public void Translation_is_deterministic()
    {
        Assert.Equal(
            TimelineItemKeys.KeysFor(Plan().Actions),
            TimelineItemKeys.KeysFor(Plan().Actions));
    }

    private static EditTimeline Seed(Guid project) => new(
        Guid.NewGuid(), project, "Shadow timeline",
        new EditTimelineSettings(1920, 1080, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0), [], []);

    private static TimelineBatch Batch(Guid run, IReadOnlyList<TimelineAction> actions) =>
        new(Guid.NewGuid(), run, Guid.NewGuid(), null, null, null, null, null, TimelineBatchMode.Replace, 0, 1, 1, 0, actions);

    [Fact]
    public void A_recorded_promo_run_folds_into_a_document_the_validator_accepts()
    {
        Guid project = Guid.NewGuid();
        Guid file1 = Guid.NewGuid();
        Guid file2 = Guid.NewGuid();
        // What the writer measures: the render probed by ffprobe, the lines as the Voiceover step stored them.
        string voiceOutput = """{"view":{"lines":[{"id":"vo0","status":"ok","storageKey":"projects/p/agentFiles/voiceover/vo0.wav","durationSec":2.41},{"id":"vo1","status":"ok","durationSec":1.0}]}}""";
        PromoAnchors anchors = new PromoAnchors()
            .WithFilm(FilmResult, 11.5)
            .WithVoice(PromoShadowTimelineWriter.ReadVoiceLines(voiceOutput).Select((l, i) => l with { ProjectFileId = i == 0 ? file1 : file2 }));
        EditTimeline seed = Seed(project);
        PromoShadowPlan plan = Plan();

        TimelineFoldResult r = new TimelineFold(new TimelinePrimitives(), anchors).Fold(seed, [Batch(seed.Id, plan.Actions)]);

        Assert.Empty(r.Dropped);
        Assert.Equal(plan.Actions.Count, r.Applied.Count);
        Track film = Assert.Single(r.Document.Tracks, t => t.Name == TimelineFold.VideoTrack);
        MediaClip clip = Assert.IsType<MediaClip>(Assert.Single(film.Items));
        Assert.Equal(AssetRefKind.StepResult, clip.AssetRef.Kind);
        Assert.Equal(FilmResult, clip.AssetRef.StepResultId);
        Assert.Equal(345, clip.RecordOut);
        Track voiceTrack = Assert.Single(r.Document.Tracks, t => t.Name == "Voice");
        Assert.Equal(2, voiceTrack.Items.Count);
        // Each scene's clip names its own line's file, never another line's audio.
        MediaClip[] voiceClips = [.. voiceTrack.Items.OfType<MediaClip>().OrderBy(c => c.RecordIn)];
        Assert.Equal([file1, file2], voiceClips.Select(c => c.AssetRef.ProjectFileId!.Value).ToArray());
        Assert.All(voiceClips, c => Assert.Equal(AssetRefKind.ProjectFile, c.AssetRef.Kind));
        Assert.All(voiceClips, c => Assert.Equal(0, c.SourceIn));
        // sc1 is as long as it is spoken (73 frames); sc2 has no voice and takes the medium word (150); sc3 starts after both.
        Assert.Equal([0L, 73L, 223L], r.Document.Markers.Where(m => m.Name.StartsWith(TimelineFold.SceneMarkerPrefix)).Select(m => m.Frame).ToArray());
        Assert.Equal(4, r.Document.Markers.Count(m => m.Name.StartsWith(TimelineFold.DirectionMarkerPrefix)));

        ValidationResult v = EditTimelineValidator.Validate(r.Document, new EditTimelineValidationContext(
            project,
            ShadowTimelineWriter.AssetDurations(r.Document, anchors),
            ShadowTimelineWriter.Owners(anchors, AssetRefKind.ProjectFile, project),
            ShadowTimelineWriter.Owners(anchors, AssetRefKind.StepResult, project)));
        Assert.Empty(v.Violations);
    }

    [Fact]
    public void A_film_without_a_probed_length_drops_instead_of_guessing()
    {
        EditTimeline seed = Seed(Guid.NewGuid());

        TimelineFoldResult r = new TimelineFold(new TimelinePrimitives(), new PromoAnchors()).Fold(seed, [Batch(seed.Id, Plan().Actions)]);

        Assert.Contains(r.Dropped, d => d.Reason == TimelineDropReason.TargetGone);
        Assert.DoesNotContain(r.Document.Tracks, t => t.Name == TimelineFold.VideoTrack);
    }

    [Fact]
    public void Shadow_only_run_leaves_voice_clips_out_with_a_typed_drop_and_keeps_scenes_and_film()
    {
        // No line file is registered in a shadow-only run, so no line has a project file id.
        PromoAnchors anchors = new PromoAnchors()
            .WithFilm(FilmResult, 11.5)
            .WithVoice(PromoShadowTimelineWriter.ReadVoiceLines("""{"view":{"lines":[{"id":"vo0","status":"ok","durationSec":2.41},{"id":"vo1","status":"ok","durationSec":1.0}]}}"""));
        EditTimeline seed = Seed(Guid.NewGuid());

        TimelineFoldResult r = new TimelineFold(new TimelinePrimitives(), anchors).Fold(seed, [Batch(seed.Id, Plan().Actions)]);

        Assert.Equal(2, r.Dropped.Count(d => d.Reason == TimelineDropReason.VoiceLineUnregistered));
        Assert.Equal("voice_line_unregistered", TimelineDropReasons.Word(TimelineDropReason.VoiceLineUnregistered));
        Assert.DoesNotContain(r.Document.Tracks, t => t.Name == "Voice");
        Assert.Single(Assert.Single(r.Document.Tracks, t => t.Name == TimelineFold.VideoTrack).Items);
        Assert.Equal(3, r.Document.Markers.Count(m => m.Name.StartsWith(TimelineFold.SceneMarkerPrefix)));
    }

    private sealed class FixedFilmLength(double? sec) : IPromoFilmLength
    {
        public Task<double?> ProbeSecAsync(WorkflowExecution execution, WorkflowStep step, string storageKey, CancellationToken ct) => Task.FromResult(sec);
    }

    private static async Task<(ServiceProvider Sp, ExecutionLeaseService Lease, Guid Project, Guid Exec)> PromoRunAsync(bool registerLineFiles)
    {
        ServiceCollection sc = new();
        string name = Guid.NewGuid().ToString();
        sc.AddDbContext<WorkflowEngineDbContext>(o => o.UseInMemoryDatabase(name));
        ServiceProvider sp = sc.BuildServiceProvider();
        ExecutionLeaseService lease = new(sp.GetRequiredService<IServiceScopeFactory>(), new ConfigurationBuilder().Build(), NullLogger<ExecutionLeaseService>.Instance);
        Guid project = Guid.NewGuid();
        Guid exec = Guid.NewGuid();
        using IServiceScope scope = sp.CreateScope();
        WorkflowEngineDbContext db = scope.ServiceProvider.GetRequiredService<WorkflowEngineDbContext>();
        db.Projects.Add(new Project { Id = project });
        db.WorkflowExecutions.Add(new WorkflowExecution { Id = exec, ProjectId = project, LeaseOwner = lease.InstanceId });

        AgentDefinition Agent(AgentType t) => new() { Id = Guid.NewGuid(), Name = t.ToString(), AgentType = t };
        WorkflowStep Step(int order, AgentDefinition a, StepType st = StepType.Agent) => new() { Id = Guid.NewGuid(), StepOrder = order, StepType = st, AgentDefinitionId = a.Id, AgentDefinition = a };
        WorkflowStepResult Result(WorkflowStep st, Guid? id = null, string? json = null, string? key = null) => new()
        {
            Id = id ?? Guid.NewGuid(),
            WorkflowExecutionId = exec,
            WorkflowStepId = st.Id,
            WorkflowStep = st,
            Status = StepStatus.Completed,
            OutputJson = json ?? "{}",
            OutputStorageKey = key,
            ExecutedAt = DateTime.UtcNow
        };

        WorkflowStep script = Step(1, Agent(AgentType.ScriptwriterAgent));
        WorkflowStep voice = Step(2, Agent(AgentType.VideoTransform), StepType.Voiceover);
        WorkflowStep author = Step(4, Agent(AgentType.AuthorAgent));
        string voiceOut = """{"view":{"lines":[{"id":"vo0","status":"ok","storageKey":"projects/p/agentFiles/voiceover/vo0.wav","durationSec":2.41},{"id":"vo1","status":"ok","storageKey":"projects/p/agentFiles/voiceover/vo1.wav","durationSec":1.0}]}}""";
        db.WorkflowStepResults.AddRange(Result(script, json: Script), Result(voice, json: voiceOut), Result(author, FilmResult, key: $"projects/{project:D}/outputFiles/film.mp4"));
        if (registerLineFiles)
        {
            db.ProjectFiles.Add(new ProjectFile { Id = Guid.NewGuid(), ProjectId = project, StorageKey = "projects/p/agentFiles/voiceover/vo0.wav" });
            db.ProjectFiles.Add(new ProjectFile { Id = Guid.NewGuid(), ProjectId = project, StorageKey = "projects/p/agentFiles/voiceover/vo1.wav" });
        }

        await db.SaveChangesAsync();
        return (sp, lease, project, exec);
    }

    private static async Task<(TimelineCommitResult Result, EditTimeline Head)> CommitPromoAsync(bool registerLineFiles)
    {
        (ServiceProvider sp, ExecutionLeaseService lease, Guid project, Guid exec) = await PromoRunAsync(registerLineFiles);
        PromoAnchorsPart part = new(sp.GetRequiredService<IServiceScopeFactory>(), new FixedFilmLength(11.5), NullLogger<PromoAnchorsPart>.Instance);
        RunTimelineService svc = new(
            sp.GetRequiredService<IServiceScopeFactory>(), new TimelineFold(new TimelinePrimitives(), new NoTimelineAnchors()), lease, new TimelineAnchorsResolver([part]));
        await svc.EnsureAsync(exec, RunTimelineService.WriteDoc(Seed(project)), default);

        // The runs and requests the writer sends: plan order, split where the author changes, one loop slot each.
        TimelineCommitResult r = new(true, [], [], 0);
        List<TimelineActionDrop> dropped = [];
        long revision = 0;
        int slot = 0;
        foreach (IReadOnlyList<TimelineAction> run in PromoShadowTimelineWriter.ByAuthor(Plan().Actions))
        {
            r = await svc.CommitAsync(PromoShadowTimelineWriter.RequestFor(exec, Guid.NewGuid(), slot++, run, revision), default);
            Assert.True(r.Ok, r.Refusal + string.Join("; ", r.Violations ?? []));
            dropped.AddRange(r.Dropped);
            revision = r.Revision;
        }

        r = r with { Dropped = dropped };
        return (r, RunTimelineService.ReadDoc((await svc.GetHeadAsync(exec, default))!.DocumentJson));
    }

    [Fact]
    public async Task A_promo_commit_through_the_service_folds_with_real_film_and_voice_anchors_and_drops_nothing()
    {
        (TimelineCommitResult r, EditTimeline head) = await CommitPromoAsync(registerLineFiles: true);

        Assert.True(r.Ok, string.Join("; ", r.Violations ?? []));
        Assert.Empty(r.Dropped);
        MediaClip film = Assert.IsType<MediaClip>(Assert.Single(Assert.Single(head.Tracks, t => t.Name == TimelineFold.VideoTrack).Items));
        Assert.Equal(FilmResult, film.AssetRef.StepResultId);
        MediaClip[] voice = [.. Assert.Single(head.Tracks, t => t.Name == "Voice").Items.OfType<MediaClip>().OrderBy(c => c.RecordIn)];
        Assert.Equal(2, voice.Length);
        Assert.NotEqual(voice[0].AssetRef.ProjectFileId, voice[1].AssetRef.ProjectFileId);
    }

    [Fact]
    public async Task A_shadow_only_promo_commit_through_the_service_drops_only_the_unregistered_voice_lines()
    {
        (TimelineCommitResult r, EditTimeline head) = await CommitPromoAsync(registerLineFiles: false);

        Assert.True(r.Ok, string.Join("; ", r.Violations ?? []));
        Assert.Equal(2, r.Dropped.Count);
        Assert.All(r.Dropped, d => Assert.Equal(TimelineDropReason.VoiceLineUnregistered, d.Reason));
        Assert.Single(Assert.Single(head.Tracks, t => t.Name == TimelineFold.VideoTrack).Items);
    }

    private static long[] SceneMarkerFrames(EditTimeline doc) =>
        [.. doc.Markers.Where(m => m.Name.StartsWith(TimelineFold.SceneMarkerPrefix)).Select(m => m.Frame)];

    [Fact]
    public async Task ByAuthor_commit_through_the_service_keeps_the_single_batch_scene_markers()
    {
        (TimelineCommitResult r, EditTimeline head) = await CommitPromoAsync(registerLineFiles: true);

        Assert.True(r.Ok);
        long[] frames = SceneMarkerFrames(head);
        Assert.True(frames.SequenceEqual([0L, 73L, 223L]), "observed scene marker frames: [" + string.Join(", ", frames) + "]");
    }

    [Fact]
    public void ByAuthor_groups_folded_as_consecutive_batches_match_one_batch_of_the_plan()
    {
        Guid project = Guid.NewGuid();
        Guid file1 = Guid.NewGuid();
        Guid file2 = Guid.NewGuid();
        string voiceOutput = """{"view":{"lines":[{"id":"vo0","status":"ok","storageKey":"projects/p/agentFiles/voiceover/vo0.wav","durationSec":2.41},{"id":"vo1","status":"ok","durationSec":1.0}]}}""";
        PromoAnchors anchors = new PromoAnchors()
            .WithFilm(FilmResult, 11.5)
            .WithVoice(PromoShadowTimelineWriter.ReadVoiceLines(voiceOutput).Select((l, i) => l with { ProjectFileId = i == 0 ? file1 : file2 }));
        EditTimeline seed = Seed(project);
        PromoShadowPlan plan = Plan();

        EditTimeline single = new TimelineFold(new TimelinePrimitives(), anchors).Fold(seed, [Batch(seed.Id, plan.Actions)]).Document;
        TimelineBatch[] split = [.. PromoShadowTimelineWriter.ByAuthor(plan.Actions).Select(g => Batch(seed.Id, g))];
        EditTimeline grouped = new TimelineFold(new TimelinePrimitives(), anchors).Fold(seed, split).Document;

        static long[] VoiceIns(EditTimeline d) =>
            [.. d.Tracks.Single(t => t.Name == "Voice").Items.OfType<MediaClip>().Select(c => c.RecordIn).OrderBy(x => x)];
        long[] sf = SceneMarkerFrames(single), gf = SceneMarkerFrames(grouped);
        long[] sv = VoiceIns(single), gv = VoiceIns(grouped);
        string observed = $"single markers [{string.Join(", ", sf)}] voice [{string.Join(", ", sv)}]; grouped ({split.Length} batches) markers [{string.Join(", ", gf)}] voice [{string.Join(", ", gv)}]";
        Assert.True(sf.SequenceEqual([0L, 73L, 223L]), observed);
        Assert.True(gf.SequenceEqual(sf), observed);
        Assert.True(gv.SequenceEqual(sv), observed);
    }

    private static PromoAnchorsPart PromoPart(ServiceProvider sp) =>
        new(sp.GetRequiredService<IServiceScopeFactory>(), new FixedFilmLength(11.5), NullLogger<PromoAnchorsPart>.Instance);

    [Fact]
    public async Task The_promo_part_answers_for_a_clean_promo_run_and_nothing_for_a_quarantined_or_held_one()
    {
        (ServiceProvider sp, _, Guid project, Guid exec) = await PromoRunAsync(registerLineFiles: true);
        Assert.NotNull(await PromoPart(sp).TryResolveAsync(exec, project, default));

        using (IServiceScope s = sp.CreateScope())
        {
            WorkflowEngineDbContext db = s.ServiceProvider.GetRequiredService<WorkflowEngineDbContext>();
            (await db.WorkflowExecutions.FindAsync(exec))!.FirstStartedAt = DateTime.UtcNow.AddHours(-2);
            (await db.Projects.FindAsync(project))!.ContentQuarantinedAt = DateTime.UtcNow;
            await db.SaveChangesAsync();
        }

        Assert.Null(await PromoPart(sp).TryResolveAsync(exec, project, default));

        (ServiceProvider sp2, _, Guid project2, Guid exec2) = await PromoRunAsync(registerLineFiles: true);
        using (IServiceScope s = sp2.CreateScope())
        {
            WorkflowEngineDbContext db = s.ServiceProvider.GetRequiredService<WorkflowEngineDbContext>();
            (await db.WorkflowExecutions.FindAsync(exec2))!.FirstStartedAt = DateTime.UtcNow.AddHours(-2);
            (await db.Projects.FindAsync(project2))!.CsamOutputHoldAt = DateTime.UtcNow;
            await db.SaveChangesAsync();
        }

        Assert.Null(await PromoPart(sp2).TryResolveAsync(exec2, project2, default));
    }

    [Fact]
    public void Scene_ids_and_text_that_do_not_fit_the_document_rules_never_reach_a_name()
    {
        string script = "{\"scenes\":[{\"sceneId\":\"a b<script>\",\"voiceover\":\"hi\u202Eyou\",\"visualDescription\":\"v\"},{\"sceneId\":\"ok_2\",\"voiceover\":\"\",\"visualDescription\":\"v\"}]}";
        PromoShadowPlan plan = PromoShadowTranslator.Translate(script, null, [], PromoSceneLength.Short,
            new PromoShadowSource(ScriptStep, "S"), null, null, new PromoShadowSource(AuthorStep, "A"), FilmResult);

        Assert.Equal(["sc1", "ok_2"], plan.Actions.Where(a => a.Kind == TimelineActionKind.WriteScene).Select(a => a.Ids[0]).ToArray());

        EditTimeline seed = Seed(Guid.NewGuid());
        TimelineFoldResult r = new TimelineFold(new TimelinePrimitives(), new PromoAnchors().WithFilm(FilmResult, 5)).Fold(seed, [Batch(seed.Id, plan.Actions)]);
        Marker first = r.Document.Markers.First(m => m.Name == TimelineFold.SceneMarkerPrefix + "sc1");
        Assert.DoesNotContain('\u202E', first.Note);
        Assert.Equal("hiyou", first.Note);

        // An unsafe id offered directly (not through the translator) drops instead of becoming a name.
        TimelineAction odd = new(TimelineActionKind.WriteScene, TimelineLane.Script, ["a b"], new Dictionary<string, string>(), "x", "r", "A", AuthorStep);
        Assert.Contains(new TimelineFold(new TimelinePrimitives(), new PromoAnchors()).Fold(seed, [Batch(seed.Id, [odd])]).Dropped, d => d.Reason == TimelineDropReason.TargetGone);
    }

    [Fact]
    public void A_failed_middle_line_does_not_shift_later_scenes_audio_or_timing()
    {
        const string script = """{"scenes":[{"sceneId":"a","voiceover":"one","visualDescription":"v"},{"sceneId":"b","voiceover":"two","visualDescription":"v"},{"sceneId":"c","voiceover":"three","visualDescription":"v"}]}""";
        const string voice = """{"view":{"lines":[{"id":"vo0","status":"ok","durationSec":2.0},{"id":"vo1","status":"failed","startSec":2.0},{"id":"vo2","status":"ok","durationSec":3.0}]}}""";
        PromoShadowPlan plan = PromoShadowTranslator.Translate(script, null, PromoShadowTimelineWriter.ReadVoiceLines(voice), PromoSceneLength.Short,
            new PromoShadowSource(ScriptStep, "S"), null, new PromoShadowSource(VoiceStep, "V"), new PromoShadowSource(AuthorStep, "A"));

        Assert.Equal([["a", "vo0"], ["c", "vo2"]], plan.Actions.Where(a => a.Kind == TimelineActionKind.PlaceSceneVoice).Select(a => a.Ids.ToArray()).ToArray());
        Assert.Equal([60, 90, 90], plan.Timing.Select(t => t.DurationFrames).ToArray());
        Assert.Equal([true, false, true], plan.Timing.Select(t => t.FromVoice).ToArray());
    }

    [Fact]
    public void A_scene_without_voice_takes_the_duration_word_of_its_own_script_length_else_the_default()
    {
        const string script = """{"scenes":[{"sceneId":"a","voiceover":"","duration":2,"visualDescription":"v"},{"sceneId":"b","voiceover":"","duration":5,"visualDescription":"v"},{"sceneId":"c","voiceover":"","duration":9,"visualDescription":"v"},{"sceneId":"d","voiceover":"","visualDescription":"v"}]}""";
        PromoShadowPlan plan = PromoShadowTranslator.Translate(script, null, [], PromoSceneLength.Medium,
            new PromoShadowSource(ScriptStep, "S"), null, null, new PromoShadowSource(AuthorStep, "A"));

        Assert.Equal([90, 150, 240, 150], plan.Timing.Select(t => t.DurationFrames).ToArray());
        Assert.Equal(["short", "medium", "long", "medium"], plan.Actions.Where(x => x.Kind == TimelineActionKind.WriteScene).Select(x => x.Words["length"]).ToArray());
    }

    private sealed class FakeVoiceFiles : IPromoVoiceFiles
    {
        public List<string> Registered { get; } = [];

        public Task<Guid?> RegisterAsync(Guid projectId, string storageKey, string fileName, CancellationToken ct)
        {
            Registered.Add(storageKey);
            return Task.FromResult<Guid?>(Guid.NewGuid());
        }
    }

    [Fact]
    public async Task Spoken_lines_register_as_project_files_whenever_the_shadow_runs()
    {
        FakeVoiceFiles files = new();
        ServiceProvider sp = new ServiceCollection().AddSingleton<IPromoVoiceFiles>(files).BuildServiceProvider();
        PromoShadowTimelineWriter writer = new(
            sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<PromoShadowTimelineWriter>.Instance);

        IReadOnlyList<PromoVoiceLine> registered = await writer.RegisterVoiceFilesAsync(sp, Context(), CancellationToken.None);

        Assert.Equal(["projects/p/agentFiles/voiceover/vo0.wav", "projects/p/agentFiles/voiceover/vo1.wav"], files.Registered);
        Assert.All(registered, l => Assert.NotNull(l.ProjectFileId));
    }

    private sealed class RecordingWriter : IRunTimelineWriter
    {
        public List<TimelineCommitRequest> Commits { get; } = [];
        public bool Throw { get; set; }
        public int RefuseFromCommit { get; set; } = int.MaxValue;
        public List<Guid> Superseded { get; } = [];
        public List<TimelineActionDrop> DroppedOnEveryCommit { get; } = [];

        public Task<RunTimelineHead> EnsureAsync(Guid executionId, string seedDocumentJson, CancellationToken ct) =>
            Task.FromResult(new RunTimelineHead(executionId, Guid.NewGuid(), 4, 1, seedDocumentJson));

        public Task<TimelineCommitResult> CommitAsync(TimelineCommitRequest request, CancellationToken ct)
        {
            if (Throw)
                throw new InvalidOperationException("boom");
            Commits.Add(request);
            return Task.FromResult(Commits.Count - 1 >= RefuseFromCommit
                ? TimelineCommitResult.Refused(TimelineRefusalReason.InvalidAction, 5)
                : new TimelineCommitResult(true, ["a"], [.. DroppedOnEveryCommit], 5));
        }

        public Task<TimelineSupersedeResult> SupersedeAsync(Guid executionId, Guid stepResultId, CancellationToken ct)
        {
            Superseded.Add(stepResultId);
            return Task.FromResult(new TimelineSupersedeResult(TimelineSupersedeOutcome.NothingToSupersede, 0, 0));
        }
    }

    private static StepExecutionContext Context(bool newEngine = false)
    {
        WorkflowStep Step(int order, AgentType type, StepType st = StepType.Agent, Guid? id = null) => new()
        {
            Id = id ?? Guid.NewGuid(),
            StepOrder = order,
            StepType = st,
            AgentDefinition = new AgentDefinition { Name = type.ToString(), AgentType = type }
        };

        List<WorkflowStep> steps =
        [
            Step(1, AgentType.ScriptwriterAgent, id: ScriptStep),
            Step(2, AgentType.VideoTransform, StepType.Voiceover, VoiceStep),
            Step(3, AgentType.DirectorAgent, id: DirectorStep),
            Step(4, AgentType.AuthorAgent, id: AuthorStep),
            Step(5, AgentType.ReviewAgent, StepType.ReviewLoop)
        ];
        if (newEngine)
        {
            WorkflowStep render = Step(6, AgentType.VideoTransform, StepType.TimelineRender);
            render.TimelineRenderConfigJson = """{"version":1,"useRunTimeline":true}""";
            steps.Add(render);
        }

        string voice = """{"view":{"lines":[{"id":"vo0","status":"ok","storageKey":"projects/p/agentFiles/voiceover/vo0.wav","durationSec":2.41},{"id":"vo1","status":"ok","storageKey":"projects/p/agentFiles/voiceover/vo1.wav","durationSec":1.0}]}}""";
        return new StepExecutionContext
        {
            Execution = new WorkflowExecution { Id = Guid.NewGuid() },
            Step = steps[4],
            AllSteps = steps,
            AccumulatedOutput = "",
            CurrentStepIndex = 4,
            IterationCount = 0,
            CorrelationId = "c",
            StepResultId = Guid.NewGuid(),
            StepOutputHistory =
            [
                new StepOutputHistoryEntry(1, "script", Script),
                new StepOutputHistoryEntry(2, "voice", voice),
                new StepOutputHistoryEntry(3, "direction", Direction),
                new StepOutputHistoryEntry(4, "author", "{}")
            ]
        };
    }

    private static PromoShadowTimelineWriter Writer(RecordingWriter rec)
    {
        ServiceProvider sp = new ServiceCollection().AddSingleton<IRunTimelineWriter>(rec).BuildServiceProvider();
        return new PromoShadowTimelineWriter(
            sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<PromoShadowTimelineWriter>.Instance);
    }

    [Fact]
    public async Task A_run_not_on_the_new_engine_writes_nothing()
    {
        RecordingWriter rec = new();
        await Writer(rec).RecordAsync(Context(), CancellationToken.None);
        Assert.Empty(rec.Commits);
    }

    [Fact]
    public async Task A_run_on_the_new_engine_commits_plan_order_runs_one_per_author_change_on_the_four_promo_lanes_from_the_head_revision()
    {
        RecordingWriter rec = new();
        await Writer(rec).RecordAsync(Context(true), CancellationToken.None);

        // The script and voice alternate scene by scene, so the plan is several runs, and the runs rebuild the plan exactly.
        Assert.True(rec.Commits.Count > 3);
        Assert.Equal(4, rec.Commits[0].BaseRevision);
        Assert.All(rec.Commits.Skip(1), c => Assert.Equal(5, c.BaseRevision));
        Assert.Equal(Enumerable.Range(0, rec.Commits.Count).Select(i => (int?)i), rec.Commits.Select(c => c.LoopSlot));
        Assert.All(rec.Commits, c =>
        {
            Assert.Equal(TimelineBatchMode.Replace, c.Mode);
            Assert.Equal(
                new[] { TimelineLane.Script, TimelineLane.Direction, TimelineLane.Voice, TimelineLane.Composition }.Order(),
                c.WritableLanes!.Order());
            Assert.All(c.Actions, a => Assert.Contains(a.Lane, c.WritableLanes!));
            Assert.All(c.Actions, a => Assert.Equal(c.WorkflowStepId, a.AuthorStep));
        });
        PromoShadowPlan plan = PromoShadowTimelineWriter.BuildPlan(Context())!;
        Assert.Equal(TimelineItemKeys.KeysFor(plan.Actions).Count, rec.Commits.Sum(c => c.Actions.Count));
    }

    [Fact]
    public void A_run_of_one_author_past_the_batch_cap_continues_in_a_further_run_and_drops_nothing()
    {
        Guid author = Guid.NewGuid();
        TimelineAction A(int i) => new(TimelineActionKind.WriteScene, TimelineLane.Script, [$"s{i}"], new Dictionary<string, string>(), "", "", "S", author);
        TimelineAction[] actions = [.. Enumerable.Range(0, TimelineCommitRequest.MaxActionsPerBatch * 2 + 5).Select(A)];

        IReadOnlyList<TimelineAction>[] runs = [.. PromoShadowTimelineWriter.ByAuthor(actions)];

        Assert.Equal(3, runs.Length);
        Assert.Equal(actions, runs.SelectMany(r => r));
        Assert.All(runs, r => Assert.True(r.Count <= TimelineCommitRequest.MaxActionsPerBatch));
    }

    [Fact]
    public async Task A_refused_run_takes_back_the_earlier_runs_and_fails_the_step_with_the_named_code()
    {
        RecordingWriter rec = new() { RefuseFromCommit = 2 };
        StepExecutionContext ctx = Context(true);
        PromoShadowTimelineException ex = await Assert.ThrowsAsync<PromoShadowTimelineException>(
            () => Writer(rec).RecordAsync(ctx, CancellationToken.None));

        Assert.Equal("RENDER_NOT_WRITTEN", PromoShadowTimelineException.Code);
        Assert.NotNull(ex);
        Assert.Equal(3, rec.Commits.Count);
        Assert.Equal(2, rec.Superseded.Count);
        Assert.All(rec.Superseded, id => Assert.NotEqual(ctx.StepResultId, id));
        Assert.All(rec.Commits, c => Assert.Equal(rec.Superseded[0], c.StepResultId));
    }

    [Fact]
    public async Task A_failing_writer_fails_the_step_on_the_new_engine_and_is_not_asked_otherwise()
    {
        RecordingWriter rec = new() { Throw = true };
        await Assert.ThrowsAsync<PromoShadowTimelineException>(() => Writer(rec).RecordAsync(Context(true), CancellationToken.None));
        await Writer(rec).RecordAsync(Context(), CancellationToken.None);
    }

    private static async Task<long> CommitPlanAsync(RunTimelineService svc, Guid exec, Guid record, PromoShadowPlan plan, long revision)
    {
        await PromoShadowTimelineWriter.CommitRecordAsync(svc, exec, record, plan.Actions, revision, NullLogger.Instance, default);
        return (await svc.GetHeadAsync(exec, default))!.Revision;
    }

    private static long[] VoiceRecordIns(EditTimeline d) =>
        [.. d.Tracks.Where(t => t.Name == "Voice").SelectMany(t => t.Items.OfType<MediaClip>()).Select(c => c.RecordIn).OrderBy(x => x)];

    [Fact]
    public async Task A_re_record_with_a_different_run_shape_leaves_the_head_equal_to_the_single_batch_fold_of_the_new_plan()
    {
        (ServiceProvider sp, ExecutionLeaseService lease, Guid project, Guid exec) = await PromoRunAsync(registerLineFiles: true);
        RunTimelineService svc = new(
            sp.GetRequiredService<IServiceScopeFactory>(), new TimelineFold(new TimelinePrimitives(), new NoTimelineAnchors()), lease, new TimelineAnchorsResolver([PromoPart(sp)]));
        await svc.EnsureAsync(exec, RunTimelineService.WriteDoc(Seed(project)), default);

        PromoShadowPlan planA = Plan();
        PromoShadowPlan planB = Plan(voice: [new PromoVoiceLine("vo1", 1.0)]);
        Guid record = PromoShadowTimelineWriter.RecordId(exec, Guid.NewGuid());
        long rev = await CommitPlanAsync(svc, exec, record, planA, 0);
        long runsA = PromoShadowTimelineWriter.ByAuthor(planA.Actions).Count();
        long runsB = PromoShadowTimelineWriter.ByAuthor(planB.Actions).Count();
        long revAfterA = rev;
        rev = await CommitPlanAsync(svc, exec, record, planB, rev);

        EditTimeline head = RunTimelineService.ReadDoc((await svc.GetHeadAsync(exec, default))!.DocumentJson);
        int live = (await svc.ListBatchesAsync(exec, false, default)).Count;

        string voiceOutput = """{"view":{"lines":[{"id":"vo0","status":"ok","storageKey":"projects/p/agentFiles/voiceover/vo0.wav","durationSec":2.41},{"id":"vo1","status":"ok","storageKey":"projects/p/agentFiles/voiceover/vo1.wav","durationSec":1.0}]}}""";
        PromoAnchors anchors = new PromoAnchors()
            .WithFilm(FilmResult, 11.5)
            .WithVoice(PromoShadowTimelineWriter.ReadVoiceLines(voiceOutput).Select(l => l with { ProjectFileId = Guid.NewGuid() }));
        EditTimeline seed = Seed(project);
        EditTimeline expected = new TimelineFold(new TimelinePrimitives(), anchors).Fold(seed, [Batch(seed.Id, planB.Actions)]).Document;

        string observed = $"runsA={runsA} runsB={runsB} revAfterA={revAfterA} head markers [{string.Join(", ", SceneMarkerFrames(head))}] voice RecordIns [{string.Join(", ", VoiceRecordIns(head))}]; "
            + $"single-batch plan B markers [{string.Join(", ", SceneMarkerFrames(expected))}] voice [{string.Join(", ", VoiceRecordIns(expected))}]; live batches={live}";
        Assert.True(SceneMarkerFrames(head).SequenceEqual(SceneMarkerFrames(expected)), observed);
        Assert.True(VoiceRecordIns(head).SequenceEqual(VoiceRecordIns(expected)), observed);
        Assert.True(live == (int)runsB, observed);
    }

    [Fact]
    public void The_promo_record_is_filed_apart_from_the_step_result_the_reviewer_writes_under_and_is_stable_across_retries()
    {
        Guid exec = Guid.NewGuid();
        Guid reviewStep = Guid.NewGuid();

        Guid record = PromoShadowTimelineWriter.RecordId(exec, reviewStep);

        Assert.Equal(record, PromoShadowTimelineWriter.RecordId(exec, reviewStep));
        Assert.NotEqual(record, PromoShadowTimelineWriter.RecordId(exec, Guid.NewGuid()));
        Assert.NotEqual(record, PromoShadowTimelineWriter.RecordId(Guid.NewGuid(), reviewStep));
        Assert.NotEqual(reviewStep, record);
    }

    private static async Task<PromoShadowTimelineException> DropFailureAsync(TimelineDropReason reason, bool filmProbed)
    {
        RecordingWriter rec = new();
        rec.DroppedOnEveryCommit.Add(new TimelineActionDrop("x", reason));
        return await Assert.ThrowsAsync<PromoShadowTimelineException>(() =>
            PromoShadowTimelineWriter.CommitRecordAsync(rec, Guid.NewGuid(), Guid.NewGuid(), Plan().Actions, 1, NullLogger.Instance, CancellationToken.None, filmProbed));
    }

    [Fact]
    public async Task A_deterministic_drop_is_unsupported_with_a_plain_message_and_a_transient_one_is_a_failed_write()
    {
        PromoShadowTimelineException deterministic = await DropFailureAsync(TimelineDropReason.PartMissing, filmProbed: true);
        Assert.True(deterministic.IsUnplaceable);
        Assert.Contains("could not be rendered", deterministic.UserMessage);
        Assert.Contains("This step was not charged", deterministic.UserMessage);
        Assert.DoesNotContain("Nothing was charged", deterministic.UserMessage);

        Assert.False((await DropFailureAsync(TimelineDropReason.VoiceLineUnregistered, filmProbed: true)).IsUnplaceable);
        Assert.False((await DropFailureAsync(TimelineDropReason.PartMissing, filmProbed: false)).IsUnplaceable);
    }
}
