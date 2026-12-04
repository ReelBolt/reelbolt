#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Data.OutputSchemas;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Services.Video.Timeline;
using ReelBolt.WorkflowEngine.Services.Video.Timeline.Anchors;
using ReelBolt.WorkflowEngine.Services.Video.Timeline.Translators;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Video.Parity;

/// <summary>
/// A timeline-edition compile keeps its graphics' windows and looks in its own output, so a fold from the stored analysis artifact
/// plus that output (a resume, a change, a replay) gives the same document as the compile's in-memory fold. An output with graphics
/// but without them (written before they existed) is detected and its film refused by name.
/// </summary>
public class GraphicsRefoldFromOutputTests
{
    private static readonly TranslatorAuthor Author = new(Guid.Parse("11111111-1111-1111-1111-111111111111"));
    private static readonly Guid SourceFile = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001");

    private static readonly VideoCompileStepConfig Config = new VideoCompileStepConfig(1, new ExtractInputRef(ExtractInputSource.Previous), 1) with
    {
        EnableGraphics = true,
        ShadowOnly = true,
        OverlayFontColor = "yellow",
        OverlayBoxColor = "black@0.6",
        OverlayBoxWidthPct = 70,
        OverlayFadeMs = 450,
    };

    private static readonly IReadOnlyList<ResolvedOverlay> Overlays =
    [
        new("p1", "LowerThird", "First", "under it", 1500, "Strong", 5, 6.5, new VideoAnalysisRect(0, 2 / 3.0, 1, 1 / 3.0), "white", PlacementRegion: "LowerThird"),
        new("p2", "Title", "Second", "", 1000, "Normal", 12, 13, new VideoAnalysisRect(0, 0, 1, 1), "white", PlacementRegion: "CenterBand", Anchor: "Top"),
    ];

    private static FootageAnchors ArtifactOnly()
    {
        VideoAnalysisMedia media = new(60, 30, 1, 1920, 1080, "h264", "aac");
        VideoAnalysisArtifact artifact = new(
            2, media, [new("s1", 0, 10), new("s2", 10, 20)], [], [], [], [],
            new VideoAnalysisProvenance(VideoTranscriptionMode.Off, false, false),
            Sources: [new VideoAnalysisSourceInfo(0, "k", media, ProjectFileId: SourceFile)]);
        return new FootageAnchors(artifact);
    }

    private static string FoldJson(FootageAnchors anchors, int expectedDrops = 0)
    {
        ShadowTimelineTarget target = new(Guid.Parse("22222222-0000-4000-8000-000000000001"), Guid.Parse("22222222-0000-4000-8000-000000000002"), Author.Step, Guid.Parse("22222222-0000-4000-8000-000000000003"));
        List<TimelineAction> actions = [new(TimelineActionKind.KeepSpans, TimelineLane.Cut, ["s1", "s2"], new Dictionary<string, string>(), "", "test", "agent", Author.Step)];
        actions.AddRange(GraphicsTranslator.Translate(Author, Overlays).Actions);
        TimelineBatch batch = new(Guid.Parse("22222222-0000-4000-8000-000000000004"), target.ExecutionId, target.StepResultId, null, null, null, null, null,
            TimelineBatchMode.Replace, 0, 1, 1, 0, actions);
        TimelineFoldResult r = new TimelineFold(new TimelinePrimitives(), anchors).Fold(ShadowTimelineWriter.SeedTimeline(target, anchors.Settings), [batch]);
        r.Dropped.Should().HaveCount(expectedDrops);
        return JsonSerializer.Serialize(r.Document, EditTimelineJson.Options);
    }

    private static string CompileOutput()
    {
        JsonObject output = new() { ["graphics"] = new JsonObject { ["applied"] = true } };
        RunTimelineGraphics.Write(output, GraphicsTranslator.ProgramWindows(Overlays), GraphicsTranslator.TitleLooks(Overlays, Config, 1920, 1080));
        return output.ToJsonString();
    }

