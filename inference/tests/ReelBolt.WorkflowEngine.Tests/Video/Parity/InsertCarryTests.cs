#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Services.Video.Timeline;
using ReelBolt.WorkflowEngine.Services.Video.Timeline.Anchors;
using ReelBolt.WorkflowEngine.Services.Video.Timeline.Translators;
using ReelBolt.WorkflowEngine.Services.Video.TimelineRender;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Video.Parity;

/// <summary>
/// A timeline-edition compile keeps the screen inserts it composited in its own output, so a fold from the stored analysis artifact plus that
/// output gives the same document as the compile's in-memory fold. An insert the timeline cannot lay exactly is refused by name, and every insert
/// setting carried (or not) is recorded in the parity inventory.
/// </summary>
public class InsertCarryTests
{
    private static readonly TranslatorAuthor Author = new(Guid.Parse("11111111-1111-1111-1111-111111111111"));
    private static readonly Guid SourceFile = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001");
    private static readonly Guid ContentFile = Guid.Parse("bbbbbbbb-0000-4000-8000-000000000001");

    private static AnchorInsert Insert(int i, double start = 1, double end = 3, string? fill = null) =>
        new($"r{i}", start, end, fill is null ? Guid.Parse($"bbbbbbbb-0000-4000-8000-00000000000{i % 10}") : Guid.Empty,
            [new AnchorInsertCorner(0, 100, 100, 500, 100, 100, 400, 500, 400), new AnchorInsertCorner(30, 120, 100, 520, 100, 120, 400, 520, 400)],
            Fill: fill);

    private static FootageAnchors ArtifactOnly()
    {
        VideoAnalysisMedia media = new(60, 30, 1, 1920, 1080, "h264", "aac");
        VideoAnalysisArtifact artifact = new(
            2, media, [new("s1", 0, 10), new("s2", 10, 20)], [], [], [], [],
            new VideoAnalysisProvenance(VideoTranscriptionMode.Off, false, false),
            Sources: [new VideoAnalysisSourceInfo(0, "k", media, ProjectFileId: SourceFile)]);
        return new FootageAnchors(artifact);
    }

    private static FootageAnchors WithInserts(IEnumerable<AnchorInsert> inserts)
    {
        FootageAnchors anchors = ArtifactOnly();
        foreach (AnchorInsert insert in inserts) anchors.AddInsert(insert);
        return anchors;
    }

    private static TimelineFoldResult Fold(FootageAnchors anchors, IReadOnlyList<AnchorInsert> inserts)
    {
        ShadowTimelineTarget target = new(Guid.Parse("22222222-0000-4000-8000-000000000001"), Guid.Parse("22222222-0000-4000-8000-000000000002"), Author.Step, Guid.Parse("22222222-0000-4000-8000-000000000003"));
        List<TimelineAction> actions = [new(TimelineActionKind.KeepSpans, TimelineLane.Cut, ["s1", "s2"], new Dictionary<string, string>(), "", "test", "agent", Author.Step)];
        actions.AddRange(InsertTranslator.Translate(Author, [.. inserts.Select(i => new ResolvedScreenInsert(i.Id, "", i.StartSec, i.EndSec, [], 30, 1))]).Actions);
        TimelineBatch batch = new(Guid.Parse("22222222-0000-4000-8000-000000000004"), target.ExecutionId, target.StepResultId, null, null, null, null, null,
            TimelineBatchMode.Replace, 0, 1, 1, 0, actions);
        return new TimelineFold(new TimelinePrimitives(), anchors).Fold(ShadowTimelineWriter.SeedTimeline(target, anchors.Settings), [batch]);
    }

    private static string Json(TimelineFoldResult r) => JsonSerializer.Serialize(r.Document, EditTimelineJson.Options);

    private static string CompileOutput(IEnumerable<AnchorInsert> inserts)
    {
        List<AnchorInsert> list = [.. inserts];
        JsonObject output = new() { ["inserts"] = new JsonObject { ["enabled"] = true, ["applied"] = true, ["appliedInsertCount"] = list.Count } };
        RunTimelineInserts.Write(output, list);
        return output.ToJsonString();
    }

