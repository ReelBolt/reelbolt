using Microsoft.Extensions.Logging;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;

namespace ReelBolt.WorkflowEngine.Services.Video.Timeline;

/// <summary>
/// <see cref="ITimelineAnchors"/> backed by the VideoAnalyze artifact: the same id-to-time index the compile resolves
/// cut anchors with (<c>RunTimelinePlanner.BuildIdTimeIndex</c>), plus events (<c>e{n}</c>), placements (<c>p{n}</c>),
/// insert regions, the music and sound candidates, and the source files. Program-domain ids (caption and voice lines) come
/// from what the compile resolved. Every number is the artifact's; none is an agent's.
/// </summary>
public sealed class FootageAnchors : ITimelineAnchors
{
    private readonly Dictionary<string, AnchorSpan> _spans = new(StringComparer.Ordinal);
    private readonly Dictionary<string, AnchorAsset> _assets = new(StringComparer.Ordinal);
    private readonly Dictionary<int, AnchorAsset> _sources = [];

    /// <summary>The artifact the anchors index (the fold reads an event's region and the follow tracks from it).</summary>
    internal VideoAnalysisArtifact Artifact { get; }

    public FootageAnchors(VideoAnalysisArtifact artifact, IReadOnlyDictionary<string, (double StartSec, double EndSec)>? programSpans = null)
    {
        Artifact = artifact;
        foreach ((string id, (double start, double end, int source)) in RunTimelinePlanner.BuildIdTimeIndex(artifact))
            _spans[id] = new AnchorSpan(AnchorDomain.Source, start, end, source);

        Dictionary<string, int> shotSource = new(StringComparer.Ordinal);
        foreach (VideoAnalysisShot shot in artifact.Shots)
        {
            if (shot.Id is { Length: > 0 } shotId) shotSource[shotId] = shot.SourceIndex;
        }

        foreach (VideoAnalysisRenderEvent e in (artifact.Events ?? []).Concat(artifact.RenderEvents ?? []))
            _spans[e.Id] = new AnchorSpan(AnchorDomain.Source, e.ContentSec, e.ContentSec, e.SourceIndex ?? 0);
        foreach (VideoAnalysisPlacement p in artifact.Placements ?? [])
            _spans[p.Id] = new AnchorSpan(AnchorDomain.Source, p.StartSec, p.EndSec, p.SourceIndex);
        foreach (VideoInsertRegionTrack r in artifact.InsertRegions ?? [])
            _spans[r.Id] = new AnchorSpan(AnchorDomain.Source, r.StartSec, r.EndSec, r.ShotId is { } sid ? shotSource.GetValueOrDefault(sid) : 0);
        foreach ((string id, (double start, double end)) in programSpans ?? new Dictionary<string, (double, double)>())
            _spans[id] = new AnchorSpan(AnchorDomain.Program, start, end);

        VideoAnalysisMedia media = RunTimelinePlanner.SelectCanonicalMedia(
            artifact, [.. artifact.Shots.Select(s => s.SourceIndex).Distinct()], 0);
        _settings = new EditTimelineSettings(
            media.Width, media.Height, new Rational(Math.Max(1, media.FpsNum), Math.Max(1, media.FpsDen)),
            media.AudioSampleRateHz ?? 48000, new Rational(1, 1), AspectPolicy.Fit, 0);

        foreach (VideoAnalysisSourceInfo s in artifact.Sources ?? [])
        {
            AssetRef? reference = s.ProjectFileId is { } pf ? new AssetRef(AssetRefKind.ProjectFile, pf)
                : s.StepResultId is { } sr ? new AssetRef(AssetRefKind.StepResult, StepResultId: sr) : null;
            if (reference is not null) _sources[s.SourceIndex] = new AnchorAsset(reference, s.Media.DurationSec);
        }

        foreach (VideoAnalysisMusicCandidate m in artifact.MusicCandidates ?? [])
            _assets[m.Id] = new AnchorAsset(new AssetRef(AssetRefKind.ProjectFile, m.ProjectFileId), m.Beat?.DurationSec);
        foreach (VideoAnalysisSfxCandidate x in artifact.SfxCandidates ?? [])
            _assets[x.Id] = new AnchorAsset(new AssetRef(AssetRefKind.ProjectFile, x.ProjectFileId), null);
    }

