using System;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.Extensions.Options;
using Moq;
using ReelBolt.Inference.Api.Services.Analysis;
using ReelBolt.Inference.Api.Services.Auth;
using ReelBolt.Shared.Analysis;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

public sealed class OnScreenTextReaderTests
{
    private static MediaAnalysisReader Reader(ProjectAccessOutcome outcome, bool enabled = true)
    {
        Mock<IProjectAccessService> access = new();
        access.Setup(a => a.GetAsync(It.IsAny<Guid>(), It.IsAny<ProjectPermission>(), It.IsAny<System.Threading.CancellationToken>()))
            .ReturnsAsync(new ProjectAccessResult(outcome, null));
        return new MediaAnalysisReader(null!, access.Object, Options.Create(new ScreeningOptions { Enabled = enabled }));
    }

    [Theory]
    [InlineData(ProjectAccessOutcome.NotFound)]
    [InlineData(ProjectAccessOutcome.Forbidden)]
    public async Task A_caller_without_access_gets_the_same_answer_for_text_as_for_a_stored_kind(ProjectAccessOutcome outcome)
    {
        MediaAnalysisAnswer text = await Reader(outcome).GetMediaAnalysisAsync(Guid.NewGuid(), new("file:" + Guid.NewGuid(), "text"));
        MediaAnalysisAnswer shots = await Reader(outcome).GetMediaAnalysisAsync(Guid.NewGuid(), new("file:" + Guid.NewGuid(), "shots"));

        text.Status.Should().Be(shots.Status);
        text.Note.Should().Be(shots.Note);
        text.Items.Should().BeNull();
        text.Summary.Should().BeNull();
        text.Kind.Should().Be("text");
    }
}