    [Fact]
    public void A_fold_from_the_stored_artifact_and_the_compile_output_matches_the_compiles_own_fold()
    {
        AnchorInsert[] inserts = [Insert(0), Insert(1, start: 5, end: 8) with { MatteColor = "#00FF00", MatteSimilarity = 0.3, ReflectionStrength = 1 }];
        FootageAnchors stored = ArtifactOnly();
        FootageAnchorsPart.ApplyKept(stored, null, inserts: RunTimelineInserts.Read(CompileOutput(inserts)));

        string expected = Json(Fold(WithInserts(inserts), inserts));
        Json(Fold(stored, inserts)).Should().Be(expected);
        expected.Should().Contain("\"insertClip\"").And.Contain("#00FF00");

        TimelineFoldResult without = Fold(ArtifactOnly(), inserts);
        without.Dropped.Should().HaveCount(2, "without the kept output every insert drops, which the render refuses by name");
        Json(without).Should().NotContain("\"insertClip\"");
    }

    [Fact]
    public void The_kept_output_round_trips_every_member()
    {
        QuadPoint[] grid = [new(0, 0), new(0.5, 0), new(0, 0.5), new(0.5, 0.5)];
        QuadPoint[] moved = [new(0.02, 0), new(0.52, 0), new(0.02, 0.5), new(0.52, 0.5)];
        AnchorInsert[] inserts =
        [
            Insert(0) with
            {
                MatteColor = "#123456", MatteSimilarity = 0.25, MatteBlend = 0.1, MatteDominance = 200,
                ReflectionStrength = 1, ReflectionBlur = 0.2, AudioPlaySec = 2, AudioGainDb = -12, AudioFadeOutSec = 0.02,
                Mesh = new AnchorInsertMesh(2, 2, grid, [new AnchorInsertMeshFrame(0, grid), new AnchorInsertMeshFrame(30, moved)]),
                ContentFit = new AnchorInsertFit("contain", 640, 360, 0.02),
                ContentDips = "Freeze"
            },
        ];
        RunTimelineInserts.Read(CompileOutput(inserts)).Should().BeEquivalentTo(inserts, o => o.WithStrictOrdering());
    }

    [Fact]
    public void An_output_with_inserts_but_no_kept_record_is_missing_it()
    {
        RunTimelineInserts.IsMissing("""{"inserts":{"enabled":true,"applied":true,"appliedInsertCount":2}}""").Should().BeTrue();
        RunTimelineInserts.IsMissing(CompileOutput([Insert(0)])).Should().BeFalse();
        RunTimelineInserts.IsMissing("""{"inserts":{"enabled":true,"applied":false,"appliedInsertCount":0}}""").Should().BeFalse("nothing was composited, nothing to keep");
        RunTimelineInserts.IsMissing("""{"cuts":3}""").Should().BeFalse();
        RunTimelineInserts.IsMissing(null).Should().BeFalse();
        RunTimelineInserts.Read("""{"insertPlacements":[]}""").Should().BeEmpty();
        RunTimelineInserts.MissingMessage.Should().Contain("screen inserts");
    }

    [Fact]
    public void A_plate_guard_folds_to_a_solid_fill_insert_with_no_file_and_no_sound()
    {
        AnchorInsert guard = Insert(0, fill: "#101010") with { MatteColor = "#00FF00", MatteSimilarity = 0.3, ReflectionStrength = 1, AudioPlaySec = 2 };
        TimelineFoldResult r = Fold(WithInserts([guard]), [guard]);

        r.Dropped.Should().BeEmpty();
        InsertClip clip = r.Document.Tracks.SelectMany(t => t.Items).OfType<InsertClip>().Single();
        clip.AssetRef.Should().BeNull();
        clip.ContentFill.Should().Be("#101010");
        clip.Matte!.Color.Should().Be("#00FF00");
        InsertLayerBuilder.IsRenderable(clip).Should().BeTrue();
        r.Document.Tracks.Should().NotContain(t => t.Name == TimelineFold.InsertSoundTrack && t.Items.Count > 0, "a solid colour has no sound");
    }

    [Fact]
    public void A_kept_fill_is_read_back_only_without_a_content_file()
    {
        string fill = CompileOutput([Insert(0, fill: "#101010")]);
        RunTimelineInserts.Read(fill)!.Single().Fill.Should().Be("#101010");

        string both = CompileOutput([Insert(0, fill: "#101010") with { ContentFileId = ContentFile }]);
        RunTimelineInserts.Read(both).Should().BeEmpty("a fill and a file are never both");
        RunTimelineInserts.Read(CompileOutput([Insert(0, fill: "0x101010")])).Should().BeEmpty("the document's spelling is #RRGGBB");
    }