    /// <summary>
    /// The anchors, or null when the artifact cannot back them (a shot with no id, a malformed list): the shadow is advisory,
    /// so a bad artifact must never fail the caller.
    /// </summary>
    public static FootageAnchors? TryCreate(
        VideoAnalysisArtifact artifact, IReadOnlyDictionary<string, (double StartSec, double EndSec)>? programSpans, Microsoft.Extensions.Logging.ILogger? logger = null)
    {
        try
        {
            return new FootageAnchors(artifact, programSpans);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger?.LogWarning(ex, "The analysis artifact cannot back timeline anchors; the shadow is skipped");
            return null;
        }
    }

    private EditTimelineSettings _settings = null!;

    public EditTimelineSettings Settings => _settings;

    EditTimelineSettings? ITimelineAnchors.Settings => _settings;

    /// <summary>
    /// Registers the canvas and each source's fit the compile resolved. The document then starts on that canvas: the
    /// compile's frame rate, the fixed platform size when it chose one, and the sources' own sizes for the fit.
    /// </summary>
    public void SetCanvasFit(AnchorCanvasFit fit)
    {
        _canvasFit = fit;
        _settings = new EditTimelineSettings(
            fit.Width, fit.Height, new Rational(Math.Max(1, fit.FpsNum), Math.Max(1, fit.FpsDen)),
            Math.Max(1, fit.SampleRateHz), new Rational(1, 1), AspectPolicy.Fit, 0);
    }

    private AnchorCanvasFit? _canvasFit;

    public AnchorCanvasFit? CanvasFit => _canvasFit;

    public AnchorSpan? Resolve(string id) => _spans.GetValueOrDefault(id);

    public AnchorAsset? SourceAsset(int sourceIndex) => _sources.GetValueOrDefault(sourceIndex);

    public AnchorAsset? Asset(string id) => _assets.GetValueOrDefault(id);

    public IReadOnlyList<AnchorAsset> KnownAssets => [.. _sources.Values, .. _assets.Values];

    /// <summary>Registers where an id is (a voice line the compile placed, a region the artifact lists elsewhere).</summary>
    public void AddSpan(string id, AnchorSpan span) => _spans[id] = span;

    private readonly Dictionary<string, AnchorTitleLook> _looks = new(StringComparer.Ordinal);

    /// <summary>How the compile drew the graphic <paramref name="id"/> names.</summary>
    public void AddTitleLook(string id, AnchorTitleLook look) => _looks[id] = look;

    public AnchorTitleLook? TitleLook(string id) => _looks.GetValueOrDefault(id);

    private readonly Dictionary<string, AnchorMediaOverlay> _mediaOverlays = new(StringComparer.Ordinal);

    /// <summary>Registers a picture or video the compile placed over the film: its window, its content file and how it was placed.</summary>
    public void AddMediaOverlay(AnchorMediaOverlay overlay)
    {
        _mediaOverlays[overlay.Id] = overlay;
        _spans[overlay.Id] = new AnchorSpan(AnchorDomain.Program, overlay.StartSec, overlay.EndSec);
        // No duration is registered for the content: the fold bounds each cycle itself, and a cycle of a looped video can be a frame longer than
        // the content when its rate is not the film's, which a duration check would refuse.
        _assets[overlay.Id] = new AnchorAsset(new AssetRef(AssetRefKind.ProjectFile, overlay.FileId), null);
    }

    public AnchorMediaOverlay? MediaOverlay(string id) => _mediaOverlays.GetValueOrDefault(id);

    private readonly Dictionary<string, AnchorInsert> _inserts = new(StringComparer.Ordinal);

