using System.Reflection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using ReelBolt.Shared.Data.Models;

namespace ReelBolt.Shared.Analysis;

/// <summary>
/// The one switch for the screening analysis kinds. Off by default; the environment variable
/// <see cref="EnvironmentVariable"/> maps to the configuration key <c>MediaAnalysis:Screening:Enabled</c>.
/// </summary>
public sealed class ScreeningOptions
{
    public const string SectionName = "MediaAnalysis:Screening";
    public const string EnvironmentVariable = "MEDIA_ANALYSIS_SCREENING_ENABLED";

    public bool Enabled { get; set; }

    public const string ConfigurationKey = SectionName + ":Enabled";

    /// <summary>True only for exactly <c>true</c>, ignoring case and surrounding spaces. Anything else, including empty, <c>1</c> and <c>yes</c>, is false and never throws.</summary>
    public static bool ParseEnabled(string? value) =>
        value is not null && value.Trim().Equals("true", StringComparison.OrdinalIgnoreCase);

    public static bool EnabledInEnvironment() => ParseEnabled(Environment.GetEnvironmentVariable(EnvironmentVariable));
}

public static class ScreeningOptionsRegistration
{
    /// <summary>Reads the switch through <see cref="ScreeningOptions.ParseEnabled"/>, the one parser every host uses.</summary>
    public static IServiceCollection AddScreeningSwitch(this IServiceCollection services, IConfiguration configuration) =>
        services.Configure<ScreeningOptions>(options => options.Enabled = ScreeningOptions.ParseEnabled(configuration[ScreeningOptions.ConfigurationKey]));
}

/// <summary>A screening kind that has a producer behind it. See <see cref="BuiltScreeningKinds"/>.</summary>
public interface IBuiltScreeningKind
{
    string Kind { get; }
}

/// <summary>
/// The screening kinds a producer is built for, visible to the API that cannot see the engine's producers. A producer layer
/// adds one small class that implements <see cref="IBuiltScreeningKind"/> in this assembly; it is found the way the handlers are.
/// </summary>
public static class BuiltScreeningKinds
{
    private static readonly Lazy<IReadOnlySet<string>> Registered = new(() =>
        ScreeningHandlers.Create<IBuiltScreeningKind>(typeof(IBuiltScreeningKind).Assembly)
            .Select(b => b.Kind)
            .ToHashSet(StringComparer.Ordinal));

    public static IReadOnlyCollection<string> All => Registered.Value;

    public static bool Contains(string? kind) => kind is not null && Registered.Value.Contains(kind.Trim().ToLowerInvariant());
}

/// <summary>The named codes a refused screening kind answers with, on every path.</summary>
public static class ScreeningCodes
{
    public const string Disabled = "screening_disabled";
    public const string KindNotBuilt = "screening_kind_not_built";
    public const string ReadOnly = "screening_kind_read_only";

    public const string DisabledMessage = "Screening analysis is switched off, so this kind cannot be requested or read.";
    public const string KindNotBuiltMessage = "This screening kind is not available yet.";
    public const string ReadOnlyMessage = "This kind is read-only: it is joined from the other analyses when it is read and is never started or made.";
}

/// <summary>A refusal of a screening kind: the named <see cref="Code"/> and a plain sentence.</summary>
public sealed record ScreeningRefusal(string Code, string Message)
{
    public static ScreeningRefusal Disabled { get; } = new(ScreeningCodes.Disabled, ScreeningCodes.DisabledMessage);

    public static ScreeningRefusal KindNotBuilt { get; } = new(ScreeningCodes.KindNotBuilt, ScreeningCodes.KindNotBuiltMessage);

    public static ScreeningRefusal ReadOnly { get; } = new(ScreeningCodes.ReadOnly, ScreeningCodes.ReadOnlyMessage);
}

public static class ScreeningGate
{
    /// <summary>Null when the kind is not a screening kind or the switch is on; otherwise the <c>screening_disabled</c> refusal.</summary>
    public static ScreeningRefusal? RefuseWhenOff(string? kind, bool enabled) =>
        !enabled && MediaAnalysisKinds.IsScreening(kind) ? ScreeningRefusal.Disabled : null;

    /// <summary>
    /// The screening kinds that are not built: paid kinds whose billing path does not exist yet. Nothing starts, estimates or reads
    /// them, whatever classes exist in an assembly. A kind leaves this list only when its billing path is built.
    /// </summary>
    public static IReadOnlyList<string> UnbuiltKinds { get; } = [MediaAnalysisKinds.Text];

    /// <summary>True for a screening kind on <see cref="UnbuiltKinds"/>.</summary>
    public static bool IsUnbuilt(string? kind) =>
        kind is not null && UnbuiltKinds.Contains(kind.Trim().ToLowerInvariant());

    /// <summary>The not-built refusal for a kind on <see cref="UnbuiltKinds"/>, otherwise null.</summary>
    public static ScreeningRefusal? RefuseUnbuilt(string? kind) => IsUnbuilt(kind) ? ScreeningRefusal.KindNotBuilt : null;

    /// <summary>True for a kind that is only ever read, as a join of other stored kinds, and has no producer to start.</summary>
    public static bool IsReadOnly(string? kind) =>
        kind is not null && kind.Trim().Equals(MediaAnalysisKinds.ScreeningScan, StringComparison.OrdinalIgnoreCase);

    /// <summary>The refusal a start or an estimate of this kind gets: off, read-only, or not built; null when a producer exists.</summary>
    public static ScreeningRefusal? RefuseStart(string? kind, bool enabled, bool built) =>
        RefuseWhenOff(kind, enabled)
        ?? (IsReadOnly(kind) ? ScreeningRefusal.ReadOnly : MediaAnalysisKinds.IsScreening(kind) && (!built || IsUnbuilt(kind)) ? ScreeningRefusal.KindNotBuilt : null);

    /// <summary>
    /// True when a reader owns the kind name: the screening kinds always (so they can be refused by name), and the stored kinds
    /// that become readable only while the switch is on.
    /// </summary>
    public static bool ReaderOwns(string? kind, bool enabled) =>
        MediaAnalysisKinds.IsScreening(kind)
        || (enabled && kind is not null && MediaAnalysisKinds.ScreeningReadable.Contains(kind.Trim().ToLowerInvariant()));
}

/// <summary>
/// Finds the handlers of a screening seam. A layer adds its kind by adding a class that implements the seam's interface
/// and has a public parameterless constructor; nothing else is edited.
/// </summary>
public static class ScreeningHandlers
{
    public static IReadOnlyList<Type> TypesOf<THandler>(Assembly assembly) where THandler : class =>
        assembly.GetTypes()
            .Where(t => t is { IsClass: true, IsAbstract: false } && typeof(THandler).IsAssignableFrom(t))
            .OrderBy(t => t.FullName, StringComparer.Ordinal)
            .ToList();

    public static IReadOnlyList<THandler> Create<THandler>(Assembly assembly) where THandler : class =>
        TypesOf<THandler>(assembly)
            .Where(t => t.GetConstructor(Type.EmptyTypes) is not null)
            .Select(t => (THandler)Activator.CreateInstance(t)!)
            .ToList();
}