    [Fact]
    public void An_insert_whose_content_was_an_earlier_steps_output_folds_end_to_end()
    {
        AnchorInsert insert = Insert(0);
        FootageAnchors anchors = WithInserts([insert]);
        TimelineFoldResult r = Fold(anchors, [insert]);
        r.Dropped.Should().BeEmpty();
        InsertClip clip = r.Document.Tracks.SelectMany(t => t.Items).OfType<InsertClip>().Single();
        clip.AssetRef.Should().Be(new AssetRef(AssetRefKind.ProjectFile, insert.ContentFileId));
        ValidationResult check = EditTimelineValidator.Validate(r.Document, new EditTimelineValidationContext(
            r.Document.ProjectId,
            ShadowTimelineWriter.AssetDurations(r.Document, anchors),
            ShadowTimelineWriter.Owners(anchors, AssetRefKind.ProjectFile, r.Document.ProjectId),
            ShadowTimelineWriter.Owners(anchors, AssetRefKind.StepResult, r.Document.ProjectId)));
        check.Violations.Should().BeEmpty();
    }

    [Fact]
    public void The_fold_lays_the_quad_the_matte_and_the_reflections_on_the_insert_clip()
    {
        AnchorInsert insert = Insert(0) with { MatteColor = "#00FF00", MatteSimilarity = 0.4, MatteBlend = 0.2, MatteDominance = 202, ReflectionStrength = 1 };
        InsertClip clip = Fold(WithInserts([insert]), [insert]).Document.Tracks.SelectMany(t => t.Items).OfType<InsertClip>().Single();
        (clip.RecordIn, clip.RecordOut).Should().Be((30L, 90L));
        clip.AssetRef.Should().Be(new AssetRef(AssetRefKind.ProjectFile, insert.ContentFileId));
        clip.Quad!.Keys.Should().HaveCount(2);
        clip.Quad.Keys![0].Frame.Should().Be(30);
        clip.Quad.Keys![0].Value.TopLeft.Should().Be(new QuadPoint(100, 100));
        clip.Quad.Keys![0].Value.BottomLeft.Should().Be(new QuadPoint(100, 400), "the compile's third corner is bottom-left");
        clip.Matte.Should().Be(new ChromaKeyer("#00FF00", 0.4, 0.2, 0, 202));
        clip.Reflections.Should().Be(new InsertReflections(1, 0));
    }

    [Fact]
    public void The_folds_static_mesh_surface_is_the_kept_grid()
    {
        QuadPoint[] grid = [new(0.1, 0.1), new(0.5, 0.1), new(0.1, 0.5), new(0.5, 0.5)];
        AnchorInsert insert = Insert(0) with { Mesh = new AnchorInsertMesh(2, 2, grid) };
        InsertClip clip = Fold(WithInserts([insert]), [insert]).Document.Tracks.SelectMany(t => t.Items).OfType<InsertClip>().Single();
        clip.Surface.Should().Be(new InsertSurface("mesh", 2, 2, grid));
    }

    [Fact]
    public void The_sound_the_insert_content_carries_is_an_audio_clip_of_the_same_file()
    {
        AnchorInsert insert = Insert(0) with { AudioPlaySec = 1.5, AudioGainDb = -9, AudioFadeOutSec = 0.02 };
        TimelineFoldResult r = Fold(WithInserts([insert]), [insert]);
        MediaClip sound = r.Document.Tracks.Single(t => t.Name == TimelineFold.InsertSoundTrack).Items.OfType<MediaClip>().Single();
        (sound.RecordIn, sound.RecordOut).Should().Be((30L, 75L));
        sound.AssetRef.Should().Be(new AssetRef(AssetRefKind.ProjectFile, insert.ContentFileId));
        sound.GainDb!.Value.Should().Be(-9);
        sound.FadeOutFrames.Should().Be(1);

        AnchorInsert silent = Insert(0);
        Fold(WithInserts([silent]), [silent]).Document.Tracks.Should().NotContain(t => t.Name == TimelineFold.InsertSoundTrack);
    }

