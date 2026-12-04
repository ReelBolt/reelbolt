using System;
using System.ClientModel;
using System.ClientModel.Primitives;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.Extensions.AI;
using OpenAI;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Inference;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>
/// Investigation (shared-project-engine phase 0): does a provider's cached-input figure reach
/// <c>MeteringChatClient</c> (which reads <c>UsageDetails.CachedInputTokenCount</c>) when DeepSeek and
/// Gemini are called through the OpenAI SDK's Chat Completions adapter (the path
/// <c>ChatClientFactory.BuildDeepSeek</c> / <c>BuildGemini</c> use)? Each test feeds a recorded-shape
/// response JSON through that exact adapter and records what the usage comes out as. Billing is not
/// changed by this file; it pins the answer so a change in the SDK mapping shows up here.
/// </summary>
public class CachedInputUsageMappingTests
{
    // DeepSeek's documented usage: prompt_cache_hit_tokens / prompt_cache_miss_tokens at the top level of usage.
    private const string DeepSeekTopLevelOnly =
        "{\"id\":\"c1\",\"object\":\"chat.completion\",\"created\":1,\"model\":\"deepseek-chat\"," +
        "\"choices\":[{\"index\":0,\"message\":{\"role\":\"assistant\",\"content\":\"ok\"},\"finish_reason\":\"stop\"}]," +
        "\"usage\":{\"prompt_tokens\":1000,\"completion_tokens\":50,\"total_tokens\":1050," +
        "\"prompt_cache_hit_tokens\":800,\"prompt_cache_miss_tokens\":200}}";

    // The OpenAI-standard nested field, which is what the SDK maps to cached input.
    private const string StandardNestedDetails =
        "{\"id\":\"c1\",\"object\":\"chat.completion\",\"created\":1,\"model\":\"m\"," +
        "\"choices\":[{\"index\":0,\"message\":{\"role\":\"assistant\",\"content\":\"ok\"},\"finish_reason\":\"stop\"}]," +
        "\"usage\":{\"prompt_tokens\":1000,\"completion_tokens\":50,\"total_tokens\":1050," +
        "\"prompt_tokens_details\":{\"cached_tokens\":800}}}";

    // DeepSeek sending both its own fields and the standard nested one.
    private const string DeepSeekBothShapes =
        "{\"id\":\"c1\",\"object\":\"chat.completion\",\"created\":1,\"model\":\"deepseek-chat\"," +
        "\"choices\":[{\"index\":0,\"message\":{\"role\":\"assistant\",\"content\":\"ok\"},\"finish_reason\":\"stop\"}]," +
        "\"usage\":{\"prompt_tokens\":1000,\"completion_tokens\":50,\"total_tokens\":1050," +
        "\"prompt_tokens_details\":{\"cached_tokens\":800}," +
        "\"prompt_cache_hit_tokens\":800,\"prompt_cache_miss_tokens\":200}}";

    // Gemini's OpenAI-compatible endpoint, implicit caching, no cache field reported.
    private const string GeminiNoCacheField =
        "{\"id\":\"c1\",\"object\":\"chat.completion\",\"created\":1,\"model\":\"gemini-test\"," +
        "\"choices\":[{\"index\":0,\"message\":{\"role\":\"assistant\",\"content\":\"ok\"},\"finish_reason\":\"stop\"}]," +
        "\"usage\":{\"prompt_tokens\":1000,\"completion_tokens\":50,\"total_tokens\":1050}}";

    [Fact]
    public async Task DeepSeek_top_level_prompt_cache_hit_tokens_alone_do_not_reach_the_cached_input_count()
    {
        UsageDetails usage = await UsageThroughAdapterAsync(InferenceProviderKind.DeepSeek, DeepSeekTopLevelOnly);

        usage.InputTokenCount.Should().Be(1000);
        usage.OutputTokenCount.Should().Be(50);
        (usage.CachedInputTokenCount ?? 0).Should().Be(0,
            "the SDK maps prompt_tokens_details.cached_tokens, not DeepSeek's top-level prompt_cache_hit_tokens");
    }

    [Fact]
    public async Task DeepSeek_reaches_metering_when_the_standard_nested_cached_tokens_field_is_present()
    {
        UsageDetails usage = await UsageThroughAdapterAsync(InferenceProviderKind.DeepSeek, DeepSeekBothShapes);

        usage.CachedInputTokenCount.Should().Be(800);
    }

    [Fact]
    public async Task Gemini_openai_compat_cached_tokens_reach_metering_only_when_reported_in_the_standard_field()
    {
        UsageDetails reported = await UsageThroughAdapterAsync(InferenceProviderKind.Gemini, StandardNestedDetails);
        UsageDetails silent = await UsageThroughAdapterAsync(InferenceProviderKind.Gemini, GeminiNoCacheField);

        reported.CachedInputTokenCount.Should().Be(800);
        (silent.CachedInputTokenCount ?? 0).Should().Be(0, "a response with no cached field meters as all-uncached input");
    }

    private static async Task<UsageDetails> UsageThroughAdapterAsync(InferenceProviderKind kind, string responseJson)
    {
        OpenAIClient client = new(
            new ApiKeyCredential("sk-test"),
            new OpenAIClientOptions
            {
                Endpoint = new Uri("http://stub.invalid/v1/"),
                Transport = new HttpClientPipelineTransport(new HttpClient(new FixedHandler(responseJson))),
                RetryPolicy = new ClientRetryPolicy(0)
            });

        // The wrapper chain BuildDeepSeek / BuildGemini produce: the SDK adapter, then the effort mapper.
        IChatClient chat = new ReasoningEffortChatClient(client.GetChatClient("m").AsIChatClient(), kind);
        ChatResponse response = await chat.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]);
        return response.Usage!;
    }

    private sealed class FixedHandler(string json) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            });
    }
}
