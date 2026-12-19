using ReelBolt.Shared.Analysis;
using ReelBolt.Shared.Data.Models;

namespace ReelBolt.Engine.Local;

/// <summary>What a screening kind reader is given for one read.</summary>
public sealed record LocalScreeningReadContext(LocalStore Store, Guid ProjectId, AnalysisRequest Query);

/// <summary>
/// One screening kind's local reader. A layer makes its kind readable by adding a class that implements this interface and has a
/// public parameterless constructor; it is found by <see cref="LocalScreeningKindReaders"/> and nothing else is edited.
/// </summary>
public interface ILocalScreeningKindReader
{
    string Kind { get; }

    AnalysisAnswer Read(LocalScreeningReadContext context);
}

public static class LocalScreeningKindReaders
{
    private static readonly Lazy<IReadOnlyDictionary<string, ILocalScreeningKindReader>> Registered = new(() =>
        ScreeningHandlers.Create<ILocalScreeningKindReader>(typeof(ILocalScreeningKindReader).Assembly)
            .ToDictionary(r => r.Kind, StringComparer.Ordinal));

    public static ILocalScreeningKindReader? Find(string? kind) =>
        kind is not null && !ScreeningGate.IsUnbuilt(kind) && Registered.Value.TryGetValue(kind.Trim().ToLowerInvariant(), out var reader) ? reader : null;
}

public sealed partial class AnalysisReader
{
    internal Func<string?, ILocalScreeningKindReader?> FindScreeningReader { get; init; } = LocalScreeningKindReaders.Find;

    /// <summary>True when the screening switch is on for this engine.</summary>
    public bool ScreeningEnabled { get; init; }

    /// <summary>The refusal a screening kind named in a request gets, or null when the kind is not a screening kind or a reader serves it.</summary>
    public ScreeningRefusal? ScreeningRefusalFor(string? kind)
    {
        if (!ScreeningGate.ReaderOwns(kind, ScreeningEnabled))
        {
            return null;
        }

        return ScreeningGate.RefuseWhenOff(kind, ScreeningEnabled)
            ?? ScreeningGate.RefuseUnbuilt(kind)
            ?? (FindScreeningReader(kind) is null ? ScreeningRefusal.KindNotBuilt : null);
    }

    /// <summary>
    /// The refusal a start or an estimate naming this kind gets: the read refusal, the read-only refusal for a joined kind, or the
    /// not-built refusal for a kind this engine reads but cannot make, the same refusal the hosted engine gives it.
    /// </summary>
    public ScreeningRefusal? ScreeningStartRefusalFor(string? kind) =>
        ScreeningRefusalFor(kind)
            ?? (ScreeningGate.IsReadOnly(kind) ? ScreeningRefusal.ReadOnly
                : MediaAnalysisKinds.IsScreening(kind) ? ScreeningRefusal.KindNotBuilt : null);

    private AnalysisAnswer? ReadScreening(Guid projectId, AnalysisRequest query)
    {
        if (!ScreeningGate.ReaderOwns(query.Kind, ScreeningEnabled))
        {
            return null;
        }

        if (ScreeningRefusalFor(query.Kind) is { } refusal)
        {
            return new AnalysisAnswer(query.MediaRef, query.Kind ?? string.Empty, AnalysisStatus.Refused, refusal.Message, Code: refusal.Code);
        }

        return FindScreeningReader(query.Kind)!.Read(new LocalScreeningReadContext(_store, projectId, query));
    }
}
