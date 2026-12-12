using System;
using System.Collections.Generic;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using ReelBolt.Inference.Api.Controllers.Dto;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.Workflows;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Workflows;

public sealed class TimelineSourceSaveValidatorTests
{
    private static IReadOnlyList<string> Validate(string config)
    {
        using InferenceApiDbContext db = new(new DbContextOptionsBuilder<InferenceApiDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        CreateWorkflowStepRequest step = new(Guid.NewGuid(), 2, null, null, StepType: "VideoAnalyze", VideoAnalyzeConfigJson: config);
        return TimelineSourceSaveValidator.Validate(db, Guid.NewGuid(), [step]);
    }

    [Theory]
    [InlineData("{\"source\":{\"kind\":\"TimelineRange\"},\"Source\":{\"kind\":\"ProjectFile\"}}")]
    [InlineData("{\"source\":{\"kind\":\"Timeline\\u0052ange\"")]
    public void An_unreadable_config_that_names_a_timeline_range_is_refused_with_the_named_code(string config)
    {
        Validate(config).Should().ContainSingle().Which.Should().Contain("TIMELINE_SOURCE_UNREADABLE").And.Contain("Step 2 (VideoAnalyze)");
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{\"source\":{\"kind\":\"ProjectFile\"},\"Source\":{\"kind\":\"ProjectFile\"}}")]
    public void An_unreadable_config_that_names_no_timeline_range_is_not_a_timeline_refusal(string config)
    {
        Validate(config).Should().BeEmpty();
    }
}
