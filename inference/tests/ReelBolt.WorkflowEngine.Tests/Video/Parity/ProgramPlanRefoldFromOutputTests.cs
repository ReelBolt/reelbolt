#nullable enable
using System.Collections.Generic;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using ReelBolt.Shared.Workflows.RunTimeline;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Video.Parity;

/// <summary>The kept program plan: what is written is what is read back, and an output that used the music level, the fades or the transitions without keeping it is told apart.</summary>
public class ProgramPlanRefoldFromOutputTests
{
    private static readonly AnchorProgramPlan Plan = new(
        -12.5, new AnchorProgramFade(0.5, 1.25, 0.3, 0.75, "white"),
        [new AnchorSeam("k1", "blend", 0.4, 0.4, "fadeblack"), new AnchorSeam("k2", "audioOnly", 0.24, 0, ""), new AnchorSeam("k3", "dipCut", 0.3, 0, "")]);

    [Fact]
    public void A_written_plan_reads_back_the_same()
    {
        JsonObject output = [];
        RunTimelineProgramPlan.Write(output, Plan);
        AnchorProgramPlan? read = RunTimelineProgramPlan.Read(output.ToJsonString());
        read.Should().NotBeNull();
        read!.MusicGainDb.Should().Be(-12.5);
        read.Fade.Should().Be(Plan.Fade);
        read.Seams.Should().Equal(Plan.Seams);
        RunTimelineProgramPlan.IsMissing(output.ToJsonString()).Should().BeFalse();
    }

    [Fact]
    public void A_plan_with_nothing_in_it_is_still_a_plan_so_an_output_that_laid_no_ramp_is_not_taken_for_an_old_one()
    {
        JsonObject output = JsonNode.Parse("{\"transitions\":{\"treatments\":{\"HardCut\":3,\"AudioOnly\":80}}}")!.AsObject();
        RunTimelineProgramPlan.IsMissing(output.ToJsonString()).Should().BeTrue("seams were used and nothing was kept");
        RunTimelineProgramPlan.Write(output, new AnchorProgramPlan(null, null, []));
        RunTimelineProgramPlan.IsMissing(output.ToJsonString()).Should().BeFalse();
        RunTimelineProgramPlan.Read(output.ToJsonString())!.Seams.Should().BeEmpty();
    }

    [Theory]
    [InlineData("{\"programFade\":{\"color\":\"black\"}}", true)]
    [InlineData("{\"music\":{\"gain\":{\"source\":\"absolute\",\"gainDb\":-9}}}", true)]
    [InlineData("{\"music\":{\"gain\":{\"source\":\"intensity\",\"gainDb\":-20}}}", false)]
    [InlineData("{\"transitions\":{\"treatments\":{\"HardCut\":4,\"AudioOnly\":0,\"Dissolve\":0}}}", false)]
    [InlineData("{\"transitions\":{\"treatments\":{\"HardCut\":2,\"Dissolve\":1}}}", true)]
    [InlineData("{\"transitions\":{\"treatments\":{\"HardCut\":2,\"DipCut\":1}}}", true)]
    [InlineData("{}", false)]
    public void An_output_that_used_them_without_keeping_them_is_told_apart(string output, bool missing) =>
        RunTimelineProgramPlan.IsMissing(output).Should().Be(missing);

    [Fact]
    public void A_plan_with_a_value_the_timeline_cannot_hold_is_not_read()
    {
        RunTimelineProgramPlan.Read("{\"programPlan\":{\"fade\":{\"videoInSec\":1,\"videoOutSec\":0,\"audioInSec\":0,\"audioOutSec\":0,\"color\":\"red\"},\"seams\":[]}}")
            .Should().BeNull();
    }

    private static string PlanWith(string music, string seam) =>
        "{\"programPlan\":{" + music + "\"seams\":[" + seam + "]}}";

    private const string GoodSeam = "{\"spanId\":\"s1\",\"treatment\":\"blend\",\"durationSec\":1.2,\"overlapSec\":0.5,\"xfade\":\"fade\"}";

    [Theory]
    [InlineData("\"musicGainDb\":-40,", GoodSeam, false)]
    [InlineData("\"musicGainDb\":6,", GoodSeam, false)]
    [InlineData("\"musicGainDb\":13,", GoodSeam, true)]
    [InlineData("\"musicGainDb\":-61,", GoodSeam, true)]
    [InlineData("", "{\"spanId\":\"s1\",\"treatment\":\"blend\",\"durationSec\":11,\"overlapSec\":0.5,\"xfade\":\"fade\"}", true)]
    [InlineData("", "{\"spanId\":\"s1\",\"treatment\":\"blend\",\"durationSec\":1,\"overlapSec\":11,\"xfade\":\"fade\"}", true)]
    [InlineData("", "{\"spanId\":\"s1\",\"treatment\":\"wipe\",\"durationSec\":1,\"overlapSec\":0.5,\"xfade\":\"fade\"}", true)]
    [InlineData("\"audioLayout\":\"7.1\",", GoodSeam, true)]
    [InlineData("\"audioLayout\":\"mono\",", GoodSeam, false)]
    public void A_kept_plan_that_cannot_be_read_back_whole_is_refused_and_never_read_without_what_was_dropped(string members, string seam, bool refused)
    {
        string output = PlanWith(members, seam);
        RunTimelineProgramPlan.IsRefused(output).Should().Be(refused);
        if (!refused) RunTimelineProgramPlan.Read(output)!.Seams.Should().HaveCount(1);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("{}")]
    [InlineData("{\"caption\":\"programPlan\"}")]
    public void An_output_without_a_kept_plan_is_not_refused_here(string? output) =>
        RunTimelineProgramPlan.IsRefused(output).Should().BeFalse();

    [Fact]
    public void A_kept_plan_that_is_not_an_object_is_refused_not_ignored() =>
        RunTimelineProgramPlan.IsRefused("{\"programPlan\":{\"seams\":\"x\"}}").Should().BeTrue();
}
