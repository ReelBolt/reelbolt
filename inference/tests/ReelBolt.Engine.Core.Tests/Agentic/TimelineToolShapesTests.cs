using AwesomeAssertions;
using Microsoft.Extensions.AI;
using ReelBolt.Engine.Agentic;
using Xunit;

namespace ReelBolt.Engine.Core.Tests.Agentic;

public class TimelineToolShapesTests
{
    private static AIFunction Shape(Delegate method, string name, string description) =>
        AIFunctionFactory.Create(method, name, description);

    private static string[] Parameters(AIFunction function) =>
        [.. function.JsonSchema.GetProperty("properties").EnumerateObject().Select(p => p.Name)];

    [Fact]
    public void Read_timeline_publishes_its_name_and_arguments()
    {
        AIFunction function = Shape(TimelineToolShapes.ReadTimelineShape, "ReadTimeline", TimelineToolShapes.ReadTimelineDescription);

        function.Name.Should().Be("ReadTimeline");
        Parameters(function).Should().Equal("lane", "fromFrame", "toFrame", "fromSec", "toSec");
    }

    [Fact]
    public void Create_edit_timeline_publishes_name_and_settings()
    {
        AIFunction function = Shape(TimelineToolShapes.CreateEditTimelineShape, "CreateEditTimeline", TimelineToolShapes.CreateEditTimelineDescription);

        function.Name.Should().Be("CreateEditTimeline");
        Parameters(function).Should().Equal("name", "settings");
    }

    [Fact]
    public void Ask_specialist_publishes_its_four_arguments()
    {
        AIFunction function = Shape(TimelineToolShapes.AskSpecialistShape, "AskSpecialist", TimelineToolShapes.AskSpecialistDescription);

        function.Name.Should().Be("AskSpecialist");
        Parameters(function).Should().Equal("craft", "instruction", "scope", "quote");
    }

    [Fact]
    public void Render_timeline_publishes_its_arguments()
    {
        AIFunction function = Shape(TimelineToolShapes.RenderTimelineShape, "RenderTimeline", TimelineToolShapes.RenderTimelineDescription);

        function.Name.Should().Be("RenderTimeline");
        Parameters(function).Should().Equal("baseRevision", "preset", "captions", "range", "acceptEstimateCredits");
    }

    [Fact]
    public void Apply_timeline_ops_publishes_its_arguments()
    {
        AIFunction function = Shape(TimelineToolShapes.ApplyTimelineOpsShape, "ApplyTimelineOps", TimelineToolShapes.ApplyTimelineOpsDescription);

        Parameters(function).Should().Equal("ops", "baseRevision", "undo", "changeSetId");
    }

    [Fact]
    public void Pin_screen_publishes_its_arguments()
    {
        AIFunction function = Shape(TimelineToolShapes.PinScreenShape, "PinScreen", TimelineToolShapes.PinScreenDescription);

        Parameters(function).Should().Equal(
            "region", "anchor", "content", "surface", "matte", "reflections", "fit", "overscan",
            "sourceIndex", "minConfidence", "maxMeshCells", "meshTolerancePx", "minCurvature", "reason");
    }

    [Fact]
    public void Apply_silence_trim_publishes_its_arguments()
    {
        AIFunction function = Shape(TimelineToolShapes.ApplySilenceTrimShape, "ApplySilenceTrim", TimelineToolShapes.ApplySilenceTrimDescription);

        Parameters(function).Should().Equal("baseRevision", "policy", "scope");
    }

    [Fact]
    public void The_media_analysis_shapes_publish_their_arguments()
    {
        Parameters(Shape(TimelineToolShapes.GetMediaAnalysisShape, "GetMediaAnalysis", TimelineToolShapes.GetMediaAnalysisDescription))
            .Should().Equal("mediaRef", "kind", "fromSec", "toSec", "cursor", "limit");
        Parameters(Shape(TimelineToolShapes.ReadProjectTranscriptShape, "ReadProjectTranscript", TimelineToolShapes.ReadProjectTranscriptDescription))
            .Should().Equal("mediaRef", "fromSec", "toSec", "cursor", "limit");
    }