    [Fact]
    public void The_kept_record_is_built_from_the_compiles_resolved_insert()
    {
        ResolvedScreenInsert resolved = new(
            "r0", "", 1, 3,
            [new InsertQuadFrame(0, 100, 100, 500, 100, 100, 400, 500, 400), new InsertQuadFrame(30, 120, 100, 520, 100, 120, 400, 520, 400)],
            30, 1,
            new InsertMeshPlan(1, 1, [new InsertMeshFrame(0, [[(100, 100), (500, 100)], [(100, 400), (500, 400)]])]),
            new VideoInsertChromaKey(0, 255, 0, 0.3, 0.1, 0.9, 200),
            TransferReflections: true,
            ContentAudioDurationSec: 2.5,
            ContentAudioLocalPath: "/tmp/does-not-matter.mp4");
        JsonObject node = new()
        {
            ["appliedInsertCount"] = 1,
            ["appliedInserts"] = new JsonArray(new JsonObject { ["regionId"] = "r0", ["contentProjectFileId"] = ContentFile.ToString() })
        };
        RunTimelineStepConfig config = new(1, new ExtractInputRef(ExtractInputSource.Previous), 0) { EnableInserts = true, MixInsertAudio = true, InsertAudioGainDb = -6 };

        AnchorInsert kept = RunTimelinePlanner.BuildKeptInserts(config, [resolved], node, 1920, 1080).Single();

        kept.Id.Should().Be("r0");
        (kept.StartSec, kept.EndSec).Should().Be((1.0, 3.0));
        kept.ContentFileId.Should().Be(ContentFile);
        kept.Keys.Should().HaveCount(2);
        kept.MatteColor.Should().Be("#00FF00");
        kept.MatteDominance.Should().Be(200);
        kept.ReflectionStrength.Should().Be(1);
        kept.Mesh!.Columns.Should().Be(2);
        kept.Mesh.Rows.Should().Be(2);
        kept.Mesh.Points![3].Should().Be(new QuadPoint(500 / 1920.0, 400 / 1080.0));
        kept.AudioPlaySec.Should().Be(2);
        kept.AudioGainDb.Should().Be(-6);
    }

    [Fact]
    public void Nothing_is_kept_when_the_compile_does_not_run_a_timeline_edition()
    {
        ResolvedScreenInsert resolved = new("r0", "", 1, 3, [new InsertQuadFrame(0, 100, 100, 500, 100, 100, 400, 500, 400)], 30, 1);
        RunTimelineStepConfig standard = new(1, new ExtractInputRef(ExtractInputSource.Previous), 0) { EnableInserts = true };
        RunTimelineStepConfig edition = standard with { ShadowTimeline = true, ShadowOnly = true };

        RunTimelinePlanner.KeptInserts(standard, [resolved], null, 1920, 1080).Should().BeNull("the switch being off writes nothing new");
        RunTimelinePlanner.KeptInserts(edition, [resolved], null, 1920, 1080).Should().NotBeNull();
    }


    [Fact]
    public void The_kept_record_carries_the_dip_treatment_and_the_fold_lays_it()
    {
        ResolvedScreenInsert resolved = new(
            "r0", "", 1, 3, [new InsertQuadFrame(0, 100, 100, 500, 100, 100, 400, 500, 400)], 30, 1,
            ContentIsVideo: true, RemovedContentDips: [(0.5, 1.0)]);
        JsonObject node = new()
        {
            ["appliedInsertCount"] = 1,
            ["appliedInserts"] = new JsonArray(new JsonObject { ["regionId"] = "r0", ["contentProjectFileId"] = ContentFile.ToString() })
        };
        RunTimelineStepConfig config = new(1, new ExtractInputRef(ExtractInputSource.Previous), 0) { EnableInserts = true, InsertContentDips = InsertContentDipMode.Cut };

        AnchorInsert kept = RunTimelinePlanner.BuildKeptInserts(config, [resolved], node, 1920, 1080).Single();
        kept.ContentDips.Should().Be("Cut");

        InsertClip clip = Fold(WithInserts([kept]), [kept]).Document.Tracks.SelectMany(t => t.Items).OfType<InsertClip>().Single();
        clip.ContentDips.Should().Be("Cut");
    }

