using System.Text.Json.Nodes;
using AwesomeAssertions;
using ReelBolt.Engine.Agentic;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Editing.Proposals;
using ReelBolt.Shared.Workflows.RunTimeline;
using Xunit;
using static ReelBolt.Engine.Core.Tests.Agentic.TimelineActionTestKit;

namespace ReelBolt.Engine.Core.Tests.Agentic;

public class TimelineActionCompilerTests
{
    private static readonly Guid AnchorId = Guid.NewGuid();
    private static readonly Guid SoundFile = Guid.NewGuid();

    private static (EditTimeline Document, EditProposalView View) Scene() =>
        (Timeline(Clip(AnchorId, 30, 300)), View(items: new() { ["c1"] = AnchorId }, files: new() { ["s1"] = SoundFile }));

    private static MediaClip PlacedClip(EditProposalGroup group) =>
        group.Ops[1]["item"].Should().BeAssignableTo<JsonObject>().Subject is JsonObject item
            ? System.Text.Json.JsonSerializer.Deserialize<MediaClip>(item.ToJsonString(), EditTimelineJson.Options)!
            : throw new InvalidOperationException();

    [Fact]
    public void Music_over_an_offered_file_runs_from_the_anchor_to_the_program_end_with_the_default_mix()
    {
        (EditTimeline document, EditProposalView view) = Scene();

        (EditProposalGroup? group, string? why) = TimelineActionCompiler.CompilePlaceMusic(
            Worded(TimelineActionKind.PlaceMusic, new(), "s1", "c1"), document, view, 30);

        why.Should().BeNull();
        group!.Label.Should().Be("Music from c1 to the end of the timeline");
        group.Ops.Select(o => o["type"]!.GetValue<string>()).Should().Equal("addTrack", "placeOnTop");
        MediaClip clip = PlacedClip(group);
        (clip.RecordIn, clip.RecordOut).Should().Be((30, 300));
        clip.GainDb!.Value.Should().Be(-12);
        clip.Intent!.Text.Should().Be("looptofit");
        group.TouchedItemIds.Should().Equal(AnchorId, clip.Id);
        group.TouchesUserOwned.Should().BeFalse();
    }

    [Fact]
    public void Music_intensity_and_ducking_words_set_the_gain_and_the_fit_word_is_kept()
    {
        (EditTimeline document, EditProposalView view) = Scene();

        (EditProposalGroup? group, _) = TimelineActionCompiler.CompilePlaceMusic(
            Worded(TimelineActionKind.PlaceMusic, new() { ["intensity"] = "quiet", ["ducking"] = "heavy", ["fit"] = "trim" }, "s1", "c1"), document, view, 30);

        MediaClip clip = PlacedClip(group!);
        clip.GainDb!.Value.Should().Be(-24);
        clip.Intent!.Text.Should().Be("trim");
    }

    [Fact]
    public void Music_may_name_a_project_file_clip_of_the_document_as_its_track()
    {
        Guid file = Guid.NewGuid();
        Guid sourceId = Guid.NewGuid();
        EditTimeline document = Timeline(Clip(AnchorId, 0, 120), Clip(sourceId, 120, 180, file));
        EditProposalView view = View(items: new() { ["c1"] = AnchorId, ["c2"] = sourceId });

        (EditProposalGroup? group, string? why) = TimelineActionCompiler.CompilePlaceMusic(
            Worded(TimelineActionKind.PlaceMusic, new(), "c2", "c1"), document, view, 30);

        why.Should().BeNull();
        PlacedClip(group!).AssetRef.ProjectFileId.Should().Be(file);
    }

    [Fact]
    public void Music_starts_at_a_moment_frame_when_the_anchor_is_a_moment()
    {
        (EditTimeline document, EditProposalView view) = Scene();
        view = View(items: new() { ["c1"] = AnchorId }, files: new() { ["s1"] = SoundFile },
            moments: new() { ["e1"] = new ViewMoment("e1", AnchorId, "c1", 100, "beat", null) });

        (EditProposalGroup? group, _) = TimelineActionCompiler.CompilePlaceMusic(
            Worded(TimelineActionKind.PlaceMusic, new(), "s1", "e1"), document, view, 30);

        PlacedClip(group!).RecordIn.Should().Be(100);
    }

