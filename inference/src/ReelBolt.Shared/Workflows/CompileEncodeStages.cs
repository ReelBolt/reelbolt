namespace ReelBolt.Shared.Workflows;

/// <summary>The encode facts of a stored step that only need the step.</summary>
public static class CompileEncodeStages
{
    /// <summary>True for a step that encodes nothing: the render plan step plans the film and the following render encodes it, so it takes no hold, records no usage and is never estimated as an encode.</summary>
    public static bool EncodesNothing(ReelBolt.Shared.Data.Models.WorkflowStep step) => RunTimeline.RenderPlanStep.Is(step);
}
