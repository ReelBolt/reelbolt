#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Data.OutputSchemas;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Data;
using ReelBolt.WorkflowEngine.Execution.RunTimeline;
using ReelBolt.WorkflowEngine.Services;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Services.Video.Timeline;
using ReelBolt.WorkflowEngine.Services.Video.Timeline.Anchors;
using ReelBolt.WorkflowEngine.Services.Video.Timeline.Translators;
using Xunit;
using Task = System.Threading.Tasks.Task;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>The shadow writer against the REAL run timeline service: one batch per compile holds every family.</summary>
public class ShadowWriterStoredTests
{
    private static readonly Guid VoiceFile = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000005");
    private static readonly Guid GraphicFile = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000004");

    private sealed class FixedAnchorsPart(ITimelineAnchors anchors) : ITimelineAnchorsPart
    {
        public Task<ITimelineAnchors?> TryResolveAsync(Guid executionId, Guid projectId, CancellationToken ct) =>
            Task.FromResult<ITimelineAnchors?>(anchors);
    }

    private sealed class Env
    {
        public ServiceProvider Sp { get; init; } = null!;
        public RunTimelineService Svc { get; init; } = null!;
        public Guid Project { get; init; }
        public Guid Exec { get; init; }
        public FootageAnchors Anchors { get; init; } = null!;
    }

    private static async Task<Env> SetupAsync()
    {
        ServiceCollection sc = new();
        string name = Guid.NewGuid().ToString();
        sc.AddDbContext<WorkflowEngineDbContext>(o => o.UseInMemoryDatabase(name));
        ServiceProvider sp = sc.BuildServiceProvider();
        ExecutionLeaseService lease = new(sp.GetRequiredService<IServiceScopeFactory>(), new ConfigurationBuilder().Build(), NullLogger<ExecutionLeaseService>.Instance);
        Guid project = Guid.NewGuid();
        Guid exec = Guid.NewGuid();
        using (IServiceScope s = sp.CreateScope())
        {
            WorkflowEngineDbContext db = s.ServiceProvider.GetRequiredService<WorkflowEngineDbContext>();
            db.Projects.Add(new Project { Id = project });
            db.WorkflowExecutions.Add(new WorkflowExecution { Id = exec, ProjectId = project, LeaseOwner = lease.InstanceId });
            foreach (Guid file in new[] { ShadowTimelineTests.SourceFile, ShadowTimelineTests.MusicFile, Guid.Parse("aaaaaaaa-0000-0000-0000-000000000003"), VoiceFile, GraphicFile })
                db.ProjectFiles.Add(new ProjectFile { Id = file, ProjectId = project });
            await db.SaveChangesAsync();
        }

        // The hook's own anchors: the artifact plus the caption and voice spans it placed (as the render plan builds them).
        FootageAnchors anchors = ShadowTimelineTests.EditMyVideoAnchors();
        anchors.AddSpan(CaptionsTranslator.CueAnchorId(new ResolvedCaptionCue("vo0", 0, "hello", 1, 3)), new AnchorSpan(AnchorDomain.Program, 1, 3));
        anchors.AddSpan(AudioTranslator.VoiceId("L1"), new AnchorSpan(AnchorDomain.Program, 4, 6));
        anchors.AddAsset(AudioTranslator.VoiceId("L1"), new AnchorAsset(new AssetRef(AssetRefKind.ProjectFile, VoiceFile), 2));

        RunTimelineService svc = new(
            sp.GetRequiredService<IServiceScopeFactory>(), new TimelineFold(new TimelinePrimitives(), new NoTimelineAnchors()), lease,
            new TimelineAnchorsResolver([new FixedAnchorsPart(anchors)]));
        return new Env { Sp = sp, Svc = svc, Project = project, Exec = exec, Anchors = anchors };
    }

