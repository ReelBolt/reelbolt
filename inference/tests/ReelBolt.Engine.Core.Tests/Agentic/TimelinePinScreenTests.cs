using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using ReelBolt.Engine.Agentic;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Editing.Proposals;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;
using Xunit;
using static ReelBolt.Engine.Core.Tests.Agentic.TimelineActionTestKit;

namespace ReelBolt.Engine.Core.Tests.Agentic;

public class TimelinePinScreenTests
{
    private static readonly Guid ClipId = Guid.NewGuid();
    private static readonly Guid FileId = Guid.NewGuid();

    private static (bool Ok, Dictionary<string, string> Words, string? Problem) Read(Dictionary<string, string>? text = null, Dictionary<string, double>? numbers = null)
    {
        bool ok = TimelinePinScreen.TryIntentWords(
            key => text is not null && text.TryGetValue(key, out string? v) ? v : null,
            key => numbers is not null && numbers.TryGetValue(key, out double n) ? n : null,
            out Dictionary<string, string> words, out string? problem);
        return (ok, words, problem);
    }

    [Fact]
    public void A_project_file_asset_gives_an_intent_ref_and_a_reader_ref()
    {
        (string IntentRef, string ReaderRef)? media = TimelinePinScreen.PinMediaOf(new AssetRef(AssetRefKind.ProjectFile, FileId));

        media.Should().Be(($"ProjectFile:{FileId:D}", $"file:{FileId:D}"));
    }

    [Fact]
    public void A_step_result_asset_gives_its_own_refs_and_an_asset_without_an_id_gives_none()
    {
        Guid result = Guid.NewGuid();

        TimelinePinScreen.PinMediaOf(new AssetRef(AssetRefKind.StepResult, null, result)).Should().Be(($"StepResult:{result:D}", $"step_result:{result:D}"));
        TimelinePinScreen.PinMediaOf(new AssetRef(AssetRefKind.ProjectFile)).Should().BeNull();
        TimelinePinScreen.PinMediaOf(new AssetRef(AssetRefKind.StepResult)).Should().BeNull();
    }

    [Fact]
    public void Content_is_a_file_alias_a_clip_alias_a_kind_prefixed_id_or_a_bare_guid()
    {
        Guid step = Guid.NewGuid();
        Guid bare = Guid.NewGuid();
        EditTimeline document = Timeline(Clip(ClipId, 0, 90, FileId));
        EditProposalView view = View(items: new() { ["c1"] = ClipId }, files: new() { ["f1"] = FileId });

        TimelinePinScreen.ResolvePinContent("f1", view, document).Ref!.ProjectFileId.Should().Be(FileId);
        TimelinePinScreen.ResolvePinContent("c1", view, document).Ref!.ProjectFileId.Should().Be(FileId);
        TimelinePinScreen.ResolvePinContent($"stepresult:{step}", view, document).Ref!.StepResultId.Should().Be(step);
        TimelinePinScreen.ResolvePinContent($"ProjectFile:{bare}", view, document).Ref!.ProjectFileId.Should().Be(bare);
        TimelinePinScreen.ResolvePinContent(bare.ToString(), view, document).Ref!.ProjectFileId.Should().Be(bare);
    }

    [Fact]
    public void A_step_content_a_step_result_clip_and_unknown_tokens_are_resolved_or_refused_with_their_code()
    {
        Guid result = Guid.NewGuid();
        MediaClip stepClip = new(ClipId, "r", 0, 90, new AssetRef(AssetRefKind.StepResult, null, result));
        EditTimeline document = Timeline(stepClip);
        EditProposalView view = View(items: new() { ["c1"] = ClipId });

        TimelinePinScreen.ResolvePinContent("c1", view, document).Ref!.StepResultId.Should().Be(result);
        (InsertContentRef? none, string? code, string? message) = TimelinePinScreen.ResolvePinContent("step:2", view, document);
        none.Should().BeNull();
        code.Should().Be("step_content");
        message.Should().StartWith("PinScreen: 'step:2' names a run step.");
        TimelinePinScreen.ResolvePinContent("zz", view, document).Should().Be((null, "unknown_id", "PinScreen: 'zz' is not an offered content file."));
        TimelinePinScreen.ResolvePinContent("projectfile:notaguid", view, document).Code.Should().Be("unknown_id");
    }

    [Fact]
    public void No_words_given_reads_as_valid_and_empty()
    {
        (bool ok, Dictionary<string, string> words, string? problem) = Read();

        ok.Should().BeTrue();
        words.Should().BeEmpty();
        problem.Should().BeNull();
    }

