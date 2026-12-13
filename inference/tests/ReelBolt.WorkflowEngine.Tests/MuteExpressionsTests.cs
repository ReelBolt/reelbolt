using System.Collections.Generic;
using AwesomeAssertions;
using ReelBolt.WorkflowEngine.Services.Video;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

public sealed class MuteExpressionsTests
{
    [Fact]
    public void No_span_leaves_the_sound_untouched()
    {
        MuteExpressions.BuildMediaOverlayCardMuteExpression([]).Should().Be("1");
        MuteExpressions.BuildSilenceTrimMuteExpression([]).Should().Be("1");
    }

    [Fact]
    public void A_span_is_one_fifty_millisecond_ramp_down_silence_and_a_ramp_up()
    {
        string expression = MuteExpressions.BuildMediaOverlayCardMuteExpression([(0.5, 1.5)]);

        expression.Should().Be("if(lt(t,0.5),1,if(lt(t,0.55),(0.55-t)/0.05,if(lte(t,1.45),0,if(lt(t,1.5),(t-1.45)/0.05,1))))");
    }

    [Fact]
    public void Several_spans_multiply_and_the_silence_trim_expression_is_the_same_shape()
    {
        IReadOnlyList<(double StartSec, double EndSec)> spans = [(0.5, 1.5), (3.0, 4.0)];

        string expression = MuteExpressions.BuildSilenceTrimMuteExpression(spans);

        expression.Should().Be(MuteExpressions.BuildMediaOverlayCardMuteExpression(spans));
        expression.Split('*').Should().HaveCount(2);
    }
}
