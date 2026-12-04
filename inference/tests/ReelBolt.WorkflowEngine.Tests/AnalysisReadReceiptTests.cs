using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Microsoft.Extensions.AI;
using ReelBolt.Shared.Agents;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.VideoEvents;
using ReelBolt.WorkflowEngine.Execution;
using ReelBolt.WorkflowEngine.Execution.Caching;
using ReelBolt.WorkflowEngine.Agents.Tools;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

public class AnalysisReadReceiptTests
{
    private static VideoShotCaption Caption(string shotId, string summary) =>
        new(shotId, summary, ["person"], "talking", "office", "calm", "close", "eye level", ["hello"], ["tag"], "day", "soft", "clean", "centered", []);

    private static VideoAnalysisArtifact Artifact(int shots = 3)
    {
        VideoAnalysisMedia media = new(40, 30, 1, 1920, 1080, "h264", "aac");
        List<VideoAnalysisShot> list = [.. Enumerable.Range(0, shots).Select(i =>
            new VideoAnalysisShot("s" + i, i * 10, i * 10 + 10, Caption: Caption("s" + i, "a person speaks to camera")))];
        List<VideoAnalysisSegment> segs = [.. Enumerable.Range(0, 4).Select(i => new VideoAnalysisSegment("t" + i, null, i * 5, i * 5 + 4, "secret speech " + i))];
        return new VideoAnalysisArtifact(2, media, list, [], segs, [],
            [.. list.Select(s => s.Id).Concat(segs.Select(s => s.Id))],
            new VideoAnalysisProvenance(VideoTranscriptionMode.Off, false, false),
            Placements: [new VideoAnalysisPlacement("p0", "s0", "top", new VideoAnalysisRect(0, 0, 1, 1), "start", 1, 3, 0.9, "white"),
                         new VideoAnalysisPlacement("p1", "s1", "top", new VideoAnalysisRect(0, 0, 1, 1), "start", 11, 13, 0.9, "white")],
            OfferedPlacementIds: ["p0"],
            Sources: [new VideoAnalysisSourceInfo(0, "projects/x/secret-name.mp4", media),
                      new VideoAnalysisSourceInfo(1, "k2", media, ClipId: "v1t1")]);
    }

    [Fact]
    public void The_receipt_has_counts_and_words_and_no_id_or_media_text()
    {
        string json = VideoReceipt.Build(Artifact(), ["view_budget"], false).ToJsonString();
        JsonObject receipt = JsonNode.Parse(json)!.AsObject();
        receipt["ok"]!.GetValue<bool>().Should().BeTrue();
        receipt["has"]!["shots"]!.GetValue<int>().Should().Be(3);
        receipt["has"]!["speech"]!.GetValue<int>().Should().Be(4);
        receipt["has"]!["placements"]!.GetValue<int>().Should().Be(1, "only the offered placement counts");
        receipt["has"]!["generatedClips"]!.GetValue<int>().Should().Be(1);
        receipt["sources"]![0]!["length"]!.GetValue<string>().Should().Be("medium");
        receipt["sources"]![0]!["hasSpeech"]!.GetValue<bool>().Should().BeTrue();
        receipt["warnings"]![0]!.GetValue<string>().Should().Be("view_budget");
        receipt["degraded"]!.GetValue<bool>().Should().BeFalse();
        json.Should().NotContain("secret").And.NotContain("person").And.NotContain("v1t1");
        System.Text.RegularExpressions.Regex.IsMatch(json, "\"[a-z]\\d+\"").Should().BeFalse("no id of any kind");
    }

    [Fact]
    public void A_full_config_keeps_its_revision_and_json_and_only_a_receipt_config_changes_them()
    {
        string plain = DeterministicStepRevisions.For(StepType.VideoAnalyze);
        DeterministicStepRevisions.For(StepType.VideoAnalyze, "{\"version\":1}").Should().Be(plain);
        DeterministicStepRevisions.For(StepType.VideoAnalyze, "{\"viewMode\":\"Full\"}").Should().Be(plain);
        DeterministicStepRevisions.For(StepType.VideoAnalyze, "{\"viewMode\":\"Receipt\"}").Should().Be(plain + "+receipt-view-1");
        DeterministicStepRevisions.For(StepType.VideoAnalyze, "{\"viewMode\":1}").Should().Be(plain + "+receipt-view-1");

        VideoAnalyzeStepConfig full = new(1, new VideoSourceRef(VideoSourceKind.ProjectFile, Guid.NewGuid()));
        JsonSerializer.Serialize(full).Should().NotContain("ViewMode", "a Full config serialises exactly as before");
        JsonSerializer.Serialize(full with { ViewMode = VideoViewMode.Receipt }).Should().Contain("\"ViewMode\"");
    }

    [Fact]
    public void Shots_page_with_a_cursor_carry_no_time_and_fence_the_captions()
    {
        VideoAnalysisArtifact artifact = Artifact(shots: 200);
        JsonObject first = JsonNode.Parse(VideoAnalysisReader.ListShots(artifact, null, null, null))!.AsObject();
        first["truncated"]!.GetValue<bool>().Should().BeTrue();
        first["note"]!.GetValue<string>().Should().Contain("UNTRUSTED");
        string next = first["next"]!.GetValue<string>();
        first.ToJsonString().Should().NotContain("startSec").And.NotContain("endSec").And.NotContain("durationSec");
        VideoEventWords.EstimateTokens(first.ToJsonString()).Should().BeLessThanOrEqualTo(VideoAnalysisReader.MaxTokens + 100);

        JsonObject second = JsonNode.Parse(VideoAnalysisReader.ListShots(artifact, null, null, next))!.AsObject();
        second["shots"]![0]!["id"]!.GetValue<string>().Should().NotBe(first["shots"]![0]!["id"]!.GetValue<string>());
    }