    [Theory]
    [InlineData("s1", "zz", "PlaceMusic: 'zz' is not an offered item")]
    [InlineData("nope", "c1", "PlaceMusic: 'nope' is not an offered sound file")]
    [InlineData("", "c1", "PlaceMusic: '' is not an offered sound file")]
    public void Music_refuses_with_the_reason_the_hosted_tool_gives(string track, string anchor, string expected)
    {
        (EditTimeline document, EditProposalView view) = Scene();

        (EditProposalGroup? group, string? why) = TimelineActionCompiler.CompilePlaceMusic(
            Worded(TimelineActionKind.PlaceMusic, new(), track, anchor), document, view, 30);

        group.Should().BeNull();
        why.Should().Be(expected);
    }

    [Fact]
    public void Music_with_no_room_after_its_start_is_refused()
    {
        Guid late = Guid.NewGuid();
        EditTimeline document = Timeline(Clip(late, 0, 100));
        EditProposalView view = View(items: new() { ["c1"] = late }, files: new() { ["s1"] = SoundFile });
        view = view with { InFrame = 100 };

        (_, string? why) = TimelineActionCompiler.CompilePlaceMusic(Worded(TimelineActionKind.PlaceMusic, new(), "s1", "c1"), document, view, 30);

        why.Should().Be("PlaceMusic: no room for music at 'c1'");
    }

    [Fact]
    public void A_graphic_over_an_anchor_is_clamped_to_the_anchor_and_the_view_range()
    {
        Guid asset = Guid.NewGuid();
        EditTimeline document = Timeline(Clip(AnchorId, 30, 300), Clip(asset, 300, 400));
        EditProposalView view = View(items: new() { ["c1"] = AnchorId, ["g1"] = asset }) with { InFrame = 60, OutFrame = 200 };

        (EditProposalGroup? group, string? why) = TimelineActionCompiler.CompileAddGraphicAsset(
            Worded(TimelineActionKind.AddGraphicAsset, new() { ["kind"] = "lowerthird" }, "g1", "c1"), document, view, 30);

        why.Should().BeNull();
        group!.Label.Should().Be("Graphic from g1 over c1");
        MediaClip clip = PlacedClip(group);
        (clip.RecordIn, clip.RecordOut).Should().Be((60, 200));
        clip.Intent.Should().Be(new ItemIntent("title", "g1", "lowerthird"));
        group.Ops[0]["track"]!["kind"]!.ToString().Should().BeEquivalentTo("Video");
    }

    [Theory]
    [InlineData("zz", "c1", "AddGraphicAsset: 'zz' is not an offered item")]
    [InlineData("g1", "zz", "AddGraphicAsset: 'zz' is not an offered item")]
    public void A_graphic_refuses_an_unknown_asset_or_anchor(string asset, string anchor, string expected)
    {
        Guid assetId = Guid.NewGuid();
        EditTimeline document = Timeline(Clip(AnchorId, 30, 300), Clip(assetId, 300, 400));
        EditProposalView view = View(items: new() { ["c1"] = AnchorId, ["g1"] = assetId });

        (EditProposalGroup? group, string? why) = TimelineActionCompiler.CompileAddGraphicAsset(
            Worded(TimelineActionKind.AddGraphicAsset, new(), asset, anchor), document, view, 30);

        group.Should().BeNull();
        why.Should().Be(expected);
    }

    [Fact]
    public void A_graphic_whose_asset_is_not_a_project_file_is_refused()
    {
        Guid assetId = Guid.NewGuid();
        MediaClip stepResult = new(assetId, "r", 300, 400, new AssetRef(ReelBolt.Shared.Data.Models.AssetRefKind.StepResult, null, Guid.NewGuid()));
        EditTimeline document = Timeline(Clip(AnchorId, 30, 300), stepResult);
        EditProposalView view = View(items: new() { ["c1"] = AnchorId, ["g1"] = assetId });

        (_, string? why) = TimelineActionCompiler.CompileAddGraphicAsset(Worded(TimelineActionKind.AddGraphicAsset, new(), "g1", "c1"), document, view, 30);

        why.Should().Be("AddGraphicAsset: 'g1' is not a project file");
    }

    [Fact]
    public void A_graphic_with_no_room_is_refused()
    {
        Guid assetId = Guid.NewGuid();
        EditTimeline document = Timeline(Clip(AnchorId, 30, 300), Clip(assetId, 300, 400));
        EditProposalView view = View(items: new() { ["c1"] = AnchorId, ["g1"] = assetId }) with { InFrame = 300 };

        (_, string? why) = TimelineActionCompiler.CompileAddGraphicAsset(Worded(TimelineActionKind.AddGraphicAsset, new(), "g1", "c1"), document, view, 30);

        why.Should().Be("AddGraphicAsset: no room for a graphic at 'c1'");
    }
}
