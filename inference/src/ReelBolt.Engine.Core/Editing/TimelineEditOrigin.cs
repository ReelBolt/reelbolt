namespace ReelBolt.Shared.Editing;

/// <summary>
/// Who is asking for a timeline write: a person in the editor (<see cref="Human"/>) or an agent-driven surface
/// (the assistant chat tools, the MCP tools, the workflow seeders/steps and the API-key runs).
/// </summary>
public enum TimelineEditOrigin
{
    Human,
    Agent,
}
