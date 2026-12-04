using Microsoft.Extensions.Options;
using ReelBolt.Shared.Billing;
using ReelBolt.Shared.Editing.Proposals;
using ReelBolt.Shared.Inference;

namespace ReelBolt.Inference.Api.Services.Editing;

/// <summary>The editor-host tool loop: the built-in agent over a scratch fold of the pinned document (wired once the shared tools live in Shared).</summary>
public interface IEditorAgentLoop
{
    Task<EditProposalOutput?> RunAsync(string agent, string view, string? brief, ResolvedInferenceProvider? provider, int maxRounds, CancellationToken ct);
}

/// <summary>
/// Wraps the one-shot model. A helper whose flag is off, or a host with no loop registered, goes straight to the inner model,
/// so the answer, the hold and the charge are exactly what they were. A helper whose flag is on loops for the envelope's
/// bound (<see cref="SpendEnvelope.EditorRounds"/>), the same number its hold covers.
/// </summary>
public sealed class EditorAgentProposalModel(IEditProposalModel inner, IOptionsMonitor<EditorAgentsOptions> options, IEditorAgentLoop? loop = null) : IEditProposalModel
{
    public Task<EditProposalOutput?> ProposeAsync(string agent, string view, string? brief, ResolvedInferenceProvider? provider, CancellationToken ct)
    {
        EditorAgentsOptions o = options.CurrentValue;
        return loop is null || !o.IsOn(agent)
            ? inner.ProposeAsync(agent, view, brief, provider, ct)
            : loop.RunAsync(agent, view, brief, provider, SpendEnvelope.EditorRounds(o.MaxRounds, o.HoldCeilingFactor), ct);
    }
}
