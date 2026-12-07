using Microsoft.Extensions.Configuration;

namespace ReelBolt.Shared.Inference;

/// <summary>
/// The one reading of the provider switch: whether an organization may use the platform's providers
/// (<c>Providers:PlatformServesCustomers</c> and the <c>Providers:PlatformOrgAllowlist</c> exceptions).
/// </summary>
public static class PlatformProviderAccess
{
    /// <summary>Whether the platform serves customers at all (default true).</summary>
    public static bool PlatformServesCustomers(IConfiguration configuration) =>
        configuration.GetValue("Providers:PlatformServesCustomers", true);

    /// <summary>The organizations that keep platform providers when the platform does not serve customers.</summary>
    public static HashSet<Guid> ParseAllowlist(string? raw) =>
        (raw ?? string.Empty)
            .Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(token => Guid.TryParse(token, out Guid id) ? id : Guid.Empty)
            .Where(id => id != Guid.Empty)
            .ToHashSet();

    /// <summary>True when <paramref name="organizationId"/> can only use providers it added itself.</summary>
    public static bool RequiresOwnProviders(IConfiguration configuration, Guid organizationId) =>
        !PlatformServesCustomers(configuration)
        && organizationId != Guid.Empty
        && !ParseAllowlist(configuration["Providers:PlatformOrgAllowlist"]).Contains(organizationId);
}