    private static ShadowTimelineInputs EveryFamily(FootageAnchors anchors)
    {
        RunTimelineStepConfig config = new(1, new ExtractInputRef(ExtractInputSource.Previous), 0)
        {
            EventMoves = [new EventMoveRequest("e1")],
            FlashCues = [new FlashCueRequest("e2")],
            SpeedRamps = [new SpeedRampRequest("e1")]
        };
        VideoEditDecisionOutput decision = new()
        {
            Keep = [new VideoEditKeepSpan { FromId = "s1", ToId = "s2", Transition = "Crossfade" }, new VideoEditKeepSpan { FromId = "s4", ToId = "s4" }]
        };
        return new ShadowTimelineInputs(
            decision, config, new ColorGradePlanOutput { Look = "Warm", Strength = "Subtle" },
            new ResolvedMusic("m1", ShadowTimelineTests.MusicFile, "bed", "/tmp/b", 40, 30, 30, false, 1, 1, 0, 0, 0, []),
            [new ResolvedSfxCue("x1", "e2", Guid.Parse("aaaaaaaa-0000-0000-0000-000000000003"), "w", "/tmp/w", 1, 0.5, 1, 0.1, "OnBeat")],
            [new ResolvedCaptionCue("vo0", 0, "hello", 1, 3)],
            [new ResolvedOverlay("p1", "Title", "", "", 1000, "Normal", 2, 4, new VideoAnalysisRect(0, 0, 1, 1), "#fff", "/tmp/g.png")],
            [new ResolvedScreenInsert("r1", "/tmp/i.png", 12, 16, [], 30, 1)],
            anchors,
            [new ResolvedVoiceoverLine("L1", VoiceFile, "v.wav", "/tmp/v", 4, 2)]);
    }

    private static ShadowTimelineWriter Writer(Env e) =>
        new(e.Svc, NullLogger.Instance, new TimelineFold(new TimelinePrimitives(), e.Anchors), e.Anchors);

    private static ShadowTimelineTarget Target(Env e, Guid stepId, Guid stepResult) => new(e.Exec, e.Project, stepId, stepResult);

    [Fact]
    public async Task One_compile_stores_every_family_in_the_head_including_captions_and_voice()
    {
        Env e = await SetupAsync();

        ShadowTimelineOutcome? outcome = await Writer(e).WriteAsync(Target(e, Guid.NewGuid(), Guid.NewGuid()), EveryFamily(e.Anchors), CancellationToken.None);

        outcome.Should().NotBeNull();
        outcome!.Refusals.Should().BeEmpty();
        outcome.Dropped.Should().BeEmpty();
        EditTimeline head = RunTimelineService.ReadDoc((await e.Svc.GetHeadAsync(e.Exec, default))!.DocumentJson);
        head.Tracks.Select(t => t.Name).Should().Contain(["V1", "A1", "Music", "Sfx", "Voice", "Flash", "Captions", "Graphics", "Inserts"]);
        head.Tracks.Select(t => t.Name).Should().NotContain("Grade");
        head.Settings.Program!.Grade.Should().Be(new ProgramGrade("warm", "subtle", "neutral", "neutral"), "SetLook writes the program grade words, not a Grade track");
        head.Settings.Rate.Num.Should().Be(30);
        (await e.Svc.ListBatchesAsync(e.Exec, false, default)).Should().ContainSingle();
        outcome.Applied.Should().Be(TimelineItemKeys.KeysFor(ShadowTimelineFamilies.All.SelectMany(f => f.Translate(new TranslatorAuthor(Guid.Empty), EveryFamily(e.Anchors)).Actions).ToList()).Count);
    }

    [Fact]
    public async Task A_retry_of_the_step_replaces_the_shadow_instead_of_stacking()
    {
        Env e = await SetupAsync();
        Guid step = Guid.NewGuid();
        ShadowTimelineWriter writer = Writer(e);

        await writer.WriteAsync(Target(e, step, Guid.NewGuid()), EveryFamily(e.Anchors), CancellationToken.None);
        await writer.WriteAsync(Target(e, step, Guid.NewGuid()), EveryFamily(e.Anchors), CancellationToken.None);

        (await e.Svc.ListBatchesAsync(e.Exec, false, default)).Should().ContainSingle();
        EditTimeline head = RunTimelineService.ReadDoc((await e.Svc.GetHeadAsync(e.Exec, default))!.DocumentJson);
        // Two kept spans, and the ramp (folded last) cuts the clip under its event into before / window / after: 4 items, not 8 from a stack.
        head.Tracks.Single(t => t.Name == "V1").Items.Should().HaveCount(4);
    }