    [Fact]
    public void A_still_image_content_keeps_no_dip_treatment()
    {
        ResolvedScreenInsert resolved = new(
            "r0", "", 1, 3, [new InsertQuadFrame(0, 100, 100, 500, 100, 100, 400, 500, 400)], 30, 1,
            ContentIsVideo: false);
        JsonObject node = new()
        {
            ["appliedInsertCount"] = 1,
            ["appliedInserts"] = new JsonArray(new JsonObject { ["regionId"] = "r0", ["contentProjectFileId"] = ContentFile.ToString() })
        };
        RunTimelineStepConfig config = new(1, new ExtractInputRef(ExtractInputSource.Previous), 0) { EnableInserts = true };

        RunTimelinePlanner.BuildKeptInserts(config, [resolved], node, 1920, 1080).Single().ContentDips.Should().BeNull();
    }

    [Fact]
    public void A_plate_reads_its_own_content_not_the_parents_derived_copy()
    {
        Guid plateFile = Guid.Parse("cccccccc-0000-4000-8000-000000000001");
        AssetRef parentAsset = new(AssetRefKind.ProjectFile, ContentFile, null);
        AssetRef plateAsset = new(AssetRefKind.ProjectFile, plateFile, null);
        Keyframed<QuadCorners> quad = new(new QuadCorners(new QuadPoint(0.1, 0.1), new QuadPoint(0.9, 0.1), new QuadPoint(0.9, 0.9), new QuadPoint(0.1, 0.9)));
        InsertClip parent = new(Guid.Parse("dddddddd-0000-4000-8000-000000000001"), "parent", 0, 100, parentAsset, quad,
            Plates: [new InsertPlate(plateAsset, quad)], ContentDips: "Freeze");
        InsertClip plate = InsertLayerBuilder.PlateInserts(parent).Single();
        plate.Id.Should().Be(parent.Id, "the synthetic plate shares its parent's layer id");
        plate.ContentDips.Should().Be("Freeze", "a plate carries the insert's treatment");
        MediaProbeResult probe = new(2, 30, 1, 1920, 1080, "h264", null, null);
        LocalAsset parentOriginal = new("parent.mp4", "parent", probe);
        LocalAsset plateOriginal = new("plate.mp4", "plate", probe);
        LocalAsset derived = new("derived.mp4", "derived", probe);
        Dictionary<AssetRef, LocalAsset> assets = new() { [parentAsset] = parentOriginal, [plateAsset] = plateOriginal };
        Dictionary<InsertContentDipStage.ContentDipsRef, LocalAsset> overrides = new()
        {
            [new InsertContentDipStage.ContentDipsRef(parentAsset, "Freeze")] = derived
        };

        RegionFilterGraphBuilder.InsertAsset(parent, assets, overrides).Should().Be(derived);
        RegionFilterGraphBuilder.InsertAsset(plate, assets, overrides).Should().Be(plateOriginal, "a plate's content is its own file");
    }

    [Fact]
    public void The_folds_moving_mesh_surface_is_every_kept_frame()
    {
        QuadPoint[] first = [new(0.1, 0.1), new(0.5, 0.1), new(0.1, 0.5), new(0.5, 0.5)];
        QuadPoint[] second = [new(0.12, 0.1), new(0.52, 0.1), new(0.12, 0.5), new(0.52, 0.5)];
        AnchorInsertMesh mesh = new(2, 2, first, [new AnchorInsertMeshFrame(0, first), new AnchorInsertMeshFrame(30, second)]);
        InsertClip clip = Fold(WithInserts([Insert(0) with { Mesh = mesh }]), [Insert(0) with { Mesh = mesh }])
            .Document.Tracks.SelectMany(t => t.Items).OfType<InsertClip>().Single();
        clip.Surface!.Frames.Should().HaveCount(2);
        clip.Surface.Frames![0].Points.Should().Equal(first);
        clip.Surface.Frames![1].Frame.Should().Be(30);
        clip.Surface.Frames![1].Points.Should().Equal(second);
    }

