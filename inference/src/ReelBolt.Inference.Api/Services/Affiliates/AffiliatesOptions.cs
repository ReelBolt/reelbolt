namespace ReelBolt.Inference.Api.Services.Affiliates;

/// <summary>Binding for the <c>Affiliates</c> configuration section (docs/design/affiliate-partners.md).</summary>
public sealed class AffiliatesOptions
{
    public const string SectionName = "Affiliates";

    /// <summary>The one switch of the affiliate programme. Default false: every affiliate route is a bare 404 and no sweeper acts.</summary>
    public bool Enabled { get; set; }

    /// <summary>Seconds between two sweeper passes. Default 60.</summary>
    public int SweepIntervalSeconds { get; set; } = 60;

    /// <summary>Seconds the sweepers wait after start so migrations finish first. Default 60.</summary>
    public int StartupDelaySeconds { get; set; } = 60;
}