    [Fact]
    public void List_timeline_changes_publishes_its_argument_and_literal_description()
    {
        AIFunction function = Shape(TimelineToolShapes.ListTimelineChangesShape, "ListTimelineChanges", TimelineToolShapes.ListTimelineChangesDescription);

        Parameters(function).Should().Equal("sinceRevision");
        function.Description.Should().Be(
            "List the changes made to the timeline and, given sinceRevision, the document diff between that revision and the current one: " +
            "added, removed and changed item ids with the field names that changed, plus the pending staged overlay. Diffs are taken against " +
            "the stored document snapshots; without sinceRevision the base is the latest stored snapshot before the current revision, and a " +
            "requested revision with no stored snapshot answers revision_snapshot_missing. Free and read-only.");
    }

    [Fact]
    public void Apply_timeline_changes_publishes_its_arguments_and_literal_description()
    {
        AIFunction function = Shape(TimelineToolShapes.ApplyTimelineChangesShape, "ApplyTimelineChanges", TimelineToolShapes.ApplyTimelineChangesDescription);

        Parameters(function).Should().Equal("changeSetId", "baseRevision", "changeSetSeen");
        function.Description.Should().Be(
            "Apply your own open staged change set to the timeline through the same write path a person's save uses: Edit permission, " +
            "the content gates, the document validator and baseRevision concurrency. Returns {ok, editTimelineId, changeSetId, revision, applied, dropped}. " +
            "The set is accepted in the same transaction as the one revision bump; nothing is applied when the document moved on or a staged item is gone, " +
            "and the answer names the set to re-read, the current revision and the dropped items.");
    }

    [Fact]
    public void Reject_timeline_changes_publishes_its_argument_and_literal_description()
    {
        AIFunction function = Shape(TimelineToolShapes.RejectTimelineChangesShape, "RejectTimelineChanges", TimelineToolShapes.RejectTimelineChangesDescription);

        Parameters(function).Should().Equal("changeSetId");
        function.Description.Should().Be(
            "Reject your own open staged change set. Idempotent: rejecting an already-rejected set answers ok. The document is never touched.");
    }

    [Fact]
    public void Get_timeline_render_publishes_its_argument_and_literal_description()
    {
        AIFunction function = Shape(TimelineToolShapes.GetTimelineRenderShape, "GetTimelineRender", TimelineToolShapes.GetTimelineRenderDescription);

        Parameters(function).Should().Equal("executionId");
        function.Description.Should().Be(
            "Poll one render of this timeline by the executionId RenderTimeline answered. Returns {ok, state, outputFileId?, durationSec?, " +
            "sizeBytes?, downloadUrl?, expiresAt?} and, on a failure, failureCode and message. When the render is done the answer carries a " +
            "short-lived download link the host can open; it never carries a storage key. A render of a timeline under an output hold is not listed.");
    }

    [Fact]
    public void Create_edit_timeline_from_run_publishes_its_arguments_and_literal_description()
    {
        AIFunction function = Shape(
            TimelineToolShapes.CreateEditTimelineFromRunShape, "CreateEditTimelineFromRun", TimelineToolShapes.CreateEditTimelineFromRunDescription);

        Parameters(function).Should().Equal("stepResultId", "name", "projectId");
        function.Description.Should().Be(
            "Create a new edit timeline from one workflow step result's timeline manifest, the same way the editor's \"Open in editor\" row does. " +
            "Returns {ok, editTimelineId, revision} and, when the seed could not place every item, unplacedItems. " +
            "This writes a new document, not a staged change, and needs the person's Edit permission on the project.");
    }

    [Fact]
    public void The_settings_record_carries_the_four_format_values()
    {
        string[] parameters = [.. typeof(TimelineToolShapes.McpTimelineSettings)
            .GetConstructors()
            .Single()
            .GetParameters()
            .Select(p => p.Name!)];

        parameters.Should().Equal("Width", "Height", "Fps", "AspectPolicy");
    }
}
