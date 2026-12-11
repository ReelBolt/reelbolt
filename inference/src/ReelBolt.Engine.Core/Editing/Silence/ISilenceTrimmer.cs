namespace ReelBolt.Shared.Editing.Silence;

/// <summary>
/// The one silence-trimming planner every host calls. Pure: it reads only its arguments, so the same policy and
/// catalogue always give the same ranges, and no host re-implements the policy.
/// </summary>
public interface ISilenceTrimmer
{
    /// <summary>Turns a policy plus the gap catalogue into concrete remove or mute ranges, never clipping speech.</summary>
    SilenceTrimPlan Plan(SilenceTrimRequest request);
}