    [Fact]
    public void A_fold_from_the_stored_artifact_and_the_compile_output_matches_the_compiles_own_fold()
    {
        // The compile's in-memory anchors, as BuildShadowAnchors registers them.
        FootageAnchors inMemory = ArtifactOnly();
        foreach ((string id, double s, double e) in GraphicsTranslator.ProgramWindows(Overlays)) inMemory.AddSpan(id, new AnchorSpan(AnchorDomain.Program, s, e));
        foreach ((string id, AnchorTitleLook look) in GraphicsTranslator.TitleLooks(Overlays, Config, 1920, 1080)) inMemory.AddTitleLook(id, look);

        // A later fold: only the stored artifact and the stored compile output.
        FootageAnchors stored = ArtifactOnly();
        FootageAnchorsPart.ApplyKept(stored, RunTimelineGraphics.Read(CompileOutput()));

        string expected = FoldJson(inMemory);
        FoldJson(stored).Should().Be(expected);
        expected.Should().Contain("\"band\"").And.Contain("\"subtext\"").And.Contain("\"fadeMs\":450");
        FoldJson(ArtifactOnly(), expectedDrops: 2).Should().NotContain("\"band\"", "without the kept output both graphics drop, which the render refuses by name");
    }

    [Fact]
    public void An_output_with_graphics_but_no_kept_windows_and_looks_is_missing_them()
    {
        RunTimelineGraphics.IsMissing("""{"graphics":{"applied":true}}""").Should().BeTrue();
        RunTimelineGraphics.IsMissing(CompileOutput()).Should().BeFalse();
        RunTimelineGraphics.IsMissing("""{"cuts":3}""").Should().BeFalse("no graphics, nothing to keep");
        RunTimelineGraphics.IsMissing(null).Should().BeFalse();
        RunTimelineGraphics.Read("""{"graphics":{}}""").Should().BeNull();
    }

    [Fact]
    public void A_graphics_entry_that_drew_nothing_is_not_missing_its_windows_and_looks()
    {
        RunTimelineGraphics.IsMissing("""{"graphics":{"enabled":true,"applied":false,"appliedOverlayCount":0,"unavailable":false}}""").Should().BeFalse("graphics were on but none were drawn");
        RunTimelineGraphics.IsMissing("""{"graphics":{"applied":false,"appliedOverlayCount":2}}""").Should().BeTrue("overlays were counted as drawn");
        RunTimelineGraphics.IsMissing("""{"graphics":{"applied":true,"appliedOverlayCount":1}}""").Should().BeTrue();
    }

    [Fact]
    public void A_malformed_entry_is_skipped_and_the_good_ones_are_kept()
    {
        string json = """
            {"graphicWindows":[{"id":5,"startSec":1,"endSec":2},{"id":"ok","startSec":1,"endSec":2},{"id":{"x":1},"startSec":1,"endSec":2},"junk"],
             "graphicLooks":[{"id":7,"look":{}},{"id":["a"],"look":{}},{"id":"ok","look":{"text":"T","color":"#FFFFFF","band":{"x":0,"y":0,"w":1,"h":1,"edge":"center","textHeight":0.05},"fadeMs":0}},null]}
            """;
        RunTimelineGraphics.Kept? kept = RunTimelineGraphics.Read(json);
        kept.Should().NotBeNull();
        kept!.Windows.Should().ContainSingle().Which.Id.Should().Be("ok");
        kept.Looks.Should().ContainSingle().Which.Id.Should().Be("ok");
    }

    [Fact]
    public void The_failure_names_the_graphics_is_refunded_and_is_not_retried()
    {
        RunTimelineGraphics.MissingCode.Should().Be("RENDER_PART_UNSUPPORTED");
        ReelBolt.WorkflowEngine.Services.Billing.CreditGate.IsRefundable(
            ReelBolt.WorkflowEngine.Services.Billing.FailureClassifier.ForCode(RunTimelineGraphics.MissingCode)).Should().BeTrue("the gap is the platform's, found after the hold");
        RunTimelineGraphics.MissingMessage.Should().Contain("graphics");
        TimelineRenderStepExecutor.IsDeterministicUserCode(RunTimelineGraphics.MissingCode).Should().BeTrue();
    }
}
