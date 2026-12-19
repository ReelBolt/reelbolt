using Microsoft.Extensions.AI;
using ReelBolt.Shared.Inference;

namespace ReelBolt.WorkflowEngine.Services.Video;

/// <summary>Asks the Vision model to read one sheet and returns its raw answer. One call per sheet.</summary>
internal interface ITextSheetReader
{
    Task<string> ReadAsync(ResolvedInferenceProvider provider, byte[] jpeg, string prompt, CancellationToken ct);
}

/// <summary>
/// Reads a sheet through <see cref="IChatClientFactory"/>, the way <see cref="VisionShotCaptioner"/> reads a keyframe: a chat call with
/// the picture beside the prompt, so the provider chosen and metered for the Vision capability is the one that runs.
/// </summary>
internal sealed class ChatTextSheetReader(IChatClientFactory chatClients, ILogger<ChatTextSheetReader> logger) : ITextSheetReader
{
    private const int MaxOutputTokens = 3000;

    public async Task<string> ReadAsync(ResolvedInferenceProvider provider, byte[] jpeg, string prompt, CancellationToken ct)
    {
        IChatClient client = chatClients.Get(provider);
        ChatMessage message = new(ChatRole.User, new List<AIContent> { new TextContent(prompt), new DataContent(jpeg, "image/jpeg") });
        ChatResponse response = await StructuredChatFallback.GetResponseAsync(
            client, [message], ChatResponseFormat.Json, MaxOutputTokens, logger, StructuredChatFallback.ProviderKey(provider), ct).ConfigureAwait(false);
        return response.Text ?? string.Empty;
    }
}
