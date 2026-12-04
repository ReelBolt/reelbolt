using System;
using System.Linq;
using AwesomeAssertions;
using ReelBolt.Inference.Api.Controllers.Dto;
using ReelBolt.Inference.Api.Services.Workflows;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>A Team seat is an Agent step only, so a team can never reach a media or likeness step the MCP run gate would refuse.</summary>
public class TeamSeatSafetyTests
{
    private const string TeamCfg = """{"memberStepOrders":[2],"sessionCeilingMillis":1000}""";

    [Theory]
    [InlineData("VideoGenerate")]
    [InlineData("Voiceover")]
    [InlineData("ImageGenerate")]
    public void A_media_step_is_refused_as_a_team_seat_at_save(string seatType)
    {
        CreateWorkflowStepRequest[] steps =
        [
            new(Guid.NewGuid(), 1, null, "Team", StepType: "Team", TeamConfigJson: TeamCfg),
            new(Guid.NewGuid(), 2, null, "Seat", StepType: seatType)
        ];

        StepConfigSaveValidator.Validate(steps).Should().Contain(e => e.Contains("is not an agent step, so it cannot take a seat"));
    }
}