    /// <summary>Registers a screen insert the compile composited: its program window and the content file it shows.</summary>
    public void AddInsert(AnchorInsert insert)
    {
        _inserts[insert.Id] = insert;
        _spans[insert.Id] = new AnchorSpan(AnchorDomain.Program, insert.StartSec, insert.EndSec);
        if (insert.ContentFileId != Guid.Empty)
            _assets[insert.Id] = new AnchorAsset(new AssetRef(AssetRefKind.ProjectFile, insert.ContentFileId), null);
    }

    public AnchorInsert? Insert(string id) => _inserts.GetValueOrDefault(id);

    private AnchorProgramPlan? _programPlan;

    /// <summary>Registers what the compile resolved for the whole program: the music level, the start and end fades and each seam's treatment.</summary>
    public void SetProgramPlan(AnchorProgramPlan plan) => _programPlan = plan;

    public AnchorProgramPlan? ProgramPlan => _programPlan;

    private IReadOnlyList<AnchorRegionEffect>? _regionEffects;

    /// <summary>Registers the region effects the compile resolved: their effect, mask numbers, tracks and window, so the fold lays them as it drew them.</summary>
    public void SetRegionEffects(IReadOnlyList<AnchorRegionEffect> effects, Guid? verifiedAnalysisStepResultId = null)
    {
        _regionEffects = effects;
        Dictionary<string, int> analyzed = (Artifact.SegmentationTracks ?? []).GroupBy(t => t.Id, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First().SourceIndex, StringComparer.Ordinal);
        Dictionary<Guid, HashSet<string>> tracks = [];
        _regionEffectsTrusted = true;
        Guid? onlyAnalysis = null;
        foreach (AnchorRegionEffect effect in effects)
        {
            if (!Guid.TryParse(effect.AnalysisStepResultId, out Guid analysis)
                || (verifiedAnalysisStepResultId is { } verified && analysis != verified)
                || (onlyAnalysis is { } first && analysis != first))
            {
                _regionEffectsTrusted = false;
                continue;
            }

            onlyAnalysis ??= analysis;
            if (!tracks.TryGetValue(analysis, out HashSet<string>? set)) tracks[analysis] = set = new(StringComparer.Ordinal);
            foreach (AnchorRegionTrack track in effect.Tracks ?? [])
            {
                foreach (string id in track.TrackIds ?? [])
                {
                    if (!analyzed.TryGetValue(id, out int sourceIndex) || sourceIndex != track.SourceIndex)
                    {
                        _regionEffectsTrusted = false;
                        continue;
                    }

                    set.Add(id);
                }
            }
        }

        _segmentationTracks = tracks.Count == 0 ? null : tracks.ToDictionary(kv => kv.Key, kv => (IReadOnlySet<string>)kv.Value);
    }

    public IReadOnlyList<AnchorRegionEffect>? RegionEffects => _regionEffects;

    private bool _regionEffectsTrusted = true;

    /// <summary>True only when every carried effect's analysis id parses and every track it names is one the analysis artifact holds.</summary>
    public bool RegionEffectsTrusted => _regionEffectsTrusted;

    private IReadOnlyDictionary<Guid, IReadOnlySet<string>>? _segmentationTracks;

    public IReadOnlyDictionary<Guid, IReadOnlySet<string>>? SegmentationTracks() => _segmentationTracks;

    private IReadOnlyList<AnchorResolvedSpan>? _resolvedSpans;

    /// <summary>
    /// Registers the program's stretches as the compile resolved them: a footage span's id is where its source range is, so the fold lays
    /// a clip for it; a generated span's id names its own file and window, so the generated family lays the clip the compile placed. A footage
    /// span cut from an alternation clip names the clip's file, which becomes its source index's asset.
    /// </summary>
    public void SetResolvedSpans(IReadOnlyList<AnchorResolvedSpan> spans)
    {
        _resolvedSpans = spans;
        foreach (AnchorResolvedSpan span in spans)
        {
            if (AnchorResolvedSpanKinds.IsGenerated(span.Kind))
            {
                if (span.FileId != Guid.Empty)
                    _assets[span.Id] = new AnchorAsset(new AssetRef(AssetRefKind.ProjectFile, span.FileId), span.SourceEndSec - span.SourceStartSec);
                continue;
            }

            _spans[span.Id] = new AnchorSpan(AnchorDomain.Source, span.SourceStartSec, span.SourceEndSec, span.SourceIndex);
            if (span.Purpose == AnchorResolvedSpanKinds.AlternationPurpose && span.FileId != Guid.Empty && !_sources.ContainsKey(span.SourceIndex))
                _sources[span.SourceIndex] = new AnchorAsset(new AssetRef(AssetRefKind.ProjectFile, span.FileId), null);
        }
    }

