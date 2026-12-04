using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows.RunTimeline;

namespace ReelBolt.WorkflowEngine.Services.Video.Timeline;

/// <summary>
/// <see cref="ITimelineAnchors"/> of a promo run: the composition render as a <c>step_result:&lt;guid&gt;</c> asset with the length
/// the first-party ffprobe path measured, and each spoken line as its own project file with the length the Voiceover step stored. A promo has no
/// source footage, so it has no spans. Every number is measured by first-party code; none is a model's.
/// </summary>
public sealed class PromoAnchors : ITimelineAnchors
{
    private readonly Dictionary<string, AnchorAsset> _assets = new(StringComparer.Ordinal);

    /// <summary>The id the film's asset answers to: the render's step result id.</summary>
    public static string FilmId(Guid renderStepResult) => renderStepResult.ToString("D");

    public EditTimelineSettings? Settings => null;

    public AnchorSpan? Resolve(string id) => null;

    public AnchorAsset? SourceAsset(int sourceIndex) => null;

    public AnchorAsset? Asset(string id) => _assets.GetValueOrDefault(id);

    /// <summary>Every file known, once per reference.</summary>
    public IReadOnlyList<AnchorAsset> KnownAssets =>
    [
        .. _assets.Values
            .GroupBy(a => a.Ref)
            .Select(g => new AnchorAsset(g.Key, g.Max(a => a.DurationSec)))
    ];

    /// <summary>Registers the composition render with its probed length (ignored when the probe gave none).</summary>
    public PromoAnchors WithFilm(Guid renderStepResult, double? probedSec)
    {
        if (probedSec is > 0)
            _assets[FilmId(renderStepResult)] = new AnchorAsset(new AssetRef(AssetRefKind.StepResult, StepResultId: renderStepResult), probedSec);
        return this;
    }

    /// <summary>
    /// Registers the Voiceover step's lines: each is its own stored file, so each answers with its own <c>file:&lt;guid&gt;</c> asset and the
    /// length the step stored. A line whose file was not registered is left out (a clip must never play another line's audio).
    /// </summary>
    public PromoAnchors WithVoice(IEnumerable<PromoVoiceLine> lines)
    {
        foreach (PromoVoiceLine l in lines)
        {
            if (l.DurationSec > 0 && l.ProjectFileId is { } file)
                _assets[l.LineId] = new AnchorAsset(new AssetRef(AssetRefKind.ProjectFile, file), l.DurationSec);
        }

        return this;
    }
}
