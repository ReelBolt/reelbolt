using System;
using System.Collections.Generic;
using AwesomeAssertions;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Services.Video.TimelineRender;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

public sealed class InsertMatteSpillParityTests
{
    [Theory]
    [InlineData(0.0)]
    [InlineData(0.5)]
    public void MattedInsertIsDespilledWhateverTheMatteSpill(double spill)
    {
        InsertClip insert = new(Guid.NewGuid(), "insert", 0, 60, new AssetRef(AssetRefKind.ProjectFile, Guid.NewGuid(), null), new Keyframed<QuadCorners>(new QuadCorners(new QuadPoint(0.2, 0.2), new QuadPoint(0.8, 0.2), new QuadPoint(0.8, 0.8), new QuadPoint(0.2, 0.8))),
            Matte: new ChromaKeyer("#00FF00", 0.1, 0, spill));

        (List<string> statements, string baseLabel, _) = InsertLayerBuilder.MatteStatements(insert, "[b]", "[l]", "t");

        List<string> expected = [];
        ScreenInsertFilterBuilder.AppendSpillSuppression(expected, "[tba]", "[tbd]", "[tmd]", "[tfp]", "tds");
        statements.Should().Contain(expected);
        statements.Should().Contain("[b]format=rgb24,split=3[tba][tbk][tbd]");
        baseLabel.Should().NotBe("[tba]");
    }
}
