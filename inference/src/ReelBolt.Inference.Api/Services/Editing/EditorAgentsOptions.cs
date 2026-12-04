using ReelBolt.Shared.Editing.Proposals;

namespace ReelBolt.Inference.Api.Services.Editing;

/// <summary>
/// Per-helper flags (<c>EditorAgents:*</c>) for running the built-in agents on the editor host. Every flag is off by default:
/// off means the one-shot proposal path, byte-identical to before.
/// </summary>
public sealed class EditorAgentsOptions
{
    public const string SectionName = "EditorAgents";

    public bool Recut { get; set; }

    public bool Graphics { get; set; }

    public bool Grade { get; set; }

    public bool Sfx { get; set; }

    public bool Review { get; set; }

    /// <summary>Hard ceiling of tool-loop rounds in one session.</summary>
    public int MaxRounds { get; set; } = 4;

    /// <summary>The session hold is the single-call hold times this factor (never more); applies only to a helper whose flag is on.</summary>
    public int HoldCeilingFactor { get; set; } = 4;

    /// <summary>The most AskSpecialist runs one user may start in one project in a rolling day (each is bounded by its quoted ceiling).</summary>
    public int SpecialistDailyRuns { get; set; } = 20;

    /// <summary>How long (seconds) an AskSpecialist quote token stays good.</summary>
    public int SpecialistQuoteSeconds { get; set; } = 300;

    public bool IsOn(string agent) => agent switch
    {
        EditProposalAgents.Recut => Recut,
        EditProposalAgents.Graphics => Graphics,
        EditProposalAgents.Grade => Grade,
        EditProposalAgents.Sfx => Sfx,
        EditProposalAgents.Review => Review,
        _ => false
    };
}
