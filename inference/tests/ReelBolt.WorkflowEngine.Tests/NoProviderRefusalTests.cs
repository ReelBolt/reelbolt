using AwesomeAssertions;
using Microsoft.Extensions.AI;
using Moq;
using ReelBolt.Inference.Api.Services.VectorSearch;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Inference;
using ReelBolt.WorkflowEngine.Services.Billing;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

public class NoProviderRefusalTests
{
    [Theory]
    [InlineData("NO_CHAT_PROVIDER")]
    [InlineData("NO_VISION_PROVIDER")]
    [InlineData("NO_EMBEDDING_PROVIDER")]
    [InlineData("NO_PROVIDER")]
    [InlineData("NO_TRANSCRIPTION_PROVIDER")]
    [InlineData("NO_IMAGE_PROVIDER")]
    [InlineData("SEGMENTATION_NO_PROVIDER")]
    [InlineData("AVATAR_BUILD_ORGANIZATION_MISSING")]
    public void Every_no_provider_code_is_classified_as_a_user_input_failure(string code)
    {
        FailureClassifier.ForCode(code).Should().Be(FailureClass.UserInput);
    }

    [Theory]
    [InlineData(InferenceProviderCapability.Chat, "NO_CHAT_PROVIDER")]
    [InlineData(InferenceProviderCapability.Transcription, "NO_TRANSCRIPTION_PROVIDER")]
    [InlineData(InferenceProviderCapability.Vision, "NO_VISION_PROVIDER")]
    [InlineData(InferenceProviderCapability.Embedding, "NO_EMBEDDING_PROVIDER")]
    [InlineData(InferenceProviderCapability.ImageGeneration, "NO_IMAGE_PROVIDER")]
    public void The_exception_for_each_capability_carries_a_code_the_classifier_treats_as_user_input(
        InferenceProviderCapability capability, string expectedCode)
    {
        NoProviderException refusal = new(capability);

        refusal.Code.Should().Be(expectedCode);
        FailureClassifier.ForCode(refusal.Code).Should().Be(FailureClass.UserInput);
    }

    [Fact]
    public async Task A_blocked_org_embedding_request_is_refused_with_NO_EMBEDDING_PROVIDER()
    {
        Mock<IInferenceProviderResolver> resolver = new();
        resolver.SetupGet(r => r.RequiresOwnProviders).Returns(true);
        resolver.Setup(r => r.ResolveEmbeddingAsync(It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ResolvedEmbeddingProvider?)null);
        Mock<IEmbeddingClientFactory> factory = new();
        ProviderEmbeddingGenerator generator = new(resolver.Object, factory.Object);

        Func<Task> act = () => generator.GenerateAsync(["hello"]);

        EmbeddingProviderUnavailableException refusal = (await act.Should().ThrowAsync<EmbeddingProviderUnavailableException>()).Which;
        refusal.Message.Should().Contain("NO_EMBEDDING_PROVIDER").And.Contain("Add your own key under AI providers");
        factory.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task An_open_org_embedding_request_keeps_the_operator_wording_without_the_refusal_code()
    {
        Mock<IInferenceProviderResolver> resolver = new();
        resolver.SetupGet(r => r.RequiresOwnProviders).Returns(false);
        resolver.Setup(r => r.ResolveEmbeddingAsync(It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ResolvedEmbeddingProvider?)null);
        ProviderEmbeddingGenerator generator = new(resolver.Object, Mock.Of<IEmbeddingClientFactory>());

        Func<Task> act = () => generator.GenerateAsync(["hello"]);

        EmbeddingProviderUnavailableException refusal = (await act.Should().ThrowAsync<EmbeddingProviderUnavailableException>()).Which;
        refusal.Message.Should().Contain("Admin > Inference providers").And.NotContain("NO_EMBEDDING_PROVIDER");
    }
}
