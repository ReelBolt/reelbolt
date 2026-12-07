using ReelBolt.Shared.Data.Models;

namespace ReelBolt.Shared.Inference;

/// <summary>
/// Thrown when an organization has no provider of a capability and the platform does not serve customers
/// (<c>Providers:PlatformServesCustomers=false</c>). The message names the way out, the organization's own
/// AI providers page. The engine's failure classifier maps <see cref="Code"/> to <c>UserInput</c>.
/// </summary>
public sealed class NoProviderException : InvalidOperationException
{
    /// <summary>The one sentence every named no-provider refusal ends with.</summary>
    public const string AddKeyAdvice = "Add your own key under AI providers.";

    public NoProviderException(InferenceProviderCapability capability)
        : base(BuildMessage(CodeFor(capability)))
    {
        Capability = capability;
        Code = CodeFor(capability);
    }

    /// <summary>What the call needed.</summary>
    public InferenceProviderCapability Capability { get; }

    /// <summary>The stable failure code of the missing capability.</summary>
    public string Code { get; }

    /// <summary>The stable failure code a missing <paramref name="capability"/> is refused with.</summary>
    public static string CodeFor(InferenceProviderCapability capability) => capability switch
    {
        InferenceProviderCapability.Chat or InferenceProviderCapability.Decision => "NO_CHAT_PROVIDER",
        InferenceProviderCapability.Transcription => "NO_TRANSCRIPTION_PROVIDER",
        InferenceProviderCapability.Vision => "NO_VISION_PROVIDER",
        InferenceProviderCapability.Embedding => "NO_EMBEDDING_PROVIDER",
        InferenceProviderCapability.ImageGeneration or InferenceProviderCapability.ImageEdit => "NO_IMAGE_PROVIDER",
        _ => "NO_PROVIDER",
    };

    /// <summary>The refusal message for a missing <paramref name="capability"/>.</summary>
    public static string MessageFor(InferenceProviderCapability capability) => BuildMessage(CodeFor(capability));

    private static string BuildMessage(string code) => $"No provider is set up for this. {AddKeyAdvice} ({code})";
}