    [Fact]
    public void The_kept_record_keeps_a_moving_mesh_frame_by_frame()
    {
        ResolvedScreenInsert moving = new(
            "r0", "", 1, 3, [new InsertQuadFrame(0, 100, 100, 500, 100, 100, 400, 500, 400)], 30, 1,
            new InsertMeshPlan(1, 1,
            [
                new InsertMeshFrame(0, [[(100, 100), (500, 100)], [(100, 400), (500, 400)]]),
                new InsertMeshFrame(30, [[(110, 100), (510, 100)], [(110, 400), (510, 400)]])
            ]));
        JsonObject node = new()
        {
            ["appliedInsertCount"] = 1,
            ["appliedInserts"] = new JsonArray(new JsonObject { ["regionId"] = "r0", ["contentProjectFileId"] = ContentFile.ToString() })
        };
        RunTimelineStepConfig config = new(1, new ExtractInputRef(ExtractInputSource.Previous), 0) { EnableInserts = true };

        AnchorInsert kept = RunTimelinePlanner.BuildKeptInserts(config, [moving], node, 1920, 1080).Single();
        kept.Mesh!.Frames.Should().HaveCount(2);
        kept.Mesh.Frames![0].Frame.Should().Be(0);
        kept.Mesh.Frames![1].Points[0].Should().Be(new QuadPoint(110 / 1920.0, 100 / 1080.0));
    }

    [Fact]
    public void The_kept_record_carries_the_resolved_content_fit()
    {
        ResolvedScreenInsert resolved = new(
            "r0", "", 1, 3, [new InsertQuadFrame(0, 100, 100, 500, 100, 100, 400, 500, 400)], 30, 1,
            ContentFit: new InsertContentFitFilter.InsertContentFitPlan(InsertContentFit.Contain, 640, 360),
            ContentOverscan: 0.02);
        JsonObject node = new()
        {
            ["appliedInsertCount"] = 1,
            ["appliedInserts"] = new JsonArray(new JsonObject { ["regionId"] = "r0", ["contentProjectFileId"] = ContentFile.ToString() })
        };
        RunTimelineStepConfig config = new(1, new ExtractInputRef(ExtractInputSource.Previous), 0) { EnableInserts = true };

        AnchorInsert kept = RunTimelinePlanner.BuildKeptInserts(config, [resolved], node, 1920, 1080).Single();
        kept.ContentFit.Should().Be(new AnchorInsertFit("contain", 640, 360, 0.02));

        InsertClip clip = Fold(WithInserts([kept]), [kept]).Document.Tracks.SelectMany(t => t.Items).OfType<InsertClip>().Single();
        clip.ContentFit.Should().Be(new InsertContentFitShape(640, 360, "contain", 0.02));
    }

    [Fact]
    public void A_carried_mesh_whose_frame_is_degenerate_is_refused_by_name()
    {
        QuadPoint[] good = [new(0.1, 0.1), new(0.5, 0.1), new(0.1, 0.5), new(0.5, 0.5)];
        QuadPoint[] collapsed = [new(0.2, 0.2), new(0.2, 0.2), new(0.2, 0.2), new(0.2, 0.2)];
        AnchorInsert insert = Insert(0) with
        {
            Mesh = new AnchorInsertMesh(2, 2, good, [new AnchorInsertMeshFrame(0, good), new AnchorInsertMeshFrame(30, collapsed)])
        };
        TimelineFoldResult r = Fold(WithInserts([insert]), [insert]);
        r.Dropped.Should().ContainSingle().Which.Reason.Should().Be(TimelineDropReason.PartMissing);
        r.Document.Tracks.SelectMany(t => t.Items).OfType<InsertClip>().Should().BeEmpty("a degenerate surface is never degraded to the flat quad");
    }

    [Fact]
    public void A_kept_insert_whose_carried_fit_is_out_of_bounds_is_not_laid()
    {
        AnchorInsert bad = Insert(0) with { ContentFit = new AnchorInsertFit("contain", 0, 0, 0) };
        RunTimelineInserts.Read(CompileOutput([bad])).Should().BeEmpty();

        AnchorInsert good = Insert(0) with { ContentFit = new AnchorInsertFit("stretch", 0, 0, 0.02) };
        RunTimelineInserts.Read(CompileOutput([good])).Should().ContainSingle();
    }

