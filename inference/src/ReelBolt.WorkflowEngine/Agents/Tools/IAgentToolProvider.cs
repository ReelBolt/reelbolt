using Microsoft.Extensions.AI;
using ReelBolt.Shared.Data.Models;

namespace ReelBolt.WorkflowEngine.Agents.Tools;

public interface IAgentToolProvider
{
    IReadOnlyList<AIFunction> GetTools(AgentType agentType);

    /// <summary>
    /// The extra tools a run whose newest analysis is a receipt gives <paramref name="agentType"/> (the analysis, events and
    /// footage reads it does not already hold). Empty by default and for every type that does not read the view.
    /// </summary>
    IReadOnlyList<AIFunction> GetReceiptTools(AgentType agentType) => [];

    /// <summary>
    /// The read tool of a step in <c>SelectedPriorStepsReceipts</c> mode (<c>ToolGroup.StepOutputRead</c>). Empty by default;
    /// the engine asks only for such a step.
    /// </summary>
    IReadOnlyList<AIFunction> GetStepOutputReadTools() => [];

    /// <summary>
    /// The timeline write and read tools (<c>ToolGroup.TimelineWrite</c> and <c>TimelineRead</c>) of a step that declares lanes.
    /// Empty by default; the engine asks only for such a step.
    /// </summary>
    IReadOnlyList<AIFunction> GetTimelineTools() => [];

    /// <summary>
    /// The team session tools (<c>ToolGroup.Team</c>) of a member turn inside a <c>StepType.Team</c> session. Empty by default.
    /// </summary>
    IReadOnlyList<AIFunction> GetTeamTools() => [];

    /// <summary>
    /// What a reviewer of a timeline edition gets: the timeline readers and exactly one write, <c>AddNote</c> (a note is never an
    /// instruction and changes nothing in the film). Empty by default.
    /// </summary>
    IReadOnlyList<AIFunction> GetTimelineReviewTools() => [];
}
