using System.Text.Json.Nodes;
using AwesomeAssertions;
using ReelBolt.Engine.Local;
using ReelBolt.Engine.Local.Bridge;
using ReelBolt.Shared.Inference;
using Xunit;

namespace ReelBolt.Engine.Local.Tests;

public sealed class OwnKeyVideoOptionsTests
{
    private static OwnKeyVideoOperation Operation(string kind, string endpoint, string model, string key)
    {
        var settings = AiProviderSettings.Create("video", kind, endpoint, model, key);
        return new OwnKeyVideoOperation(settings, new OwnKeyVideoClientFactory(settings));
    }

    private static JsonObject Params(string resolution, string ratio = "16:9", int seconds = 5) =>
        new() { ["prompt"] = "a fox", ["durationSec"] = seconds, ["resolution"] = resolution, ["aspectRatio"] = ratio };

    [Fact]
    public void MiniMax_offers_the_labels_of_its_price_card_in_lower_case()
    {
        var options = Operation("minimax", "https://api.example.test/", "MiniMax-H3-Max", "k").Options();

        options.Resolutions.Should().Equal("480p", "768p");
        options.AspectRatios.Should().Contain(["16:9", "9:16"]);
    }

    [Fact]
    public void ComfyUi_offers_only_480p_and_720p()
    {
        var options = Operation("comfyui", "http://127.0.0.1:8188/", ComfyUiWorkflowTemplates.Names.First(), string.Empty).Options();

        options.Resolutions.Should().Equal("480p", "720p");
        options.AspectRatios.Should().BeEquivalentTo("16:9", "9:16", "1:1");
    }

    [Fact]
    public void Higgsfield_has_no_offline_list_so_nothing_is_claimed()
    {
        var options = Operation("higgsfield", "https://api.example.test/", "some-model", "id:secret").Options();

        options.Resolutions.Should().BeNull();
        options.AspectRatios.Should().BeNull();
    }

    [Fact]
    public void A_credential_the_client_cannot_use_leaves_the_lists_empty_instead_of_failing()
    {
        var options = Operation("higgsfield", "https://api.example.test/", "some-model", "no-separator").Options();

        options.Resolutions.Should().BeNull();
    }

    [Fact]
    public void A_cloud_video_operation_lists_the_hosted_labels()
    {
        var config = AiConfig.Parse("""{"video":{"mode":"cloud"},"cloud":{"brokerUrl":"http://127.0.0.1:9/","brokerToken":"t"}}""");
        using var set = new AiOperationSet(config);

        var options = ((IAiVideoOptions)set.For(AiCapabilityIds.Video)!).Options();

        options.Resolutions.Should().Equal("720p", "1080p", "4k");
    }

    [Theory]
    [InlineData("480p")]
    [InlineData("720P")]
    [InlineData("720p")]
    public async Task ComfyUi_takes_any_casing_of_a_label_it_offers(string label)
    {
        var operation = Operation("comfyui", "http://127.0.0.1:8188/", ComfyUiWorkflowTemplates.Names.First(), string.Empty);

        var estimate = await operation.EstimateAsync(Params(label), CancellationToken.None);

        estimate.Kind.Should().Be(AiEstimateKinds.ProviderUsd);
    }

    [Theory]
    [InlineData("comfyui", "http://127.0.0.1:8188/", "1080p", "480p, 720p")]
    [InlineData("minimax", "https://api.example.test/", "1080p", "480p, 768p")]
    public async Task A_label_the_model_does_not_offer_is_refused_by_name_with_the_accepted_labels(string kind, string endpoint, string label, string accepted)
    {
        var model = kind == "comfyui" ? ComfyUiWorkflowTemplates.Names.First() : "MiniMax-H3-Max";
        var operation = Operation(kind, endpoint, model, kind == "comfyui" ? string.Empty : "k");

        var refused = await Assert.ThrowsAsync<AiParameterException>(() => operation.EstimateAsync(Params(label), CancellationToken.None));

        refused.Code.Should().Be("ai_resolution_unsupported");
        refused.Message.Should().Be($"{label} is not offered; this model offers {accepted}.");
    }

    [Fact]
    public async Task MiniMax_prices_a_lower_case_label_by_its_card()
    {
        var operation = Operation("minimax", "https://api.example.test/", "MiniMax-H3-Max", "k");

        var estimate = await operation.EstimateAsync(Params("768p"), CancellationToken.None);

        estimate.High.Should().Be(0.08m * 5);
    }
}
