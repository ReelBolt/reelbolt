#nullable enable
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using AwesomeAssertions;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Workflows;
using ReelBolt.WorkflowEngine.Execution;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>S48: the compile writes a <c>speech</c> node when the analysis has a transcript, and nothing otherwise.</summary>
public partial class RunTimelineFormatTests
{
    [Fact]
    public async Task Speech_node_is_present_with_a_transcript_and_absent_without()
    {
        VideoAnalysisArtifact plain = SingleSourceArtifact(10.0);
        VideoAnalysisArtifact withWords = plain with
        {
            Words =
            [
                new VideoAnalysisWord("w0", 0.0, 1.0, "Hello"),
                new VideoAnalysisWord("w1", 1.0, 2.0, "there."),
                new VideoAnalysisWord("w2", 2.0, 3.0, "Second"),
                new VideoAnalysisWord("w3", 3.0, 4.0, "one.")
            ]
        };

        var without = new PlanFixture(plain);
        (await without.RunAsync(BuildDecisionJson("s0"))).Status.Should().Be(StepStatus.Completed);
        without.Output!.ContainsKey("speech").Should().BeFalse();

        var with = new PlanFixture(withWords);
        (await with.RunAsync(BuildDecisionJson("s0"))).Status.Should().Be(StepStatus.Completed);
        JsonObject node = with.Output!["speech"]!.AsObject();
        node["totalSentences"]!.GetValue<int>().Should().Be(2);
        node["fails"]!.GetValue<bool>().Should().BeFalse();
        with.Output!["segments"]!.ToJsonString().Should().Be(without.Output!["segments"]!.ToJsonString(), "the node is a fact, the plan is unchanged");
        with.Output!["outputDurationSec"]!.ToJsonString().Should().Be(without.Output!["outputDurationSec"]!.ToJsonString());
    }

    private static VideoAnalysisArtifact TwoSourceWithWords() => Artifact(
        (0, new VideoAnalysisMedia(4, 30, 1, 1920, 1080), "s0"),
        (1, new VideoAnalysisMedia(5, 30, 1, 1920, 1080), "s1")) with
    {
        Words =
        [
            new VideoAnalysisWord("w0", 0.0, 1.0, "Alpha", 0),
            new VideoAnalysisWord("w1", 1.0, 2.0, "clip.", 0),
            new VideoAnalysisWord("w2", 2.0, 3.0, "First", 0),
            new VideoAnalysisWord("w3", 3.0, 3.9, "words.", 0),
            new VideoAnalysisWord("w4", 0.1, 1.1, "Beta", 1),
            new VideoAnalysisWord("w5", 1.1, 2.1, "clip.", 1),
            new VideoAnalysisWord("w6", 3.0, 4.0, "Another", 1),
            new VideoAnalysisWord("w7", 4.0, 4.9, "sentence.", 1)
        ]
    };

    [Fact]
    public async Task Whole_sentence_keeps_on_two_sources_give_no_speech_facts()
    {
        var fixture = new PlanFixture(TwoSourceWithWords());
        StepExecutionResult result = await fixture.RunAsync(BuildDecisionJson("s0", "s1"));

        result.Status.Should().Be(StepStatus.Completed, because: result.ErrorDetails ?? result.Output);
        JsonObject node = fixture.Output!["speech"]!.AsObject();
        node["totalSentences"]!.GetValue<int>().Should().Be(4);
        node["incompleteSentenceCount"]!.GetValue<int>().Should().Be(0);
        node["joinedFragmentCount"]!.GetValue<int>().Should().Be(0);
        node["reorderedCount"]!.GetValue<int>().Should().Be(0);
        node["fails"]!.GetValue<bool>().Should().BeFalse();
    }

    [Fact]
    public async Task Reorder_permission_follows_KeepOrder_into_the_speech_node()
    {
        var asListed = new PlanFixture(TwoSourceWithWords()) { Config = c => c with { PrePaddingMs = 0, PostPaddingMs = 0, KeepOrder = VideoKeepOrder.AsListed } };
        (await asListed.RunAsync(BuildDecisionJson("s0", "s1"))).Status.Should().Be(StepStatus.Completed);
        asListed.Output!["speech"]!["reorderPermitted"]!.GetValue<bool>().Should().BeTrue();

        var sourceOrder = new PlanFixture(TwoSourceWithWords());
        (await sourceOrder.RunAsync(BuildDecisionJson("s0", "s1"))).Status.Should().Be(StepStatus.Completed);
        sourceOrder.Output!["speech"]!["reorderPermitted"]!.GetValue<bool>().Should().BeFalse();
    }

    /// <summary>Two clips analysed with a transcript each, then compiled whole: the facts are zero on both sources.</summary>
    [Fact]
    public async Task Two_analysed_sources_compile_with_clean_speech_facts_end_to_end()
    {
        string artifactJson = await VideoAnalyzeStepExecutorTests.AnalyseTwoTranscribedSourcesAsync();
        VideoAnalysisArtifact artifact = JsonSerializer.Deserialize<VideoAnalysisArtifact>(artifactJson, ConfigOptions)!;
        artifact.Words.Select(w => w.SourceIndex).Should().Equal(0, 0, 1, 1);
        artifact.Shots.Select(sh => sh.Id).Should().Equal("s0", "s1");

        var fixture = new PlanFixture(artifact);
        StepExecutionResult result = await fixture.RunAsync(BuildDecisionJson("s0", "s1"));

        result.Status.Should().Be(StepStatus.Completed, because: result.ErrorDetails ?? result.Output);
        JsonObject node = fixture.Output!["speech"]!.AsObject();
        node["totalSentences"]!.GetValue<int>().Should().Be(2);
        node["fails"]!.GetValue<bool>().Should().BeFalse();
    }
}