    public IReadOnlyList<AnchorResolvedSpan>? ResolvedSpans => _resolvedSpans;

    private AnchorVoiceMix? _voiceMix;

    /// <summary>Registers the voice lines the compile placed (each one's span and, once it has one, its file) and its dialogue gate.</summary>
    public void SetVoiceMix(AnchorVoiceMix mix)
    {
        _voiceMix = mix;
        foreach (AnchorVoiceLine line in mix.Lines)
        {
            string id = Translators.AudioTranslator.VoiceId(line.LineId);
            _spans[id] = new AnchorSpan(AnchorDomain.Program, line.StartSec, line.StartSec + line.DurationSec);
            // The file identity seam: a line with no file of its own (Guid.Empty) is not registered as an asset, so its placement drops by name.
            if (line.FileId != Guid.Empty)
                _assets[id] = new AnchorAsset(new AssetRef(AssetRefKind.ProjectFile, line.FileId), line.DurationSec);
        }
    }

    public AnchorVoiceMix? VoiceMix => _voiceMix;

    private IReadOnlyList<AnchorWindow>? _silenceMuteWindows;

    /// <summary>Registers the program-time spans a SilenceTrim Mute compile silenced.</summary>
    public void SetSilenceMutes(IReadOnlyList<AnchorWindow> windows) => _silenceMuteWindows = windows;

    public IReadOnlyList<AnchorWindow>? SilenceMuteWindows => _silenceMuteWindows;

    private AnchorSoundMix? _soundMix;

    /// <summary>Registers the music bed and the sound-effect cues as the compile resolved them.</summary>
    public void SetSoundMix(AnchorSoundMix mix) => _soundMix = mix;

    public AnchorSoundMix? SoundMix => _soundMix;

    private AnchorCaptionLook? _captionLook;

    /// <summary>Registers how the compile laid its burned captions.</summary>
    public void SetCaptionLook(AnchorCaptionLook look) => _captionLook = look;

    public AnchorCaptionLook? CaptionLook() => _captionLook;

    private readonly Dictionary<string, AnchorReframe> _reframes = new(StringComparer.Ordinal);

    /// <summary>Registers the reframes the compile resolved; each id is where its window sits, so the fold lays its keys on the clip under it.</summary>
    public void SetReframes(IReadOnlyList<AnchorReframe> reframes)
    {
        foreach (AnchorReframe reframe in reframes)
        {
            _reframes[reframe.Id] = reframe;
            _spans[reframe.Id] = new AnchorSpan(AnchorDomain.Source, reframe.StartSec, reframe.EndSec, reframe.SourceIndex);
        }
    }

    public IReadOnlyList<AnchorReframe>? Reframes => _reframes.Count == 0 ? null : [.. _reframes.Values];

    public AnchorReframe? Reframe(string id) => _reframes.GetValueOrDefault(id);

    private readonly Dictionary<string, GraphicAssetPlacement> _graphicAssets = new(StringComparer.Ordinal);

    /// <summary>Registers a rendered graphic the compile composited: its project file and where and how large it was drawn.</summary>
    public void AddGraphicAsset(GraphicAssetPlacement graphic)
    {
        _graphicAssets[graphic.Id] = graphic;
        _assets[graphic.Id] = new AnchorAsset(new AssetRef(AssetRefKind.ProjectFile, graphic.FileId), null);
    }

    public GraphicAssetPlacement? GraphicAsset(string id) => _graphicAssets.GetValueOrDefault(id);

    /// <summary>Registers a file the compile resolved for an id (a voice line, a rendered graphic, an insert).</summary>
    public void AddAsset(string id, AnchorAsset asset) => _assets[id] = asset;
}