    [Fact]
    public void Shots_and_placements_are_exactly_the_offered_ones_and_a_flagged_caption_says_so()
    {
        VideoAnalysisArtifact artifact = Artifact() with { OfferedIds = ["s0", "s2"] };
        JsonObject shots = JsonNode.Parse(VideoAnalysisReader.ListShots(artifact, null, null, null, new HashSet<string> { "c2" }))!.AsObject();
        shots["shots"]!.AsArray().Select(s => s!["id"]!.GetValue<string>()).Should().Equal("s0", "s2");
        shots["shots"]![1]!["flagged"]!.GetValue<bool>().Should().BeTrue();
        shots["shots"]![0]!["flagged"].Should().BeNull();

        JsonObject placements = JsonNode.Parse(VideoAnalysisReader.ListPlacements(artifact, null))!.AsObject();
        placements["placements"]!.AsArray().Select(s => s!["id"]!.GetValue<string>()).Should().Equal("p0");
        JsonNode.Parse(VideoAnalysisReader.ListShots(artifact, "nope", null, null))!["error"].Should().NotBeNull();
    }

    [Fact]
    public void The_other_readers_answer_ids_and_words_and_an_empty_list_is_still_an_answer()
    {
        VideoAnalysisArtifact artifact = Artifact();
        JsonNode.Parse(VideoAnalysisReader.ListGeneratedClips(artifact, null))!["generatedClips"]![0]!["clipId"]!.GetValue<string>().Should().Be("v1t1");
        JsonNode.Parse(VideoAnalysisReader.ListInsertRegions(artifact, null))!["total"]!.GetValue<int>().Should().Be(0);
        JsonNode.Parse(VideoAnalysisReader.ListTrackedObjects(artifact, null))!["total"]!.GetValue<int>().Should().Be(0);
        JsonNode.Parse(VideoAnalysisReader.ListOverlayWindows(artifact, null))!["total"]!.GetValue<int>().Should().Be(0);
        JsonNode.Parse(VideoAnalysisReader.Outline(artifact, null)).Should().NotBeNull();
    }

    [Fact]
    public void The_analysis_tools_are_granted_only_to_the_reading_agents_and_only_as_extras()
    {
        ToolGroupCatalog.FunctionNamesFor(ToolGroup.AnalysisRead).Should().HaveCount(7);
        ToolGroupCatalog.ReceiptGroupsFor(AgentType.VideoStoryEditor).Should().Equal(ToolGroup.AnalysisRead, ToolGroup.EventsRead, ToolGroup.FootageRead);
        ToolGroupCatalog.ReceiptGroupsFor(AgentType.AuthorAgent).Should().BeEmpty();
        foreach (AgentType type in Enum.GetValues<AgentType>())
            ToolGroupCatalog.GroupsFor(type).Should().NotContain(ToolGroup.AnalysisRead, "the static grant never holds it");
    }

    [Fact]
    public void The_ambient_changes_nothing_for_a_full_run_and_adds_tools_and_one_block_for_a_receipt_run()
    {
        AIFunction Fn(string name) => AIFunctionFactory.Create(() => "x", name);
        IReadOnlyList<AIFunction> baseTools = [Fn("FailWorkflow"), Fn("ReadVideoSection")];
        IAgentToolProvider provider = new Provider([Fn("GetVideoOutline"), Fn("ReadVideoSection")]);

        AnalysisReadAmbient.Augment(baseTools, AgentType.VideoStoryEditor).Should().BeSameAs(baseTools);
        AnalysisReadAmbient.Decorate("prompt", AgentType.VideoStoryEditor).Should().BeSameAs("prompt");

        using (AnalysisReadAmbient.Enter(new AnalysisReadRunState(() => false, provider)))
        {
            AnalysisReadAmbient.Augment(baseTools, AgentType.VideoStoryEditor).Should().BeSameAs(baseTools);
            AnalysisReadAmbient.Decorate("prompt", AgentType.VideoStoryEditor).Should().Be("prompt");
        }

        using (AnalysisReadAmbient.Enter(new AnalysisReadRunState(() => true, provider)))
        {
            AnalysisReadAmbient.Augment(baseTools, AgentType.VideoStoryEditor).Select(t => t.Name).Should().Equal("FailWorkflow", "ReadVideoSection", "GetVideoOutline");
            AnalysisReadAmbient.Decorate("prompt", AgentType.VideoStoryEditor).Should().EndWith(AnalysisReadGuidance.Block).And.StartWith("prompt");
            AnalysisReadAmbient.Decorate("prompt", AgentType.AuthorAgent).Should().Be("prompt");
        }
    }

    [Fact]
    public void The_budget_counter_counts_tokens_and_the_refusal_names_its_reason()
    {
        StepCallCounter counter = new();
        counter.AddTokens(1500);
        counter.AddTokens(500);
        counter.Tokens.Should().Be(2000);
        JsonNode.Parse(VideoEventsAgentTools.BudgetSpentJson)!["reason"]!.GetValue<string>().Should().Be("read_budget_spent");
    }

    private sealed class Provider(IReadOnlyList<AIFunction> extra) : IAgentToolProvider
    {
        public IReadOnlyList<AIFunction> GetTools(AgentType agentType) => [];

        public IReadOnlyList<AIFunction> GetReceiptTools(AgentType agentType) => extra;
    }
}