    [Fact]
    public void Given_words_and_numbers_are_lower_cased_trimmed_and_written_in_round_trip_form()
    {
        (bool ok, Dictionary<string, string> words, _) = Read(
            new() { ["surface"] = " MESH ", ["matte"] = "None", ["reflections"] = "inherit", ["fit"] = "Cover" },
            new() { ["overscan"] = 0.05, ["sourceIndex"] = 2, ["minConfidence"] = 0.75, ["maxMeshCells"] = 32, ["meshTolerancePx"] = 1.5, ["minCurvature"] = 0.2 });

        ok.Should().BeTrue();
        words.Should().Equal(new Dictionary<string, string>
        {
            ["surface"] = "mesh",
            ["matte"] = "none",
            ["reflections"] = "inherit",
            ["fit"] = "cover",
            ["overscan"] = "0.05",
            ["sourceIndex"] = "2",
            ["minConfidence"] = "0.75",
            ["maxMeshCells"] = "32",
            ["meshTolerancePx"] = "1.5",
            ["minCurvature"] = "0.2"
        });
    }

    [Theory]
    [InlineData("surface", "wavy", "PinScreen: surface is 'auto', 'flat' or 'mesh', not 'wavy'.")]
    [InlineData("matte", "x", "PinScreen: matte is 'inherit' or 'none', not 'x'.")]
    [InlineData("reflections", "x", "PinScreen: reflections is 'inherit' or 'none', not 'x'.")]
    [InlineData("fit", "x", "PinScreen: fit is 'auto', 'contain', 'cover' or 'stretch', not 'x'.")]
    public void An_unknown_word_is_refused_with_the_allowed_set(string key, string value, string expected)
    {
        (bool ok, Dictionary<string, string> words, string? problem) = Read(new() { [key] = value });

        ok.Should().BeFalse();
        words.Should().BeEmpty();
        problem.Should().Be(expected);
    }

    [Theory]
    [InlineData("overscan", 0.2, "PinScreen: overscan is between 0 and 0.1.")]
    [InlineData("overscan", -0.01, "PinScreen: overscan is between 0 and 0.1.")]
    [InlineData("sourceIndex", 1.5, "PinScreen: sourceIndex is a whole number, 0 or more.")]
    [InlineData("sourceIndex", -1, "PinScreen: sourceIndex is a whole number, 0 or more.")]
    [InlineData("minConfidence", 1.1, "PinScreen: minConfidence is between 0 and 1.")]
    [InlineData("maxMeshCells", 0, "PinScreen: maxMeshCells is a whole number from 1 to 64.")]
    [InlineData("maxMeshCells", 65, "PinScreen: maxMeshCells is a whole number from 1 to 64.")]
    [InlineData("maxMeshCells", 2.5, "PinScreen: maxMeshCells is a whole number from 1 to 64.")]
    [InlineData("meshTolerancePx", 0.01, "PinScreen: meshTolerancePx is between 0.05 and 8.")]
    [InlineData("meshTolerancePx", 9, "PinScreen: meshTolerancePx is between 0.05 and 8.")]
    [InlineData("minCurvature", -0.1, "PinScreen: minCurvature is 0 or more.")]
    public void A_number_out_of_range_is_refused_with_its_bounds(string key, double value, string expected)
    {
        (bool ok, _, string? problem) = Read(numbers: new() { [key] = value });

        ok.Should().BeFalse();
        problem.Should().Be(expected);
    }

    [Fact]
    public void The_numeric_bounds_are_inclusive_where_the_hosted_tool_is_inclusive()
    {
        Read(numbers: new() { ["overscan"] = 0, ["minConfidence"] = 1, ["maxMeshCells"] = 64, ["meshTolerancePx"] = 8, ["minCurvature"] = 0 }).Ok.Should().BeTrue();
        Read(numbers: new() { ["overscan"] = 0.1, ["minConfidence"] = 0, ["maxMeshCells"] = 1, ["meshTolerancePx"] = 0.05 }).Ok.Should().BeTrue();
    }

    private static TimelineAction PinAction(Dictionary<string, string> words, params string[] ids) =>
        Worded(TimelineActionKind.PinScreen, words, ids);

    private static Dictionary<string, string> FullWords() => new()
    {
        ["mediaRef"] = $"ProjectFile:{FileId:D}",
        ["contentFrom"] = "ProjectFile",
        ["contentProjectFileId"] = FileId.ToString("D"),
        ["recordIn"] = "30",
        ["recordOut"] = "90"
    };

    private static (EditTimeline, EditProposalView) Scene() =>
        (Timeline(Clip(ClipId, 0, 300, FileId)), View(items: new() { ["c1"] = ClipId }));

