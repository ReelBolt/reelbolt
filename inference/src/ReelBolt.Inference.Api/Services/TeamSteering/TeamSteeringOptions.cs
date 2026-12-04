namespace ReelBolt.Inference.Api.Services.TeamSteering;

/// <summary>
/// The customer-in-the-room switch and its limits (docs/design/shared-project-engine.md). Off (the default) every team route is a
/// bare 404 and nothing is stored.
/// </summary>
public sealed class TeamSteeringOptions
{
    public const string SectionName = "TeamSteering";

    public bool Enabled { get; set; }

    /// <summary>Directions and answers one run accepts in total.</summary>
    public int MaxMessagesPerRun { get; set; } = 40;

    /// <summary>Directions and answers one user may send in a rolling hour, across runs.</summary>
    public int MaxMessagesPerUserPerHour { get; set; } = 30;

    /// <summary>Directions and answers one organization may send in a rolling hour, across runs and users.</summary>
    public int MaxMessagesPerOrganizationPerHour { get; set; } = 120;

    /// <summary>Extensions one run may be given in total.</summary>
    public int MaxExtensionsPerRun { get; set; } = 5;

    /// <summary>
    /// How long a control (pause, finish, extend) counts as waiting for the team. The engine only reads the table and never marks a row, so a repeat
    /// of the same control is the same one (an extend is refused with 409 <c>extension_pending</c>) only inside this window.
    /// </summary>
    public int ControlPendingWindowMinutes { get; set; } = 10;
}