    [Fact]
    public async Task A_none_look_along_a_real_cut_decision_commits_a_non_empty_timeline_with_no_drops()
    {
        Env e = await SetupAsync();
        RunTimelineStepConfig config = new(1, new ExtractInputRef(ExtractInputSource.Previous), 0);
        VideoEditDecisionOutput decision = new()
        {
            Keep = [new VideoEditKeepSpan { FromId = "s1", ToId = "s2", Transition = "Crossfade" }]
        };
        ShadowTimelineInputs inputs = new(
            decision, config, new ColorGradePlanOutput { Look = "None", Strength = "Subtle" },
            null, null, null, null, null, e.Anchors);

        ShadowTimelineOutcome? outcome = await Writer(e).WriteAsync(Target(e, Guid.NewGuid(), Guid.NewGuid()), inputs, CancellationToken.None);

        outcome.Should().NotBeNull();
        outcome!.Dropped.Should().BeEmpty("a None look is the compile's whole-grade decline, not a cut-away");
        outcome.Applied.Should().BeGreaterThan(0);
        EditTimeline head = RunTimelineService.ReadDoc((await e.Svc.GetHeadAsync(e.Exec, default))!.DocumentJson);
        MediaClip[] clips = [.. head.Tracks.Single(t => t.Name == "V1").Items.Cast<MediaClip>()];
        clips.Should().NotBeEmpty("the kept span s1-s2 is laid");
        clips.Should().OnlyContain(c => c.RecordIn == 0 && c.RecordOut == 600);
        head.Settings.Program.Should().BeNull("the None look writes no grade");
        (await e.Svc.ListBatchesAsync(e.Exec, false, default)).Should().ContainSingle();
    }

    [Fact]
    public void The_voice_translator_emits_a_voice_line_action_by_its_anchor_id()
    {
        TranslationResult r = AudioTranslator.Translate(new TranslatorAuthor(Guid.Empty), null, null, [new ResolvedVoiceoverLine("L1", VoiceFile, "v.wav", "/tmp/v", 4, 2)]);
        r.Actions.Should().ContainSingle().Which.Should().Match<TimelineAction>(a => a.Kind == TimelineActionKind.PlaceVoiceLine && a.Ids[0] == "voice:L1");
    }

    [Fact]
    public void Amend_batches_are_salted_so_equal_actions_get_distinct_item_ids_matching_the_tool_keys()
    {
        FootageAnchors anchors = ShadowTimelineTests.EditMyVideoAnchors();
        TimelineAction keep = new(TimelineActionKind.KeepSpans, TimelineLane.Cut, ["s1", "s2"], new Dictionary<string, string>(), "", "t", "a", ShadowTimelineTests.Author.Step);
        Guid exec = Guid.NewGuid();
        TimelineBatch Amend(long rev) => new(Guid.NewGuid(), exec, Guid.NewGuid(), null, null, null, null, null, TimelineBatchMode.Amend, rev - 1, rev, 1, rev, [keep]);
        TimelineBatch a = Amend(1);
        TimelineBatch b = Amend(2);

        EditTimeline seed = ShadowTimelineWriter.SeedTimeline(new ShadowTimelineTarget(exec, Guid.NewGuid(), Guid.Empty, Guid.Empty), anchors.Settings);
        TimelineFoldResult r = new TimelineFold(new TimelinePrimitives(), anchors).Fold(seed, [a, b]);

        string keyA = TimelineItemKeys.KeysFor([keep], TimelineItemKeys.SaltFor(a))[0];
        string keyB = TimelineItemKeys.KeysFor([keep], TimelineItemKeys.SaltFor(b))[0];
        keyA.Should().NotBe(keyB);
        r.Applied.Should().Equal(keyA, keyB);
        r.Document.Tracks.Single(t => t.Name == "V1").Items.Select(i => TimelineFold.KeyOf(i.Id)).Should().Equal(keyA, keyB);
    }
}
