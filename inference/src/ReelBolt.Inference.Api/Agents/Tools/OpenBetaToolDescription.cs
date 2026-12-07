using Microsoft.Extensions.AI;
using ReelBolt.Shared.Billing;

namespace ReelBolt.Inference.Api.Agents.Tools;

/// <summary>A tool whose description is put in open-beta words; its name, schema and behavior are the inner tool's.</summary>
internal sealed class OpenBetaToolDescription(AIFunction inner) : DelegatingAIFunction(inner)
{
    private readonly string _description = OpenBetaWording.Describe(inner.Description, true);

    public override string Description => _description;
}
