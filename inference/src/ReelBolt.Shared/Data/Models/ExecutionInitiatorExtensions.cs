namespace ReelBolt.Shared.Data.Models;

/// <summary>Groups the initiators that act without a person approving each step.</summary>
public static class ExecutionInitiatorExtensions
{
    /// <summary>
    /// True for the surfaces that run unattended: a connected MCP client or an API key. The human-only refusals
    /// (egress grants, whole-project restore, consent statements) hold for every one of them.
    /// </summary>
    public static bool IsAutomation(this ExecutionInitiator initiator) =>
        initiator is ExecutionInitiator.Mcp or ExecutionInitiator.Api;
}