    [Theory]
    [InlineData("contain", 640, 360, 0.02)]
    [InlineData("cover", 320, 180, 0)]
    [InlineData("stretch", 0, 0, 0.02)]
    public void A_carried_content_fit_folds_and_passes_validation(string mode, int width, int height, double overscan)
    {
        AnchorInsert insert = Insert(0) with { ContentFit = new AnchorInsertFit(mode, width, height, overscan) };
        FootageAnchors anchors = WithInserts([insert]);
        TimelineFoldResult r = Fold(anchors, [insert]);
        r.Dropped.Should().BeEmpty();
        InsertClip clip = r.Document.Tracks.SelectMany(t => t.Items).OfType<InsertClip>().Single();
        clip.ContentFit.Should().Be(new InsertContentFitShape(width, height, mode, overscan));
        ValidationResult check = EditTimelineValidator.Validate(r.Document, new EditTimelineValidationContext(
            r.Document.ProjectId,
            ShadowTimelineWriter.AssetDurations(r.Document, anchors),
            ShadowTimelineWriter.Owners(anchors, AssetRefKind.ProjectFile, r.Document.ProjectId),
            ShadowTimelineWriter.Owners(anchors, AssetRefKind.StepResult, r.Document.ProjectId)));
        check.Violations.Should().BeEmpty();
    }

    [Fact]
    public void A_stretch_fit_with_matted_overscan_renders_the_overscan_pad_without_a_zero_size_box()
    {
        InsertClip insert = new(Guid.NewGuid(), "insert", 30, 90,
            new AssetRef(AssetRefKind.ProjectFile, ContentFile),
            new Keyframed<QuadCorners>(new QuadCorners(new QuadPoint(0.1, 0.1), new QuadPoint(0.9, 0.1), new QuadPoint(0.9, 0.9), new QuadPoint(0.1, 0.9))),
            true, null, null, null, null, ContentFit: new InsertContentFitShape(0, 0, "stretch", 0.02));
        ResolvedRenderTarget target = new(320, 180, new Rational(30, 1), 48000, true, "libx264", "veryfast", 20, 128, ".mp4", TimelineRenderPreset.Master);

        string chain = InsertLayerBuilder.Chain(insert, new RenderRegion(30, 90, []), target);

        chain.Should().Contain("pad=trunc(iw*", "the matted overscan pad is laid");
        chain.Should().NotContain("pad=0:0", "a stretch fit carries no target box");
        chain.Should().NotContain("crop=", "a stretch fit crops nothing");
    }

    [Fact]
    public void An_insert_without_a_project_file_is_not_kept_and_a_plate_guard_is_kept_with_its_fill()
    {
        ResolvedScreenInsert moving = new(
            "r0", "", 1, 3, [new InsertQuadFrame(0, 100, 100, 500, 100, 100, 400, 500, 400)], 30, 1,
            new InsertMeshPlan(1, 1,
            [
                new InsertMeshFrame(0, [[(100, 100), (500, 100)], [(100, 400), (500, 400)]]),
                new InsertMeshFrame(30, [[(110, 100), (510, 100)], [(110, 400), (510, 400)]])
            ]));
        JsonObject withContent = new()
        {
            ["appliedInsertCount"] = 1,
            ["appliedInserts"] = new JsonArray(new JsonObject { ["regionId"] = "r0", ["contentProjectFileId"] = ContentFile.ToString() })
        };
        RunTimelineStepConfig config = new(1, new ExtractInputRef(ExtractInputSource.Previous), 0) { EnableInserts = true };

        RunTimelinePlanner.BuildKeptInserts(config, [moving], withContent, 1920, 1080).Single().ContentFileId.Should().Be(ContentFile);

        JsonObject withoutContent = new() { ["appliedInsertCount"] = 1, ["appliedInserts"] = new JsonArray(new JsonObject { ["regionId"] = "r0" }) };
        RunTimelinePlanner.BuildKeptInserts(config, [moving with { Mesh = null }], withoutContent, 1920, 1080).Should().BeEmpty();

        ResolvedScreenInsert guard = new(
            "r0", string.Empty, 3, 4, [new InsertQuadFrame(0, 100, 100, 500, 100, 100, 400, 500, 400)], 30, 1,
            Matte: new VideoInsertChromaKey(0, 255, 0, 0.3, 0, 0.9), TransferReflections: true, GuardFillColor: InsertPlateGuardPlanner.FillColor);
        IReadOnlyList<AnchorInsert> kept = RunTimelinePlanner.BuildKeptInserts(config, [moving with { Mesh = null }, guard, guard with { OutputStartSec = 5, OutputEndSec = 6 }], withContent, 1920, 1080);
        kept.Select(k => k.Id).Should().Equal("r0", "r0.guard1", "r0.guard2");
        kept[1].Fill.Should().Be("#101010");
        kept[1].ContentFileId.Should().Be(Guid.Empty);
        kept[1].MatteColor.Should().Be("#00FF00");
        kept[1].AudioPlaySec.Should().Be(0);
        kept[1].ContentDips.Should().BeNull();
        InsertTranslator.Translate(Author, [moving with { Mesh = null }, guard, guard with { OutputStartSec = 5, OutputEndSec = 6 }]).Actions
            .Select(a => a.Ids.Single()).Should().Equal("r0", "r0.guard1", "r0.guard2");
    }

