using ReelBolt.Shared.Workflows;

namespace ReelBolt.WorkflowEngine.Services.Video;

/// <summary>
/// One resolved <see cref="VideoRegionEffect"/>, pointing at its track's masks by index in the
/// mask list. <see cref="MaskIndexes"/> holds every matched track's mask index (ascending,
/// deduplicated): a target that names a track id resolves to exactly one, while a target that
/// names a prompt resolves to one per instance the prompt matched (D-23) and paints through the
/// union of their masks.
/// </summary>
internal sealed record ResolvedRegionEffect(
    string Target,
    IReadOnlyList<int> MaskIndexes,
    RegionEffect Effect,
    bool Invert,
    double Strength,
    double FeatherPx,
    double Opacity,
    RegionEffectWindow? Window = null);
