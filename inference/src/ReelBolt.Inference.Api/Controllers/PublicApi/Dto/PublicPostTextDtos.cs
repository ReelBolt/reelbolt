namespace ReelBolt.Inference.Api.Controllers.PublicApi.Dto;

public sealed record PublicPostTextRequest(
    Guid? OutputId, IReadOnlyList<string>? Platforms, string? Tone = null, string? Language = null,
    string? About = null, string? HashtagSource = null);