    [Fact]
    public void The_manifests_carried_insert_matches_the_compiles_kept_record()
    {
        InsertMeshPlan mesh = new(2, 2,
        [
            new InsertMeshFrame(0, Grid(0)),
            new InsertMeshFrame(60, Grid(10)),
        ]);
        ResolvedScreenInsert insert = new(
            "r0", "/tmp/content.mp4", 0.5, 1.5,
            [new InsertQuadFrame(0, 80, 40, 240, 40, 80, 140, 240, 140)], 30, 1,
            Mesh: mesh,
            Matte: new VideoInsertChromaKey(0, 255, 0, 0.3, 0.1, 0.9, PlateDominance: 210),
            AssetStorageKey: "content",
            TransferReflections: true);
        JsonObject insertsNode = new()
        {
            ["appliedInsertCount"] = 1,
            ["appliedInserts"] = new JsonArray(new JsonObject { ["regionId"] = "r0", ["contentFileId"] = ContentFile.ToString() })
        };
        RunTimelineStepConfig config = new(1, new ExtractInputRef(ExtractInputSource.Previous), 0) { EnableInserts = true };

        AnchorInsert kept = RunTimelinePlanner.BuildKeptInserts(config, [insert], insertsNode, 320, 180).Single();

        VideoAnalysisMedia media = new(2, 30, 1, 320, 180, "h264", "aac");
        VideoAnalysisArtifact artifact = new(
            2, media, [], [], [], [], [],
            new VideoAnalysisProvenance(VideoTranscriptionMode.Off, false, false));
        List<ResolvedSpan> spans = [];
        TimelineManifest manifest = TimelineManifestBuilder.Build(
            Guid.NewGuid(), Guid.NewGuid(), artifact, spans,
            OutputTimeline.Build(spans, []), "out.mp4", 320, 180, 30.0, inserts: [insert]);
        TimelineItem item = manifest.Tracks.Single(t => t.Type == "inserts").Items.Single();

        item.SurfaceMesh.Should().NotBeNull();
        item.SurfaceMesh!.Columns.Should().Be(kept.Mesh!.Columns);
        item.SurfaceMesh.Rows.Should().Be(kept.Mesh.Rows);
        item.SurfaceMesh.Points.Should().Equal(kept.Mesh.Points);
        item.SurfaceMesh.Frames.Should().NotBeNull();
        item.SurfaceMesh.Frames!.Select(f => f.Frame).Should().Equal(kept.Mesh.Frames!.Select(f => f.Frame));
        foreach ((InsertSurfaceFrame carried, AnchorInsertMeshFrame keptFrame) in item.SurfaceMesh.Frames!.Zip(kept.Mesh.Frames!))
            carried.Points.Should().Equal(keptFrame.Points);

        item.Matte.Should().NotBeNull();
        item.Matte!.Color.Should().Be(kept.MatteColor);
        item.Matte.Similarity.Should().Be(kept.MatteSimilarity);
        item.Matte.Blend.Should().Be(kept.MatteBlend);
        item.Matte.PlateDominance.Should().Be(kept.MatteDominance);

        item.Reflections.Should().NotBeNull();
        item.Reflections!.Strength.Should().Be(kept.ReflectionStrength);
        item.Reflections.Blur.Should().Be(kept.ReflectionBlur);
    }

    private static (double X, double Y)[][] Grid(int dx) =>
    [
        [(60 + dx, 30), (160 + dx, 22), (260 + dx, 30)],
        [(60 + dx, 90), (160 + dx, 90), (260 + dx, 90)],
        [(60 + dx, 150), (160 + dx, 158), (260 + dx, 150)],
    ];

}
