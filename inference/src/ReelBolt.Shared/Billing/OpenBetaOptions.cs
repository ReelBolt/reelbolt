using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

namespace ReelBolt.Shared.Billing;

/// <summary>Binding for the <c>OpenBeta</c> configuration section (env <c>OPEN_BETA_ENABLED</c>, mapped to <c>OpenBeta__Enabled</c>).</summary>
public sealed class OpenBetaOptions
{
    /// <summary>Configuration section name.</summary>
    public const string SectionName = "OpenBeta";

    /// <summary>Configuration key of the master switch.</summary>
    public const string EnabledKey = "OpenBeta:Enabled";

    /// <summary>Catalog key of the free plan every organization is on while the open beta runs.</summary>
    public const string PlanKey = "open-beta";

    /// <summary>The message reported when the open beta is on but its plan row is not in the catalog.</summary>
    public const string MissingPlanMessage =
        "OpenBeta:Enabled is true but the \"open-beta\" plan is missing from the plan catalog. "
        + "Seed the catalog before switching the open beta on, or set OPEN_BETA_ENABLED=false.";

    /// <summary>Stable reason carried by pass-through credit and charge decisions.</summary>
    public const string PassThroughReason = "OPEN_BETA";

    /// <summary>
    /// The free open beta: one free entitlement set for every organization, payments dormant, credit gates pass
    /// through while usage is still recorded. <c>false</c> (the default) leaves every behavior unchanged.
    /// </summary>
    public bool Enabled { get; set; }

    /// <summary>Default compute allowance per organization per UTC day, in seconds of render, encode and media analysis (2 hours).</summary>
    public const int DefaultComputeSecondsPerDay = 7200;

    /// <summary>Default bytes an organization may add to its workspace per UTC day (5 GB).</summary>
    public const long DefaultUploadBytesPerDay = 5L * 1024 * 1024 * 1024;

    /// <summary>
    /// Compute seconds one organization may use per UTC day (env <c>OPEN_BETA_COMPUTE_SECONDS_PER_DAY</c>); a run or step
    /// that would start past it is refused with <c>COMPUTE_QUOTA_EXCEEDED</c>. Zero or less turns the limit off.
    /// </summary>
    public int ComputeSecondsPerDay { get; set; } = DefaultComputeSecondsPerDay;

    /// <summary>
    /// Bytes one organization may add to its workspace per UTC day (env <c>OPEN_BETA_UPLOAD_BYTES_PER_DAY</c>); an upload past
    /// it is refused with <c>UPLOAD_DAILY_LIMIT_EXCEEDED</c>. Zero or less turns the limit off.
    /// </summary>
    public long UploadBytesPerDay { get; set; } = DefaultUploadBytesPerDay;

    /// <summary>Reads the master switch straight from configuration, for registration code that runs before options exist.</summary>
    public static bool IsEnabled(IConfiguration configuration) => configuration.GetValue<bool>(EnabledKey);
}

/// <summary>Refuses a start with the open beta and billing both on: the open beta runs with payments off.</summary>
public sealed class OpenBetaOptionsValidator(IConfiguration configuration) : IValidateOptions<OpenBetaOptions>
{
    /// <summary>The message a refused start reports.</summary>
    public const string ConflictMessage =
        "OpenBeta:Enabled and Billing:Enabled are both true. The free open beta runs with payments off: "
        + "set BILLING_ENABLED=false or OPEN_BETA_ENABLED=false.";

    /// <inheritdoc />
    public ValidateOptionsResult Validate(string? name, OpenBetaOptions options) =>
        options.Enabled && configuration.GetValue<bool>($"{BillingOptions.SectionName}:Enabled")
            ? ValidateOptionsResult.Fail(ConflictMessage)
            : ValidateOptionsResult.Success;
}
