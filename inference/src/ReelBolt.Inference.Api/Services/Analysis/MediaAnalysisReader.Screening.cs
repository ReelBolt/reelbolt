using Microsoft.Extensions.Options;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.Auth;
using ReelBolt.Inference.Api.Services.Editing;
using ReelBolt.Shared.Analysis;

namespace ReelBolt.Inference.Api.Services.Analysis;

/// <summary>The project and media access the dispatcher already opened for this read: the media exists in this project, the caller may view it, and it is not held or quarantined.</summary>
public sealed record ScreeningOpenedAccess(Guid OrganizationId, MediaAnalysisAccess.Source Source);

/// <summary>What a screening kind reader is given for one read. <see cref="Opened"/> is the access already checked by the dispatcher.</summary>
public sealed record ScreeningReadContext(
    InferenceApiDbContext Db, IProjectAccessService Access, Guid ProjectId, MediaAnalysisQuery Query, ScreeningOpenedAccess Opened);

/// <summary>
/// One screening kind's reader. A layer makes its kind readable by adding a class that implements this interface and has a public
/// parameterless constructor; it is found by <see cref="ScreeningKindReaders"/> and nothing else is edited. It is only
/// called after <see cref="MediaAnalysisReader"/> has checked project and media access, and receives the result as
/// <see cref="ScreeningReadContext.Opened"/>.
/// </summary>
public interface IScreeningKindReader
{
    string Kind { get; }

    Task<MediaAnalysisAnswer> ReadAsync(ScreeningReadContext context, CancellationToken ct);
}

public static class ScreeningKindReaders
{
    private static readonly Lazy<IReadOnlyDictionary<string, IScreeningKindReader>> Registered = new(() =>
        ScreeningHandlers.Create<IScreeningKindReader>(typeof(IScreeningKindReader).Assembly)
            .ToDictionary(r => r.Kind, StringComparer.Ordinal));

    public static IScreeningKindReader? Find(string? kind) =>
        kind is not null && !ScreeningGate.IsUnbuilt(kind) && Registered.Value.TryGetValue(kind.Trim().ToLowerInvariant(), out IScreeningKindReader? reader) ? reader : null;
}

public sealed partial class MediaAnalysisReader
{
    private readonly bool _screeningEnabled;

    public MediaAnalysisReader(InferenceApiDbContext db, IProjectAccessService projectAccess, IOptions<ScreeningOptions>? screening)
        : this(db, projectAccess)
    {
        _screeningEnabled = screening?.Value.Enabled == true;
    }

    internal Func<string?, IScreeningKindReader?> FindScreeningReader { get; init; } = ScreeningKindReaders.Find;

    private async Task<MediaAnalysisAnswer?> ReadScreeningAsync(Guid projectId, MediaAnalysisQuery query, CancellationToken ct)
    {
        if (!ScreeningGate.ReaderOwns(query.Kind, _screeningEnabled))
            return null;

        string wireName = (query.Kind ?? string.Empty).Trim().ToLowerInvariant();
        AnalysisReaderAccess.Opening open = await AnalysisReaderAccess.OpenAsync(_db, _projectAccess, projectId, query.MediaRef, ct);
        if (open.Status != "ok")
            return Answer(query, wireName, open.Status, NoteFor(open.Status));

        if (ScreeningGate.RefuseWhenOff(query.Kind, _screeningEnabled) is { } off)
            return Refusal(query, off);

        IScreeningKindReader? reader = ScreeningGate.IsUnbuilt(query.Kind) ? null : FindScreeningReader(query.Kind);
        return reader is null
            ? Refusal(query, ScreeningRefusal.KindNotBuilt)
            : await reader.ReadAsync(
                new ScreeningReadContext(_db, _projectAccess, projectId, query, new ScreeningOpenedAccess(open.OrganizationId, open.Source!)), ct);
    }

    internal static MediaAnalysisAnswer Refusal(MediaAnalysisQuery query, ScreeningRefusal refusal) =>
        new(query.MediaRef, query.Kind ?? string.Empty, AnalysisAnswerStatus.Refused, refusal.Message, Code: refusal.Code);
}
