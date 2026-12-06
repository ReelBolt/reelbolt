using ReelBolt.Inference.Api.Controllers.Dto;

namespace ReelBolt.Inference.Api.Controllers.PublicApi.Dto;

public sealed record PublicRevisionFrameRange(int FromFrame, int ToFrame);

public sealed record PublicRevisionRequest(
    string? Instruction, IReadOnlyList<string>? Scenes = null, IReadOnlyList<PublicRevisionFrameRange>? FrameRanges = null,
    Guid? FromVersionId = null, string? CutPolicy = null);

public sealed record PublicCreditEstimateView(
    bool BillingEnabled, bool EstimateUnavailable, double? Low, double? High, double? Required, double? Balance, bool? Affordable);

public sealed record PublicRevisionEstimateView(
    IReadOnlyList<RevisionSceneResponse> AvailableScenes, IReadOnlyList<string> UnknownScenes, string CutPolicy,
    PublicCreditEstimateView Estimate);
