#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AwesomeAssertions;
using ReelBolt.Shared.Editing.CutPlanning;
using ReelBolt.Shared.Workflows;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>
/// N1b: the pure cut-planning stages live in <c>ReelBolt.Shared.Editing.CutPlanning</c> and are reachable without a
/// RunTimelinePlanner, while the executor holds no second copy of them.
/// </summary>
public class CutPlanningExtractionTests
{
    private static (double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds) Span(
        double start, double end, int sourceIndex, params string[] originIds) => (start, end, sourceIndex, originIds);

    private static SpanNormalisationInput NormalisationInput(
        IReadOnlyList<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)> raw,
        bool asListed = false,
        bool reorderPermitted = false,
        bool allowEditorOrder = false,
        string? decisionOrder = null,
        double prePadSec = 0,
        double postPadSec = 0,
        double minSegmentSec = 0,
        int maxSegments = 500,
        IReadOnlyDictionary<int, double>? durations = null,
        IReadOnlySet<int>? compositions = null) =>
        new(raw, asListed, reorderPermitted, allowEditorOrder, decisionOrder, prePadSec, postPadSec, minSegmentSec, maxSegments,
            durations ?? new Dictionary<int, double> { [0] = 100 }, compositions ?? new HashSet<int>());

    [Fact]
    public void The_shared_planner_plans_without_an_executor_instance()
    {
        List<double> lengths = CutPlanner.Default.PlanTargetLength([10, 10], null, 15);

        lengths.Sum().Should().BeLessThanOrEqualTo(15.0001);
        lengths.Should().HaveCount(2);
        CutPlanner.Default.NormaliseSpans(NormalisationInput([Span(1, 2, 0, "s1")])).Spans.Should().ContainSingle();
    }

    [Fact]
    public void As_listed_keeps_the_editors_order_and_a_later_replay_of_earlier_footage_is_trimmed()
    {
        SpanNormalisationResult result = CutPlanner.Default.NormaliseSpans(
            NormalisationInput([Span(5, 9, 0, "late"), Span(0, 7, 0, "early")], asListed: true));

        result.KeepAsListed.Should().BeTrue();
        result.Spans.Select(s => (s.Start, s.End, s.SourceIndex)).Should().Equal((5.0, 9.0, 0), (0.0, 5.0, 0));
        result.Spans.Select(s => s.OriginIds.Single()).Should().Equal("late", "early");
        result.OverlapTrimmedSpans.Should().Be(1);
    }

    [Fact]
    public void Source_order_sorts_each_same_source_run_and_counts_the_reorder()
    {
        SpanNormalisationResult result = CutPlanner.Default.NormaliseSpans(
            NormalisationInput([Span(5, 9, 0, "late"), Span(0, 3, 0, "early")]));

        result.KeepAsListed.Should().BeFalse();
        result.Spans.Select(s => s.Start).Should().Equal(0.0, 5.0);
        result.SpansReordered.Should().Be(2);
        result.ReorderReason.Should().Be("source_order_default");
    }

    [Fact]
    public void The_authors_permission_lets_an_unworded_out_of_order_list_keep_its_order()
    {
        SpanNormalisationResult result = CutPlanner.Default.NormaliseSpans(
            NormalisationInput([Span(5, 9, 0, "late"), Span(0, 3, 0, "early")], allowEditorOrder: true));

        result.KeepAsListed.Should().BeTrue();
        result.EditorListKeptByPermission.Should().BeTrue();
    }

    [Fact]
    public void Padding_clamps_to_the_source_and_a_composition_is_not_padded()
    {
        SpanNormalisationResult result = CutPlanner.Default.NormaliseSpans(NormalisationInput(
            [Span(0.5, 9.8, 0, "a"), Span(2, 3, 1, "b")], prePadSec: 1, postPadSec: 1,
            durations: new Dictionary<int, double> { [0] = 10, [1] = 10 }, compositions: new HashSet<int> { 1 }));

        result.Spans.Select(s => (s.Start, s.End, s.SourceIndex)).Should().Equal((0.0, 10.0, 0), (2.0, 3.0, 1));
    }

    [Fact]
    public void The_segment_cap_drops_the_tail_and_reports_it()
    {
        SpanNormalisationResult result = CutPlanner.Default.NormaliseSpans(
            NormalisationInput([Span(0, 1, 0, "a"), Span(2, 3, 0, "b"), Span(4, 5, 0, "c")], maxSegments: 2));

        result.Spans.Should().HaveCount(2);
        result.DroppedOverCap.Should().Be(1);
    }

    [Fact]
    public void The_sentence_unit_builder_reads_words_without_storage()
    {
        VideoAnalysisArtifact artifact = new(
            2, new VideoAnalysisMedia(10, 30, 1, 1920, 1080, "h264", "aac"), [], [], [],
            [new VideoAnalysisWord("w1", 0, 1, "Hello."), new VideoAnalysisWord("w2", 1, 2, "World.")],
            [], new VideoAnalysisProvenance(VideoTranscriptionMode.Off, false, false));

        Dictionary<int, IReadOnlyList<SpeechUnit>> units = CutPlanner.Default.BuildSentenceUnits(artifact, [0], new HashSet<int>());

        units.Should().ContainKey(0);
        units[0].Should().NotBeEmpty();
    }

    [Fact]
    public void The_stage_types_are_declared_only_in_the_shared_cut_planning_folder()
    {
        string src = Path.Combine(InferenceRoot(), "src");
        string[] stages =
        [
            "class TargetLengthPlanner", "class UnitLengthFit", "class SentenceCuts", "class SpeechSafeCuts",
            "class SentenceEndSnap", "class WholeShotFit", "class WholeShotPlanner", "class SentenceUnitBuilder",
            "class SpanNormaliser", "class CutPlanner", "interface ICutPlanner",
        ];

        foreach (string stage in stages)
        {
            string[] declaring = [.. Directory.EnumerateFiles(src, "*.cs", SearchOption.AllDirectories)
                .Where(f => File.ReadAllText(f).Contains(stage, StringComparison.Ordinal))];
            declaring.Should().ContainSingle(stage + " has one declaration");
            declaring[0].Should().Contain(Path.Combine("ReelBolt.Engine.Core", "Editing", "CutPlanning"));
        }
    }

    [Fact]
    public void The_planner_holds_no_second_copy_of_the_stages()
    {
        string text = string.Concat(Directory.EnumerateFiles(
            Path.Combine(InferenceRoot(), "src", "ReelBolt.WorkflowEngine", "Execution", "StepExecutors", "RunTimelinePlanner"), "*.cs")
            .Select(File.ReadAllText));

        text.Should().Contain("CutPlan.NormaliseSpans(");
        text.Should().Contain("CutPlan.FitUnitLength(");
        text.Should().Contain("CutPlan.SnapSpeechSafeCuts(");
        text.Should().Contain("internal sealed class TakeSelectionFilter(IEnumerable<string> selectedTakeIds)");
        text.Should().NotContain("var coveredBySource = new Dictionary<int, List<(double Start, double End)>>()");
        text.Should().NotContain("result[^1] = (prevStart, Math.Max(prevEnd, end)");
        text.Should().NotContain("private static List<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)> CoalesceAdjacent(");
    }

    private static string InferenceRoot()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "ReelBolt.sln"))) return directory.FullName;
            directory = directory.Parent;
        }

        throw new InvalidOperationException("ReelBolt.sln not found above the test output directory.");
    }
}