    [Fact]
    public void A_pin_compiles_to_an_insert_over_the_resolved_window_with_the_default_intent()
    {
        (EditTimeline document, EditProposalView view) = Scene();

        (EditProposalGroup? group, string? why) = TimelinePinScreen.CompilePinScreen(PinAction(FullWords(), "r1", "c1"), document, view, 30);

        why.Should().BeNull();
        group!.Label.Should().Be("Screen insert r1 over c1");
        group.Ops.Select(o => o["type"]!.GetValue<string>()).Should().Equal("addTrack", "placeOnTop");
        InsertClip insert = JsonSerializer.Deserialize<InsertClip>(group.Ops[1]["item"]!.ToJsonString(), EditTimelineJson.Options)!;
        (insert.RecordIn, insert.RecordOut).Should().Be((30, 90));
        InsertIntent intent = insert.InsertIntent!;
        (intent.MediaRef, intent.RegionId, intent.Surface, intent.Matte, intent.Reflections, intent.Fit).Should().Be(
            ($"ProjectFile:{FileId:D}", "r1", "auto", "inherit", "inherit", null));
        (intent.Overscan, intent.SourceIndex, intent.MinConfidence, intent.MaxMeshCells, intent.MeshTolerancePx, intent.MinCurvature).Should().Be((0.02, null, 0.5, 24, 0.6, 0.01));
        intent.Content.ProjectFileId.Should().Be(FileId);
    }

    [Fact]
    public void A_pin_carries_its_given_intent_words_and_a_step_result_content()
    {
        (EditTimeline document, EditProposalView view) = Scene();
        Guid result = Guid.NewGuid();
        Dictionary<string, string> words = FullWords();
        words.Remove("contentProjectFileId");
        words["contentFrom"] = "stepresult";
        words["contentStepResultId"] = result.ToString("D");
        words["surface"] = "mesh";
        words["sourceIndex"] = "3";
        words["maxMeshCells"] = "40";
        words["overscan"] = "0.05";
        words["fit"] = "cover";

        (EditProposalGroup? group, _) = TimelinePinScreen.CompilePinScreen(PinAction(words, "r1", "c1"), document, view, 30);

        InsertIntent intent = JsonSerializer.Deserialize<InsertClip>(group!.Ops[1]["item"]!.ToJsonString(), EditTimelineJson.Options)!.InsertIntent!;
        (intent.Surface, intent.Fit, intent.SourceIndex, intent.MaxMeshCells, intent.Overscan).Should().Be(("mesh", "cover", 3, 40, 0.05));
        intent.Content.StepResultId.Should().Be(result);
    }

    [Fact]
    public void A_pin_is_refused_with_the_hosted_reason_for_each_missing_piece()
    {
        (EditTimeline document, EditProposalView view) = Scene();

        Why(PinAction(FullWords(), "r1"), document, view).Should().Be("PinScreen: no region was resolved for this insert");
        Why(PinAction(FullWords(), "r1", "zz"), document, view).Should().Be("PinScreen: 'zz' is not an offered item");
        Why(PinAction(Without("mediaRef"), "r1", "c1"), document, view).Should().Be("PinScreen: no analysed media was resolved for this region");
        Why(PinAction(Without("recordOut"), "r1", "c1"), document, view).Should().Be("PinScreen: the screen has no program window");
        Why(PinAction(With("recordOut", "30"), "r1", "c1"), document, view).Should().Be("PinScreen: the screen has no program window");
        Why(PinAction(Without("contentProjectFileId"), "r1", "c1"), document, view).Should().Be("PinScreen: no content was resolved for this insert");
        Why(PinAction(With("contentFrom", "step"), "r1", "c1"), document, view).Should().Be("PinScreen: a timeline has no run step history, so it cannot carry a Step content reference");
        Why(PinAction(With("contentFrom", "StepResult"), "r1", "c1"), document, view).Should().Be("PinScreen: no step result was resolved for this insert");
    }

    [Fact]
    public void A_pin_over_something_other_than_a_clip_is_refused()
    {
        Guid transition = Guid.NewGuid();
        EditTimeline document = Timeline(new InsertClip(transition, "i", 0, 30));
        EditProposalView view = View(items: new() { ["t1"] = transition });

        Why(PinAction(FullWords(), "r1", "t1"), document, view).Should().Be("PinScreen: t1 is not a video clip");
    }

    private static string? Why(TimelineAction action, EditTimeline document, EditProposalView view) =>
        TimelinePinScreen.CompilePinScreen(action, document, view, 30).Why;

    private static Dictionary<string, string> Without(string key)
    {
        Dictionary<string, string> words = FullWords();
        words.Remove(key);
        return words;
    }

    private static Dictionary<string, string> With(string key, string value)
    {
        Dictionary<string, string> words = FullWords();
        words[key] = value;
        return words;
    }
}
